using System.CommandLine;
using System.CommandLine.Parsing;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using RefTrace.Core;
using RefTrace.Runtime;
using RefTrace.Metadata;
using RefTrace.Build;

namespace RefTrace.Cli;

public static partial class CliApplication
{
    public static Task<int> RunAsync(string[] args, TextWriter output, TextWriter error,
        CancellationToken cancellationToken = default)
        => RunAsync(args, output, error, packageSource: null, cancellationToken);

    // packageSource replaces the HTTP transport of `ref api` and `ref diff`, so tests can serve a package source from memory.
    // machine replaces the processes and folders of `ref warnings`, `ref outdated` and `ref cleanup`, so tests run
    // without a build, jb or a package source.
    internal static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error,
        HttpMessageHandler? packageSource, CancellationToken cancellationToken, MachineHost? machine = null,
        TextReader? input = null, bool? isInteractive = null)
    {
        var root = new RootCommand("Trace .NET dependencies and assemblies.") { HelpName = "ref" };
        var json = new Option<bool>("--json") { Description = "Write JSON.", Recursive = true };
        root.Options.Add(json);
        var plain = new Option<bool>("--plain") { Description = "Write plain text.", Recursive = true };
        root.Options.Add(plain);

        // ref review's collector calls it with an index it has downloaded. A person who types it means ref outdated.
        var versions = new Command("versions", "Compare the versions in a saved NuGet index.");
        var indexFile = new Argument<string>("index") { Description = "Local NuGet flat-container index JSON." };
        var currentVersion = new Option<string>("--current") { Required = true, Description = "Currently selected package version." };
        var versionsPrerelease = new Option<bool>("--prerelease") { Description = "Compare a stable current version with prereleases too." };
        versions.Arguments.Add(indexFile);
        versions.Options.Add(currentVersion);
        versions.Options.Add(versionsPrerelease);
        versions.SetAction(parse => Execute(parse.GetValue(json), "versions", () =>
        {
            var report = ReleaseCatalog.Read(parse.GetValue(indexFile)!, parse.GetValue(currentVersion)!, parse.GetValue(versionsPrerelease));
            return (report, 0, $"Current: {report.Current}\nStable: {report.LatestStable}\nPreview: {report.LatestPrerelease}\nSelected: {report.Selected} ({report.Selection})");
        }, output, error, parse.GetValue(plain)));
        root.Subcommands.Add(versions);

        var (assets, assetsFile, assetsTarget) = GraphCommand("assets", "Show the dependency graph.");
        assets.SetAction((parse, token) => ExecuteAsync(parse.GetValue(json), "assets", async () =>
        {
            var graph = await ReadGraphAsync(parse.GetValue(assetsFile)!, parse.GetValue(assetsTarget), token).ConfigureAwait(false);
            return (graph, 0, RenderGraph(graph));
        }, output, error, parse.GetValue(plain), token));
        root.Subcommands.Add(assets);

        var (packagesCommand, packagesFile, packagesTarget) = GraphCommand("packages", "List resolved packages.");
        var includeAssets = new Option<bool>("--assets") { Description = "Include compile, analyzer and runtime asset paths." };
        var packagePattern = new Option<string>("--package") { Description = "Filter package IDs by glob (case-insensitive)." };
        var directOnly = new Option<bool>("--direct") { Description = "Only list direct package dependencies." };
        packagesCommand.Options.Add(includeAssets);
        packagesCommand.Options.Add(packagePattern);
        packagesCommand.Options.Add(directOnly);
        packagesCommand.SetAction((parse, token) => ExecuteAsync(parse.GetValue(json), "packages", async () =>
        {
            var graph = await ReadGraphAsync(parse.GetValue(packagesFile)!, parse.GetValue(packagesTarget), token).ConfigureAwait(false);
            var direct = DirectDependencyIds(graph);
            var assetPaths = parse.GetValue(includeAssets);
            var report = new PackageReport(graph.SourcePath, graph.Target,
                graph.Nodes.Where(n => n.Kind == "package"
                    && (!parse.GetValue(directOnly) || direct.Contains(n.Id))
                    && (parse.GetValue(packagePattern) is not { } pattern || System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(pattern, n.Id, ignoreCase: true)))
                    .Select(n => new PackageItem(n.Id, n.Version, direct.Contains(n.Id),
                        assetPaths ? n.CompileAssets : null, assetPaths ? n.RuntimeAssets : null,
                        assetPaths ? n.AnalyzerAssets : null)).ToArray(),
                graph.Nodes.Where(n => n.Kind == "unresolved").Select(n => n.Id).ToArray(), graph.AnalyzerAssetsRecorded);
            if (report.Packages.Count == 0 && parse.GetValue(packagePattern) is { } name)
                report = report with { Hint = Similar(graph.Nodes.Where(n => n.Kind == "package"), name) };
            IEnumerable<string> lines = report.Packages.SelectMany(p =>
                new[] { $"{p.Id}/{p.Version} ({(p.Direct ? "direct" : "transitive")})" }
                    .Concat((p.CompileAssets ?? []).Select(a => "  compile: " + a))
                    .Concat((p.AnalyzerAssets ?? []).Select(a => "  analyzer: " + a))
                    .Concat((p.RuntimeAssets ?? []).Select(a => "  runtime: " + a)));
            if (report.Hint is not null) lines = lines.Append(report.Hint);
            if (assetPaths && !report.AnalyzerAssetsRecorded) lines = lines.Append(AnalyzerAssetsNotRecorded);
            return (report, 0, string.Join(Environment.NewLine, lines));
        }, output, error, parse.GetValue(plain), token));
        root.Subcommands.Add(packagesCommand);

        var dependency = new Argument<string>("dependency") { Description = "Exact package or project library ID (case-insensitive)." };
        var (why, whyProject, whyTarget) = GraphCommand("why", "Explain a dependency.", dependency, everyProject: true);
        why.SetAction((parse, token) => ExecuteAsync(parse.GetValue(json), "why", async () =>
        {
            // The paths show ID/version, and that is what people paste.
            var name = parse.GetValue(dependency)!;
            if (name.Split('/') is [var id, var version] && NuGet.Versioning.NuGetVersion.TryParse(version, out _)) name = id;
            var input = ProjectInputs.ResolveInput(parse.GetValue(whyProject)!);
            var (graphs, unread) = await ReadGraphsAsync(input, parse.GetValue(whyTarget), needsAll: false, token).ConfigureAwait(false);
            var answers = graphs.Select(graph => new WhyReport(graph.SourcePath, graph.Target, GraphQueries.Explain(graph, IdOf(name, graph)), graph.ProjectPath)).ToArray();
            // net11.0/osx-arm64 repeats net11.0, so a runtime identifier has a word of its own only where it alone has the package.
            var reports = answers.Where(answer => !answer.Target.Contains('/') || !answers.Any(framework => framework.Project == answer.Project
                && framework.Target == answer.Target.Split('/')[0] && (framework.Trace.Found || !answer.Trace.Found))).ToArray();
            var report = (reports.FirstOrDefault(answer => answer.Trace.Found) ?? reports[0]) with { Project = null };
            if (reports.Length + unread.Count > 1 || IsSolution(input)) report = report with { Input = input, Reports = reports, UnreadProjects = unread };
            if (!report.Trace.Found) report = report with { Hint = Similar(graphs.SelectMany(graph => graph.Nodes), name) };
            return (report, report.Trace.Found ? 0 : unread.Count == 0 ? 1 : 2, RenderWhy(report));
        }, output, error, parse.GetValue(plain), token));
        root.Subcommands.Add(why);

        var (check, checkProject, checkTarget) = GraphCommand("check", "Check forbidden dependencies.", everyProject: true);
        var packages = new Option<string[]>("--forbid-package")
        {
            Description = "Forbidden package ID glob; repeat for multiple patterns. Supports * and ?.",
            Arity = ArgumentArity.OneOrMore
        };
        var projects = new Option<string[]>("--forbid-project")
        {
            Description = "Forbidden project library ID or recorded project path glob; repeat for multiple patterns.",
            Arity = ArgumentArity.OneOrMore
        };
        check.Options.Add(packages);
        check.Options.Add(projects);
        check.SetAction((parse, token) => ExecuteAsync(parse.GetValue(json), "check", async () =>
        {
            var (input, packageRules, projectRules) = (ProjectInputs.ResolveInput(parse.GetValue(checkProject)!), parse.GetValue(packages) ?? [], parse.GetValue(projects) ?? []);
            // A check with a rule that nothing can match passes whatever it reads: A,B or, with an empty variable, `$RULE --json`.
            foreach (var (option, rule) in packageRules.Where(rule => !PackagePattern().IsMatch(rule)).Select(rule => ("--forbid-package", rule))
                         .Concat(projectRules.Where(rule => rule.StartsWith('-')).Select(rule => ("--forbid-project", rule))))
                throw new InspectionException("invalid-argument", $"'{rule}' can match nothing. Write one pattern behind each {option}.");
            var (graphs, _) = await ReadGraphsAsync(input, parse.GetValue(checkTarget), needsAll: true, token).ConfigureAwait(false);
            var reports = graphs.Select(graph => GraphQueries.Check(graph, [.. packageRules], [.. projectRules], !OperatingSystem.IsLinux()) switch
            {
                Ward.Ok<PolicyReport> ok => ok.Value,
                Ward.Error<PolicyFailure> failure => throw new InspectionException(failure.Reason.Code, failure.Reason.Message, graph.ProjectPath),
            }).ToArray();
            // Frameworks of one project mostly share a violation, which is listed once.
            var report = reports is [var one] && !IsSolution(input) ? one : new PolicyReport(input, Joined(reports.Select(r => r.Target)), reports.All(r => r.Passed),
                [.. reports.SelectMany(r => r.Violations.Select(v => (r.Target, Violation: v))).GroupBy(v => (v.Violation.Pattern, v.Violation.Dependency.Id, RenderPath(v.Violation.Path)))
                    .Select(same => same.First().Violation with { Target = Joined(same.Select(v => v.Target)) })],
                [.. reports.SelectMany(r => r.UnresolvedDependencies).Distinct(StringComparer.OrdinalIgnoreCase)]);
            static string Joined(IEnumerable<string> targets) => string.Join(", ", targets.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));
            if (report.Passed)
            {
                string Count(string kind, string noun) => CliText.Plural(graphs.SelectMany(graph => graph.Nodes).Where(node => node.Kind == kind)
                    .Select(node => node.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count(), noun);
                string?[] looked = [packageRules.Length == 0 ? null : Count("package", "package"), projectRules.Length == 0 ? null : Count("project", "restored project reference")];
                report = report with { Summary = $"none of {string.Join(" and ", looked.OfType<string>())} in {Projects(graphs.Select(graph => graph.ProjectPath).Distinct(StringComparer.Ordinal).Count(), input)}"
                    + $" matches {string.Join(" or ", [.. packageRules, .. projectRules])}" };
            }
            return (report, report.Passed ? 0 : 1, report.Passed
                ? $"PASS: {report.Summary}."
                : string.Join(Environment.NewLine, report.Violations.GroupBy(v => $"FAIL: {v.Dependency.Kind} {v.Dependency.Id}/{v.Dependency.Version} matches '{v.Pattern}'.", StringComparer.Ordinal)
                    .SelectMany(same => same.Select(v => $"  {RenderPath(v.Path)}{(v.Target is null ? "" : $" ({v.Target})")}").Prepend(same.Key))));
        }, output, error, parse.GetValue(plain), token));
        root.Subcommands.Add(check);

        var assembly = new Command("assembly", "Inspect a DLL or EXE.");
        var assemblyFile = new Argument<string>("file") { Description = "Path to a managed DLL or EXE." };
        var type = new Option<string>("--type") { Description = "Public type metadata-name glob; use + for nested types and `N for generic arity." };
        assembly.Arguments.Add(assemblyFile);
        assembly.Options.Add(type);
        assembly.SetAction(parse => Execute(parse.GetValue(json), "assembly", () =>
        {
            var report = AssemblyInspector.Read(parse.GetValue(assemblyFile)!, parse.GetValue(type));
            if (parse.GetValue(type) is { } pattern and not "*" && report.Types.IsEmpty) throw InspectionException.NoTypeMatches("public type", pattern, report.Forwards);
            return (report, 0, RenderAssembly(report));
        }, output, error, parse.GetValue(plain)));
        root.Subcommands.Add(assembly);

        var reflection = new Command("reflection", "Find reflection and dynamic-code calls.");
        var reflectionFile = new Argument<string>("file") { Description = "Managed implementation DLL or EXE." };
        var failOnFindings = new Option<bool>("--fail-on-findings") { Description = "Return exit 1 when catalogued method references exist; this is a policy, not an AOT verdict." };
        reflection.Arguments.Add(reflectionFile);
        reflection.Options.Add(failOnFindings);
        reflection.SetAction(parse => Execute(parse.GetValue(json), "reflection", () =>
        {
            var report = ReflectionInspector.Read(parse.GetValue(reflectionFile)!);
            var written = report.Findings.Where(static finding => !finding.IsGenerated).ToArray();
            return (report, parse.GetValue(failOnFindings) && written.Length != 0 ? 1 : 0,
                $"Static method references: {written.Length}, and {report.Findings.Count - written.Length} in source-generated code; method bodies scanned: {report.MethodBodiesScanned}.{Environment.NewLine}" +
                string.Join(Environment.NewLine, written.Select(f => $"{f.Caller} IL_{f.IlOffset:x4} -> {f.TargetType}.{f.TargetMember} ({f.Category})"
                    + (f.DeclaredMethod is null ? "" : $"; declared method {f.DeclaredMethod}"))));
        }, output, error, parse.GetValue(plain)));
        root.Subcommands.Add(reflection);

        var aot = new Command("aot", "Inspect or try Native AOT.");
        var aotInspect = new Command("inspect", "Read compatibility declarations, code format and static reflection evidence. Does not establish AOT compatibility.");
        var aotFile = new Argument<string>("file") { Description = "Managed implementation DLL or EXE." };
        aotInspect.Arguments.Add(aotFile);
        aotInspect.SetAction(parse => Execute(parse.GetValue(json), "aot-inspect", () =>
        {
            var report = AotInspector.Read(parse.GetValue(aotFile)!);
            return (report, 0, $"Assessment: {report.Assessment}{Environment.NewLine}Code format: {report.ManagedCodeFormat}{Environment.NewLine}" +
                $"Declared AOT compatible: {report.DeclaredAotCompatible?.ToString() ?? "not recorded"}{Environment.NewLine}" +
                $"Reflection review points: {report.Reflection.Findings.Count(static finding => !finding.IsGenerated)}");
        }, output, error, parse.GetValue(plain)));
        aot.Subcommands.Add(aotInspect);

        var publish = new Command("publish", "Execute dotnet publish with Native AOT enabled. Runs build targets and writes output; requires explicit output directory.");
        var publishProject = new Argument<string>("project") { Description = "Existing .csproj; its directory determines SDK/global.json selection." };
        var publishRid = new Option<string>("--rid", "-r") { DefaultValueFactory = _ => System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier, Description = "Runtime identifier (default: that of this machine)." };
        var publishOutput = new Option<string>("--output", "-o") { Required = true, Description = "Dedicated directory for native output, intermediate artifacts and the log." };
        var publishFramework = new Option<string>("--framework", "-f") { Description = "Explicit target framework for a multi-targeted project." };
        var publishTimeout = SecondsOption("--timeout", 300, "Timeout in seconds (maximum 1800).");
        var dotnet = new Option<string>("--dotnet") { DefaultValueFactory = _ => "dotnet", Description = "dotnet executable; arguments are passed without a shell." };
        publish.Arguments.Add(publishProject);
        publish.Options.Add(publishRid);
        publish.Options.Add(publishOutput);
        publish.Options.Add(publishFramework);
        publish.Options.Add(publishTimeout);
        publish.Options.Add(dotnet);
        publish.SetAction(async (parse, token) =>
        {
            try
            {
                if (!parse.GetValue(json)) await error.WriteLineAsync($"Publishing {parse.GetValue(publishProject)} for {parse.GetValue(publishRid)} as Native AOT. This can take minutes.".AsMemory(), token).ConfigureAwait(false);
                var report = await AotPublishInspector.RunAsync(parse.GetValue(publishProject)!, parse.GetValue(publishRid)!,
                    parse.GetValue(publishOutput)!, TimeSpan.FromSeconds(parse.GetValue(publishTimeout)),
                    parse.GetValue(dotnet)!, token, parse.GetValue(publishFramework), machine?.Time).ConfigureAwait(false);
                if (parse.GetValue(json)) WriteJson(output, "aot-publish", report);
                else if (parse.GetValue(plain))
                    await output.WriteLineAsync(string.Join(Environment.NewLine, report.Diagnostics.Take(40).Select(diagnostic => diagnostic.Text)
                        .Concat(report.Diagnostics.Count > 40 ? [$"These are the first 40 of {report.Diagnostics.Count} diagnostics; --json has all."] : [])
                        .Append($"Publish: {report.Outcome}; exit code: {report.ExitCode}; log: {report.LogPath}")).AsMemory(), token).ConfigureAwait(false);
                else TerminalRenderer.Render("aot-publish", report, output);
                return report.Outcome switch { "succeeded" => 0, "failed" => 1, _ => 2 };
            }
            catch (OperationCanceledException)
            {
                return Error("Publish audit cancelled before completion.", parse.GetValue(json), output, error, parse.GetValue(plain), "cancelled");
            }
            catch (Exception ex) when (IsInputError(ex))
            {
                return Error(ex, parse.GetValue(json), output, error, parse.GetValue(plain));
            }
        });
        aot.Subcommands.Add(publish);
        root.Subcommands.Add(aot);

        var sdk = new Command("sdk", "Show which SDK a folder selects, and why.");
        var sdkDirectory = new Argument<string>("input") { Description = "Project, working directory, or explicit SDK directory (default: current directory).", Arity = ArgumentArity.ZeroOrOne, DefaultValueFactory = _ => "." };
        sdk.Arguments.Add(sdkDirectory);
        sdk.SetAction((parse, token) => ExecuteAsync(parse.GetValue(json), "sdk", async () =>
        {
            var (directory, reason) = await ProjectInputs.ResolveSdkAsync(parse.GetValue(sdkDirectory)!, token).ConfigureAwait(false);
            var report = SdkInspector.Read(directory) with { Notes = reason is null ? [] : [reason] };
            return (report, 0, string.Join(Environment.NewLine, [$"SDK: {report.SdkDirectory}", .. report.Notes,
                $"Native CLI payload: {report.NativeCliPayloadPresent}", $"Roslyn: {report.RoslynInformationalVersion}"]));
        }, output, error, parse.GetValue(plain), token));
        root.Subcommands.Add(sdk);

        var processes = new Command("processes", "List .NET processes.");
        processes.SetAction((parse, token) => ExecuteAsync(parse.GetValue(json), "processes", async () =>
        {
            var report = new ProcessReport(await RuntimeInspector.ProcessesAsync().ConfigureAwait(false));
            return (report, 0, string.Join(Environment.NewLine, report.Processes.Select(p => $"{p.ProcessId}\t{DescribeProcess(p)}")));
        }, output, error, parse.GetValue(plain), token));
        root.Subcommands.Add(processes);

        var runtime = new Command("runtime", "List the assemblies a process has loaded, and from where.");
        var pid = new Option<int>("--pid") { Required = true, Description = "Target process ID, from ref processes." };
        var seconds = SecondsOption("--seconds", 1, "Observation window, 0.1–30 seconds.");
        var timeout = SecondsOption("--timeout", 30, "Total timeout including rundown, in seconds (maximum 300).");
        runtime.Options.Add(pid);
        runtime.Options.Add(seconds);
        runtime.Options.Add(timeout);
        // Older copies of the ref skill still pass it.
        runtime.Options.Add(new Option<bool>("--modules") { Hidden = true, Description = "The paths are always shown." });
        runtime.SetAction((parse, token) => ExecuteTextAsync(parse.GetValue(json), "runtime", async () =>
        {
            var report = await RuntimeInspector.CaptureAsync(parse.GetValue(pid),
                TimeSpan.FromSeconds(parse.GetValue(seconds)), TimeSpan.FromSeconds(parse.GetValue(timeout)), token).ConfigureAwait(false);
            return (report, report.IsConclusive ? 0 : 2);
        }, RenderRuntime, output, error, token));
        root.Subcommands.Add(runtime);

        AddLayersCommand(root, json, plain, output, error);
        AddEffectsCommand(root, json, output, error);
        AddShapesCommand(root, json, plain, output, error);
        AddApiCommand(root, json, plain, output, error, packageSource);
        AddDiffCommand(root, json, plain, output, error, input, isInteractive, packageSource);
        AddReviewCommand(root, json, plain, output, error);
        AddWarningsCommand(root, json, output, error, machine);
        AddOutdatedCommand(root, json, output, error, machine);
        AddCleanupCommand(root, json, output, error, machine);
        AddSuppressionsCommand(root, json, output, error, machine);
        AddUnusedCommand(root, json, output, error, machine);
        AddUpdateCommand(root, json, plain, output, error);
        CliHelp.Configure(root, json, output, error);
        var parsed = root.Parse(args.Length == 0 ? ["--help"] : args);
        var unrecognized = parsed.Action?.ClearsParseErrors != true ? UnrecognizedOptions(parsed) : [];
        if ((parsed.Errors.Count != 0 || unrecognized.Count != 0) && ApiVersionAsOption(args) is { } versionHint)
            return Error(versionHint, parsed.GetValue(json), output, error, parsed.GetValue(plain));
        if (parsed.Errors.Count != 0)
            return Error(string.Join(Environment.NewLine, parsed.Errors.Select(e => e.Message)),
                parsed.GetValue(json), output, error, parsed.GetValue(plain));
        if (unrecognized.Count != 0)
            return Error(string.Join(Environment.NewLine, unrecognized), parsed.GetValue(json), output, error, parsed.GetValue(plain));
        if (parsed.Action?.ClearsParseErrors != true && parsed.GetValue(json) && parsed.GetValue(plain))
            return Error("Choose either --json or --plain.", true, output, error);
        return await parsed.InvokeAsync(new InvocationConfiguration
        {
            Output = output,
            Error = error,
            EnableDefaultExceptionHandler = false
        }, cancellationToken).ConfigureAwait(false);
    }

    internal const string AnalyzerAssetsNotRecorded =
        "Analyzer assets: not recorded. The restore did not set RestoreEnableAnalyzerAssets.";

    // System.CommandLine 3.0.1 binds an unrecognized `-x` or `--x` to an open positional argument, or to an option
    // that takes several values per name (`warnings --files a.cs --gates`), instead of reporting it: a mistyped flag
    // became a path lookup or, in `ref why --nope <project>`, a valid-looking "no path" answer with exit 1. Before
    // `--`, a token that starts with `-` is taken as a value only right after an option's name; after `--` it is
    // literal. Tokens are compared by reference, because the same text can stand on both sides of `--`.
    // `ref api <id> --version <v>`: --version is ref's own option, so the version became a stray argument and the
    // message said only "Unrecognized command or argument '<v>'" (an agent wrote it that way on 2026-12-12).
    private static string? ApiVersionAsOption(string[] args)
    {
        var apiIndex = -1;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--") return null;
            if (args[i].StartsWith('-')) continue;
            if (args[i] == "api") apiIndex = i;
            break;
        }
        if (apiIndex < 0) return null;
        string? version = null;
        string? package = null;
        for (var i = apiIndex + 1; i < args.Length; i++)
        {
            if (args[i] == "--")
            {
                if (package is null && i + 1 < args.Length) package = args[i + 1];
                break;
            }
            if (args[i] == "--version")
            {
                if (i + 1 < args.Length && !args[i + 1].StartsWith('-')) version ??= args[++i];
                continue;
            }
            if (args[i].StartsWith("--version=", StringComparison.Ordinal))
            {
                var value = args[i]["--version=".Length..];
                if (value.Length != 0 && !value.StartsWith('-')) version ??= value;
                continue;
            }
            if (args[i] is "--source" or "--framework" or "-f" or "--since" or "--type")
            {
                i++;
                continue;
            }
            if (args[i].StartsWith('-')) continue;
            package ??= args[i];
        }
        if (version is null) return null;
        return $"The version is the second argument, not an option: ref api {package ?? "<PackageId>"} {version}. "
               + "--version prints ref's own version.";
    }

    private static List<string> UnrecognizedOptions(ParseResult parsed)
    {
        var tokens = parsed.Tokens.TakeWhile(t => t.Type != TokenType.DoubleDash).ToList();
        var position = new Dictionary<Token, int>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < tokens.Count; i++) position[tokens[i]] = i;
        bool LooksLikeOption(Token token) => token.Value is ['-', _, ..] && position.ContainsKey(token);

        List<string> unknown = [];
        for (var command = parsed.CommandResult; command is not null; command = command.Parent as CommandResult)
        {
            foreach (var child in command.Children)
            {
                if (child is ArgumentResult argument)
                    unknown.AddRange(argument.Tokens.Where(LooksLikeOption).Select(token =>
                        $"Unrecognized option '{token.Value}'. A path or name that starts with '-' goes after '--'."));
                else if (child is OptionResult option)
                    unknown.AddRange(option.Tokens.Where(token => LooksLikeOption(token) && tokens[position[token] - 1].Type != TokenType.Option)
                        .Select(token => $"Unrecognized option '{token.Value}'. Repeat {option.Option.Name} before a value that starts with '-'."));
            }
        }
        return unknown;
    }

    private static Option<double> SecondsOption(string name, double defaultSeconds, string description) => new(name)
    {
        Description = description,
        DefaultValueFactory = _ => defaultSeconds,
        CustomParser = result =>
        {
            var text = result.Tokens[0].Value;
            var parsed = double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
                || double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out seconds);
            if (parsed && Math.Abs(seconds) < TimeSpan.MaxValue.TotalSeconds)
                return seconds;

            result.AddError($"Invalid duration '{text}' for {name}. Specify seconds without digit grouping.");
            return default;
        }
    };

    private static (Command Command, Argument<string> Project, Option<string> Target) GraphCommand(string name, string description, Argument? leading = null, bool everyProject = false)
    {
        var command = new Command(name, description);
        var project = new Argument<string>("project") { Description = $"Project, .slnx or .sln solution or directory {(everyProject ? "with any number of projects" : "with one project")}, or restored assets file (default: current directory).", Arity = ArgumentArity.ZeroOrOne, DefaultValueFactory = _ => "." };
        var target = new Option<string>("--framework", "-f") { Description = "Exact target key or TFM[/RID]. " + (everyProject ? "Default: every framework." : "Required when the project has several frameworks.") };
        if (leading is not null) command.Arguments.Add(leading);
        command.Arguments.Add(project);
        command.Options.Add(target);
        return (command, project, target);
    }

    private static async Task<DependencyGraph> ReadGraphAsync(string input, string? target, CancellationToken token)
    {
        var resolved = await ProjectInputs.ResolveAsync(input, token).ConfigureAwait(false);
        return AssetsInspector.Read(resolved.AssetsPath, target);
    }

    // The graphs of every project of a solution or directory, and the projects that could not be read. Four are read
    // at a time, because each one costs a `dotnet msbuild` call.
    private static async Task<(IReadOnlyList<DependencyGraph> Graphs, IReadOnlyList<ErrorReport> Unread)> ReadGraphsAsync(
        string input, string? target, bool needsAll, CancellationToken token)
    {
        var projects = ProjectInputs.FindInputs(input);
        var graphs = new IReadOnlyList<DependencyGraph>[projects.Count];
        var errors = new ErrorReport?[projects.Count];
        await Parallel.ForAsync(0, projects.Count, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = token }, async (index, stop) =>
        {
            try
            {
                var resolved = await ProjectInputs.ResolveAsync(projects[index], stop).ConfigureAwait(false);
                graphs[index] = AssetsInspector.ReadGraphs(resolved.AssetsPath, target);
            }
            catch (Exception error) when (projects.Count > 1 && IsInputError(error))
            {
                graphs[index] = [];
                errors[index] = Describe(error) with { Input = projects[index] };
            }
        }).ConfigureAwait(false);
        var read = graphs.SelectMany(graph => graph).ToArray();
        // --framework leaves out the projects that are not for it, unless that would be all of them.
        var unread = errors.OfType<ErrorReport>().Where(error => read.Length == 0 || error.Code != "target-not-found").ToArray();
        if (read.Length == 0 || (needsAll && unread.Length != 0))
            throw new InspectionException(unread[0].Code, string.Join(Environment.NewLine, UnreadLines(unread, input))
                + (unread[0].Code == "restore-required" ? Environment.NewLine + "Restore each by its path, or name a solution or project without it." : ""),
                Path.GetFullPath(input), unread.SelectMany(error => error.Candidates ?? []).Distinct(StringComparer.Ordinal).ToArray() is { Length: > 0 } targets ? targets : null);
        return (read, unread);
    }

    // The ID of a project is its package ID, such as ANcpLua.Ward for Ward.Analyzers.csproj, and people know it by its file.
    private static string IdOf(string name, DependencyGraph graph)
        => graph.Nodes.Any(node => node.Id.Equals(name, StringComparison.OrdinalIgnoreCase)) ? name
            : graph.Nodes.FirstOrDefault(node => node.Kind == "project" && new[] { Path.GetFileName(node.ProjectPath), Path.GetFileNameWithoutExtension(node.ProjectPath) }
                .Contains(Path.GetFileName(name), StringComparer.OrdinalIgnoreCase))?.Id ?? name;

    // Part of a name, such as Swashbuckle for Swashbuckle.AspNetCore, finds nothing, which reads like "we don't use it".
    private static string? Similar(IEnumerable<DependencyNode> nodes, string name)
    {
        var similar = nodes.Where(node => node.Kind != "root" && node.Id.Contains(name.Trim('*', '?'), StringComparison.OrdinalIgnoreCase)).Select(node => node.Id)
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        return similar.Length == 0 || similar.Contains(name, StringComparer.OrdinalIgnoreCase) ? null
            : $"Nothing is called {name}. Similar: {string.Join(", ", similar.Take(5))}{(similar.Length > 5 ? $" and {similar.Length - 5} more" : "")}";
    }

    private static async Task<int> ExecuteAsync<T>(bool json, string kind, Func<Task<(T Data, int ExitCode, string Text)>> operation,
        TextWriter output, TextWriter error, bool plain = false, CancellationToken token = default) where T : notnull
    {
        try
        {
            var result = await operation().ConfigureAwait(false);
            if (json) WriteJson(output, kind, result.Data);
            else if (plain) await output.WriteLineAsync(result.Text.AsMemory(), token).ConfigureAwait(false);
            else TerminalRenderer.Render(kind, result.Data, output);
            return result.ExitCode;
        }
        catch (OperationCanceledException ex) { return Error(ex, json, output, error, plain); }
        catch (Exception ex) when (IsInputError(ex)) { return Error(ex, json, output, error, plain); }
    }

    private static async Task<int> ExecuteTextAsync<T>(bool json, string kind,
        Func<Task<(T Data, int ExitCode)>> operation, Func<T, string> render,
        TextWriter output, TextWriter error, CancellationToken token) where T : notnull
    {
        try
        {
            var (data, exitCode) = await operation().ConfigureAwait(false);
            if (json) WriteJson(output, kind, data);
            else await output.WriteAsync((render(data) + "\n").AsMemory(), token).ConfigureAwait(false);
            return exitCode;
        }
        catch (OperationCanceledException exception) { return Error(exception, json, output, error, plain: true); }
        catch (Exception exception) when (IsInputError(exception)) { return Error(exception, json, output, error, plain: true); }
    }

    private static int Error(Exception exception, bool json, TextWriter output, TextWriter error, bool plain = false)
    {
        var report = Describe(exception);
        return Error(report.Message, json, output, error, plain, report.Code, report.Input, report.Candidates);
    }

    private static ErrorReport Describe(Exception exception) => new(exception switch
        {
            InspectionException inspection => inspection.Code,
            OperationCanceledException => "cancelled",
            FileNotFoundException => "file-not-found",
            DirectoryNotFoundException => "directory-not-found",
            UnauthorizedAccessException => "access-denied",
            BadImageFormatException or JsonException => "invalid-artifact",
            ArgumentException => "invalid-argument",
            System.ComponentModel.Win32Exception => "tool-unavailable",
            _ => "io-error"
        }, exception.Message,
        exception is InspectionException specific ? specific.Input : (exception as FileNotFoundException)?.FileName,
        (exception as InspectionException)?.Candidates);

    private static int Execute<T>(bool json, string kind, Func<(T Data, int ExitCode, string Text)> operation,
        TextWriter output, TextWriter error, bool plain = false) where T : notnull
    {
        try
        {
            var result = operation();
            if (json) WriteJson(output, kind, result.Data);
            else if (plain) output.WriteLine(result.Text);
            else TerminalRenderer.Render(kind, result.Data, output);
            return result.ExitCode;
        }
        catch (Exception ex) when (IsInputError(ex))
        {
            return Error(ex, json, output, error, plain);
        }
    }

    private static bool IsInputError(Exception ex) => ex is InspectionException or IOException or UnauthorizedAccessException
        or BadImageFormatException or ArgumentException or JsonException or System.ComponentModel.Win32Exception;

    internal static int Error(string message, bool json, TextWriter output, TextWriter error, bool plain = false, string code = "invalid-argument", string? input = null, IReadOnlyList<string>? candidates = null)
    {
        if (json) WriteJson(output, "error", new ErrorReport(code, message, input, candidates));
        else if (plain)
        {
            error.WriteLine($"error [{code}]: {message}");
            if (input is not null) error.WriteLine($"Input: {input}");
            foreach (var candidate in candidates ?? []) error.WriteLine($"  {candidate}");
        }
        else TerminalRenderer.Render("error", new ErrorReport(code, message, input, candidates), error);
        return 2;
    }

    private static void WriteJson<T>(TextWriter output, string kind, T data)
        => output.WriteLine(JsonSerializer.Serialize(new ReportEnvelope<T>(2, kind, data),
            RefTraceJsonContext.Default.Options.GetTypeInfo<ReportEnvelope<T>>()));

    internal static HashSet<string> DirectDependencyIds(DependencyGraph graph)
        => graph.Edges.Where(e => e.From == graph.RootId).Select(e => e.To).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static string RenderGraph(DependencyGraph graph)
    {
        var direct = DirectDependencyIds(graph);
        List<string> lines =
        [
            $"Project: {graph.ProjectPath}", $"Target: {graph.Target}", $"Evidence: {graph.SourcePath}",
            .. graph.Nodes.Where(n => n.Id != graph.RootId).Select(n =>
                $"  {(direct.Contains(n.Id) ? "direct" : "transitive"),-10} {n.Kind,-8} {n.Id}/{n.Version}"),
            .. graph.UnresolvedDeclarations.Select(d => $"  unresolved declaration: {d}")
        ];
        return string.Join(Environment.NewLine, lines);
    }

    private static string RenderPath(Ward.EquatableArray<DependencyNode> path)
        => string.Join(" -> ", path.Select(n => n.Kind == "root" ? n.ProjectPath ?? n.Id : $"{n.Id}/{n.Version}"));

    private static string RenderWhy(WhyReport why) => string.Join(Environment.NewLine, (why.Reports ?? [why]).Where(report => report.Trace.Found)
        .SelectMany(report => new[] { report.Project is null ? null : WhyHeading(report), RenderPath(report.Trace.Path), AlsoThrough(report.Trace) })
        .Concat(WhyNotes(why)).Where(line => line is not null));

    internal static string WhyHeading(WhyReport report)
        => report.Project is null ? report.Target : $"{Path.GetFileNameWithoutExtension(report.Project)} ({report.Target})";

    internal static string? AlsoThrough(DependencyTrace trace)
        => trace.AlsoThrough.IsEmpty ? null : "Also through: " + string.Join(", ", trace.AlsoThrough);

    // What stands below the paths. A project is named with a framework only when another one of it has the dependency.
    internal static IEnumerable<string> WhyNotes(WhyReport why)
    {
        var projects = (why.Reports ?? []).GroupBy(report => report.Project, StringComparer.Ordinal).ToArray();
        var missing = projects.SelectMany(project => project.Any(report => report.Trace.Found)
            ? project.Where(report => !report.Trace.Found).Select(WhyHeading) : [Path.GetFileNameWithoutExtension(project.Key!)]).ToArray();
        if (why.Hint is not null) yield return why.Hint;
        else if (!why.Trace.Found) yield return $"No dependency path to '{why.Trace.Dependency}' in {(why.Input is null ? why.Target : Projects(projects.Length, why.Input))}.";
        else if (missing.Length != 0) yield return "Not in: " + string.Join(", ", missing);
        foreach (var line in UnreadLines(why.UnreadProjects ?? [], why.Input ?? "")) yield return line;
    }

    // "18 projects of Shop.slnx": one that the solution doesn't list was not read, and the answer is not about it.
    private static string Projects(int count, string input) => CliText.Plural(count, "project") + (IsSolution(input) ? " of " + Path.GetFileName(input) : "");

    private static bool IsSolution(string input) => Path.GetExtension(input).StartsWith(".sln", StringComparison.OrdinalIgnoreCase);

    // By their paths from the solution or directory: two projects can have one name, and dotnet restore takes a path.
    private static IEnumerable<string> UnreadLines(IReadOnlyList<ErrorReport> unread, string input)
        => unread.GroupBy(error => error.Code == "restore-required" ? "" : $" ({CliText.OneLine(error.Message)})", StringComparer.Ordinal)
            .Select(group => $"Not {(group.Key.Length == 0 ? "restored" : "read")}: {string.Join(", ", group.Select(error => Path.GetRelativePath(IsSolution(input) ? Path.GetDirectoryName(input)! : input, error.Input!)))}{group.Key}");

    // A package ID with wildcards.
    [GeneratedRegex(@"^[\w*?][\w.*?-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex PackagePattern();

    internal static string DescribeProcess(DiagnosticProcess process)
        => string.IsNullOrEmpty(process.EntryAssembly) || process.EntryAssembly == process.Name ? process.Name : $"{process.Name} {process.EntryAssembly}";

    // The directory tells two copies of one DLL apart. Those of the shared frameworks come last: nearly every process has them.
    internal static string RenderRuntime(RuntimeReport report)
    {
        List<string> lines =
        [
            $"ref runtime  PID {report.ProcessId} {report.ProcessName}  ({report.StartedAtUtc:u}, {CliText.Time((report.FinishedAtUtc - report.StartedAtUtc).TotalSeconds)})",
            report.IsConclusive ? $"COMPLETE  all {report.Assemblies.Count} assemblies that were loaded in this time"
                : report.Assemblies.Count == 0 ? "INCONCLUSIVE  the process named no assembly; one published with Native AOT has none"
                : "INCONCLUSIVE  assemblies can be missing: " + (report.EventsLost == 0 ? "the process did not finish its list" : $"{report.EventsLost} events were lost")
        ];
        // An assembly without a file has only its name as path.
        var directories = report.Assemblies.GroupBy(assembly => Path.GetDirectoryName(assembly.Modules.FirstOrDefault()?.IlPath) ?? "")
            .OrderBy(group => group.Key.Replace('\\', '/').Contains("/shared/Microsoft.", StringComparison.Ordinal))
            .ThenBy(group => group.Key.Length == 0).ThenBy(group => group.Key, StringComparer.Ordinal);
        foreach (var directory in directories)
        {
            lines.AddRange(["", directory.Key.Length == 0 ? "(no file: loaded from bytes or made at run time)" : directory.Key]);
            lines.AddRange(directory.Select(assembly =>
                $"  {assembly.FullName.Replace(", Version=", " ", StringComparison.Ordinal).Split(", ")[0]}{(assembly.UnloadObserved ? " (unloaded)" : "")}"));
        }
        return string.Join('\n', lines);
    }

    private static string RenderAssembly(AssemblyReport report)
    {
        List<string> lines =
        [
            $"Assembly: {report.Identity.Name}, Version={report.Identity.Version}",
            $"Target framework: {report.TargetFramework ?? "not recorded"}",
            $"File version: {report.FileVersion ?? "not recorded"}",
            $"Informational version: {report.InformationalVersion ?? "not recorded"}",
            $"MVID: {report.ModuleVersionId}",
            $"Reference assembly: {report.IsReferenceAssembly}",
            $"Memory-safety rules: {report.MemorySafetyRulesVersion?.ToString(CultureInfo.InvariantCulture) ?? "not recorded"}",
            $"Evidence: {report.SourcePath}",
            "Static assembly references:",
            .. report.References.Select(r => $"  {r.Name}, Version={r.Version}, PublicKeyToken={r.PublicKeyToken ?? "none"}")
        ];
        foreach (var type in report.Types)
        {
            lines.Add($"Type: {DescribeType(type)}");
            lines.AddRange(type.Members.Select(m => $"  {ApiText.Line(m)}"));
            lines.AddRange(type.Notes.Select(note => $"  note: {note}"));
        }
        return string.Join(Environment.NewLine, lines);
    }

    internal static string DescribeType(ApiType type) => ApiText.Declaration(type);
}
