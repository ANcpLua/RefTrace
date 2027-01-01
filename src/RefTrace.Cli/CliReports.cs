using RefTrace.Core;
using RefTrace.Runtime;

namespace RefTrace.Cli;

internal sealed record ReportEnvelope<T>(int SchemaVersion, string Kind, T Data);
internal sealed record ErrorReport(string Code, string Message, string? Input = null, IReadOnlyList<string>? Candidates = null);
// Asked of several projects or frameworks, it is the first one that has the dependency, and Reports holds them all.
internal sealed record WhyReport(string SourcePath, string Target, DependencyTrace Trace, string? Project = null, string? Input = null,
    IReadOnlyList<WhyReport>? Reports = null, IReadOnlyList<ErrorReport>? UnreadProjects = null, string? Hint = null);
internal sealed record ProcessReport(IReadOnlyList<DiagnosticProcess> Processes);
internal sealed record PackageItem(string Id, string Version, bool Direct,
    IReadOnlyCollection<string>? CompileAssets = null, IReadOnlyCollection<string>? RuntimeAssets = null,
    IReadOnlyCollection<string>? AnalyzerAssets = null);
internal sealed record PackageReport(string SourcePath, string Target, IReadOnlyList<PackageItem> Packages,
    IReadOnlyList<string> UnresolvedDependencies, bool AnalyzerAssetsRecorded, string? Hint = null);
