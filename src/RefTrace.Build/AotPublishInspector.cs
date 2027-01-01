using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Text.Json;
using RefTrace.Core;

namespace RefTrace.Build;

public sealed record PublishDiagnostic(string Severity, string Code, string Text);
public sealed record BuildEvaluationReport(string Phase, bool Succeeded,
    IReadOnlyDictionary<string, string> Properties, string? Message);
public sealed record AotPublishReport(string ProjectPath, string RuntimeIdentifier, string Configuration,
    string WorkingDirectory, string Executable, IReadOnlyList<string> Arguments, string OutputDirectory,
    string LogPath, int? ExitCode, string Outcome, IReadOnlyList<PublishDiagnostic> Diagnostics,
    IReadOnlyList<string> Limitations, string SdkVersion, DateTimeOffset StartedAtUtc, DateTimeOffset FinishedAtUtc,
    BuildEvaluationReport Evaluation, string? BinlogPath, string EnvironmentMode);

public static partial class AotPublishInspector
{
    public static async Task<AotPublishReport> RunAsync(string projectPath, string rid, string outputDirectory,
        TimeSpan timeout, string dotnet = "dotnet", CancellationToken cancellationToken = default,
        string? targetFramework = null, TimeProvider? timeProvider = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var project = Path.GetFullPath(projectPath);
        var requestedOutput = Path.GetFullPath(outputDirectory);
        if (!File.Exists(project) || !project.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            throw new InspectionException("invalid-argument", "Specify an existing .csproj for the opt-in Native AOT publish audit.");
        if (string.IsNullOrWhiteSpace(rid)) throw new InspectionException("invalid-argument", "Specify a runtime identifier with --rid.");
        if (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromMinutes(30))
            throw new InspectionException("invalid-argument", "Publish timeout must be greater than zero and at most 1800 seconds.");
        var workingDirectory = Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(project)!);
        var normalizedOutput = Path.TrimEndingDirectorySeparator(requestedOutput);
        if (string.Equals(normalizedOutput, workingDirectory, SolutionFolder.PathComparison))
            throw new InspectionException("invalid-argument", "Use a separate output directory, not the project's source directory.");
        var clock = timeProvider ?? TimeProvider.System;
        var started = clock.GetUtcNow();
        var startedTimestamp = clock.GetTimestamp();
        TimeSpan Remaining()
        {
            var left = timeout - clock.GetElapsedTime(startedTimestamp);
            if (left <= TimeSpan.Zero)
                throw new InspectionException("timeout", $"Publish exceeded the {timeout.TotalSeconds:g} second deadline.", dotnet);
            return left;
        }
        using var timer = new CancellationTokenSource(timeout, clock);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timer.Token);
        string sdkVersion;
        BuildEvaluationReport evaluation;
        var output = Path.Combine(requestedOutput, $"run-{Guid.NewGuid():N}");
        var artifacts = Path.Combine(output, "build-artifacts");
        try
        {
            sdkVersion = await SdkVersionAsync(dotnet, workingDirectory, Remaining(), clock, cancellationToken).ConfigureAwait(false);
            Directory.CreateDirectory(output);
            evaluation = await EvaluateAsync(dotnet, project, workingDirectory, rid, artifacts, targetFramework, Remaining(), clock, cancellationToken).ConfigureAwait(false);
        }
        catch (InspectionException ex) when (ex.Code == "timeout")
        {
            throw new InspectionException("timeout", $"Publish exceeded the {timeout.TotalSeconds:g} second deadline.", dotnet);
        }
        var binlog = Path.Combine(output, $"aot-publish-{Guid.NewGuid():N}.binlog");
        var arguments = new List<string> { "publish", project, "-c", "Release", "-r", rid,
            "-p:PublishAot=true", "-p:TreatWarningsAsErrors=true",
            "--artifacts-path", artifacts, "-o", Path.Combine(output, "native"), "--nologo",
            $"-bl:{binlog};ProjectImports=None" };
        if (!string.IsNullOrWhiteSpace(targetFramework)) arguments.AddRange(["--framework", targetFramework]);
        var start = new ProcessStartInfo(dotnet, arguments)
        {
            WorkingDirectory = workingDirectory, RedirectStandardOutput = true,
            RedirectStandardError = true, UseShellExecute = false
        };
        ProcessCapture.TurnOffMsBuildServer(start);
        using var process = Process.Start(start) ?? throw new InspectionException("tool-unavailable", "The dotnet process could not be started.");
        using var captureDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var capture = process.ReadAllTextAsync(captureDeadline.Token);
        string outcome;
        try
        {
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            outcome = process.ExitCode == 0 ? "succeeded" : "failed";
        }
        catch (OperationCanceledException)
        {
            outcome = cancellationToken.IsCancellationRequested ? "cancelled" : "timed-out";
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { /* The owned process exited during cancellation. */ }
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        }
        // Bound the actual pipe reads after process exit, not just a proxy wait.
        // A descendant may still have inherited an open stdout/stderr handle.
        string text;
        var captureTimer = clock.CreateTimer(static state =>
        {
            try { ((CancellationTokenSource)state!).Cancel(); }
            catch (ObjectDisposedException) { /* Pipe capture completed concurrently with timer expiry. */ }
        }, captureDeadline, TimeSpan.FromSeconds(5), Timeout.InfiniteTimeSpan);
        await using (captureTimer.ConfigureAwait(false))
        {
            try
            {
                var (stdout, stderr) = await capture.ConfigureAwait(false);
                text = stdout + Environment.NewLine + stderr;
            }
            catch (OperationCanceledException) when (captureDeadline.IsCancellationRequested)
            {
                var cancelledByCaller = cancellationToken.IsCancellationRequested;
                outcome = cancelledByCaller ? "cancelled" : outcome == "timed-out" ? "timed-out" : "incomplete-output";
                text = cancelledByCaller ? "Output capture was cancelled." : "Output capture did not complete.";
            }
        }
        var log = Path.Combine(output, $"aot-publish-{Guid.NewGuid():N}.log");
        await File.WriteAllTextAsync(log, text, CancellationToken.None).ConfigureAwait(false);
        var diagnostics = ParseDiagnostics(text);
        if (outcome == "succeeded" && diagnostics.Any(d => d.Severity.Equals("error", StringComparison.OrdinalIgnoreCase)))
            outcome = "failed";
        if (outcome == "failed") diagnostics = WithReason(diagnostics, text);
        return new(project, rid, "Release", workingDirectory, dotnet, arguments, output, log,
            process.ExitCode, outcome, diagnostics,
            ["This command executed the project's restore, build and publish targets.",
             "Success applies to this specific invocation, not every RID, SDK or runtime input.",
             "Project-supplied warning suppressions and build customizations remain in effect.",
             "Recorded properties come from evaluation before publish; targets may change values later."],
            sdkVersion, started, clock.GetUtcNow(), evaluation,
            File.Exists(binlog) && new FileInfo(binlog).Length != 0 ? binlog : null, "inherited");
    }

    private static async Task<string> SdkVersionAsync(string dotnet, string directory, TimeSpan timeout, TimeProvider clock, CancellationToken token)
    {
        var result = await ProcessCapture.RunAsync(dotnet, ["--version"], directory, timeout, token, timeProvider: clock).ConfigureAwait(false);
        if (result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.Output))
            throw new InspectionException("sdk-unavailable", "Cannot determine the selected SDK: " + result.Error.Trim());
        return result.Output.Trim();
    }

    private static async Task<BuildEvaluationReport> EvaluateAsync(string dotnet, string project, string directory,
        string rid, string artifacts, string? targetFramework, TimeSpan timeout, TimeProvider clock, CancellationToken token)
    {
        var arguments = new List<string> { "msbuild", project, "-nologo", "-verbosity:quiet",
             "-getProperty:TargetFramework,TargetFrameworks,RuntimeIdentifier,PublishAot,PublishTrimmed,SelfContained,IsAotCompatible,IsTrimmable,NETCoreSdkVersion,RuntimeFrameworkVersion,ArtifactsPath,NoWarn,WarningsAsErrors,TreatWarningsAsErrors",
             "-p:Configuration=Release", $"-p:RuntimeIdentifier={rid}", "-p:PublishAot=true",
             "-p:TreatWarningsAsErrors=true", $"-p:ArtifactsPath={SolutionFolder.EscapeMsBuildProperty(artifacts)}" };
        if (!string.IsNullOrWhiteSpace(targetFramework)) arguments.Add($"-p:TargetFramework={targetFramework}");
        var result = await ProcessCapture.RunAsync(dotnet, arguments, directory, timeout, token, timeProvider: clock).ConfigureAwait(false);
        return ParseEvaluation(result.Output, result.ExitCode, result.Error);
    }

    public static BuildEvaluationReport ParseEvaluation(string output, int exitCode, string error = "")
    {
        const string phase = "MSBuild evaluation before publish";
        if (exitCode != 0) return new(phase, false, new Dictionary<string, string>(), error.Trim());
        try
        {
            using var json = JsonDocument.Parse(output);
            if (json.RootElement.ValueKind != JsonValueKind.Object
                || !json.RootElement.TryGetProperty("Properties", out var properties) || properties.ValueKind != JsonValueKind.Object)
                return new(phase, false, new Dictionary<string, string>(), "MSBuild did not return a Properties object.");
            SortedDictionary<string, string> result = [with(StringComparer.Ordinal)];
            foreach (var property in properties.EnumerateObject())
            {
                if (property.Value.ValueKind != JsonValueKind.String)
                    return new(phase, false, result, "MSBuild returned a non-string property value.");
                result.Add(property.Name, property.Value.GetString() ?? "");
            }
            return new(phase, true, result, null);
        }
        catch (JsonException) { return new(phase, false, new Dictionary<string, string>(), "MSBuild evaluation output was not valid JSON."); }
    }

    // The linker and most errors of the Native AOT targets have no code, and MSB3073 says only that a command failed. Then
    // the end of the log is the reason.
    public static IReadOnlyList<PublishDiagnostic> WithReason(IReadOnlyList<PublishDiagnostic> diagnostics, string log)
        => diagnostics.Any(static one => one.Severity.Equals("error", StringComparison.OrdinalIgnoreCase) && one.Code != "MSB3073") ? diagnostics
            : [.. diagnostics, .. SolutionFolder.LastLines(log, 15).Split('\n').Select(static line => line.Trim())
                .Where(line => diagnostics.All(one => one.Text != line)).Select(static line => new PublishDiagnostic("log", "", line))];

    public static IReadOnlyList<PublishDiagnostic> ParseDiagnostics(string text)
        => text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(line => (Line: line, Match: DiagnosticPattern().Match(line)))
            .Where(pair => pair.Match.Success)
            .Select(pair => new PublishDiagnostic(pair.Match.Groups["severity"].Value,
                pair.Match.Groups["code"].Value, pair.Line.Trim()))
            .Distinct().ToArray();

    // The compiler sums up a package in one line (IL2104, IL3053) and writes "AOT analysis error IL3050" for your own code.
    [GeneratedRegex(@"(?:^|:\s*)(?:(?:Trim|AOT) analysis )?(?<severity>warning|error)\s+(?<code>(?:IL|CS|BC|FS|CA|IDE|SYSLIB|MSB)\d{4}|NETSDK\d+|NU\d{4})\s*:", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DiagnosticPattern();
}
