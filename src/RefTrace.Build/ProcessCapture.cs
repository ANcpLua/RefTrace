using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using RefTrace.Core;

namespace RefTrace.Build;

public sealed record ProcessResult(int ExitCode, string Output, string Error);

// Own the complete process lifetime, including descendants and both output pipes.
public static class ProcessCapture
{
    // Since .NET 11 dotnet hands evaluations and builds to the MSBuild server. A call that can't reach it in time says so on
    // stderr before it answers, and `ref why` showed that as the reason (2027-01-01). And a server that was already running is
    // no descendant: what it runs goes on after a deadline or Ctrl+C. .NET 11 looks at the first variable first, .NET 10 and
    // older at the second.
    internal static void TurnOffMsBuildServer(ProcessStartInfo start)
        => start.Environment["MSBUILDUSESERVER"] = start.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";

    // environment adds to the inherited variables; a null value removes one.
    public static async Task<ProcessResult> RunAsync(string executable, IEnumerable<string> arguments,
        string directory, TimeSpan timeout, CancellationToken cancellationToken = default,
        IReadOnlyDictionary<string, string?>? environment = null, TimeProvider? timeProvider = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var clock = timeProvider ?? TimeProvider.System;
        using var timer = new CancellationTokenSource(timeout, clock);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timer.Token);
        var start = new ProcessStartInfo(executable, arguments)
        {
            WorkingDirectory = directory, RedirectStandardOutput = true,
            RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8, UseShellExecute = false
        };
        TurnOffMsBuildServer(start);
        foreach (var (name, value) in environment ?? new Dictionary<string, string?>())
        {
            if (value is null) start.Environment.Remove(name);
            else start.Environment[name] = value;
        }
        using var process = Process.Start(start) ?? throw new InspectionException("tool-unavailable", $"Cannot start {executable}.", executable);
        var capture = process.ReadAllTextAsync(deadline.Token);
        try
        {
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            var (output, error) = await capture.ConfigureAwait(false);
            return new(process.ExitCode, output, error);
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { /* Process exited or access denied while cancellation was handled. */ }
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            try { await capture.ConfigureAwait(false); }
            catch (Exception ex) when (ex is OperationCanceledException or IOException) { }
            cancellationToken.ThrowIfCancellationRequested();
            throw new InspectionException("timeout", $"{executable} exceeded the {timeout.TotalSeconds:g} second deadline.", executable);
        }
    }
}
