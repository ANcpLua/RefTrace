# Architecture and evidence

RefTrace keeps the meaning and provenance of each result explicit. The initial dependency
graph is one source of evidence; it is not stretched into a model for every later feature.

## Module boundaries

```mermaid
flowchart TD
    CLI[CLI: commands, JSON, terminal] --> Assets[Assets: NuGet restore adapter]
    CLI --> Metadata[Metadata: PE and IL readers]
    CLI --> Model[Model: reports and graph queries]
    Assets --> Model
    Metadata --> Model
    CLI --> Runtime[Runtime: EventPipe observer]
    Runtime --> Model
    CLI --> Build[Build: project inputs, publish audit, engines]
    Build --> Model
    Build --> Assets
    Build --> Metadata
    Build -. hands to MSBuild .-> Logger[BuildLogger: MSBuild logger]
```

`Model` has no runtime package dependencies (`ANcpLua.Ward` runs at build time via `ANcpLua.NET.Sdk`,
and `<WardTypes>true</WardTypes>` compiles `Ward.Option<T>`, `Ward.Result<T, TError>`, and `Ward.EquatableArray<T>`). `Metadata` uses the BCL and Model; it has no NuGet,
TraceEvent or Spectre dependency. `Assets` owns the NuGet client dependency (`NuGet.ProjectModel`
and `System.Security.Cryptography.Pkcs`). `Runtime`
owns the diagnostic client and TraceEvent. `Build` owns subprocess execution, and asks `Assets`
which of two versions is newer. Spectre
belongs only to the CLI. The terminal renderer never decides whether a finding is valid.

Callers reference the owning modules directly. The shared `RefTrace.Core` namespace spans
`RefTrace.Model` and `RefTrace.Assets`; the types of `RefTrace.Metadata` use namespace
`RefTrace.Metadata`. There is no forwarding assembly. Until 2027-01-01 two classes of Metadata were
in `RefTrace.Core` as well, which made the two namespaces need each other; `ref layers --mermaid` showed
it, and `make layers` keeps it from coming back.
CLI JSON schema 2 and the dependency-first `why` syntax are the current contracts of the 0.x versions.

`ReleaseCatalog` uses NuGet's version comparer and holds the one rule for "is there a newer
version": a stable version is compared with stable releases, a prerelease with prereleases too.
`ref versions`, through it `ref review`, and `ref outdated` all ask there. The C# 15
`ReleaseDecision` union keeps the two outcomes explicit, with exhaustive switch expressions and
default-value rejection.
The installed `ref review` command evaluates the target projects, writes an input manifest,
and launches its bundled Python collector. The collector calls the same installed
RefTrace DLL and optional ILSpy probes and stores their evidence;
it does not implement a second NuGet version parser or mutate dependency pins.
For `ref api`, `PackageFeed` reads a NuGet V3 source over HTTPS, `PackageArchive` selects the assemblies of one
framework folder, and `ApiComparison` in the Model compares two listings. The review collector keeps its own
transport and cache in Python.
`ProjectInputs` resolves assets through MSBuild rather than assuming an output layout.
`ApiSurface` decodes declared signatures from metadata without loading the inspected DLL.
`ProcessCapture` owns cancellation, deadlines, child termination and both output pipes.
`WarningsInspector` runs `dotnet build` and `jb inspectcode` side by side and joins their findings.
`BuildEvents` and `InspectCodeSarif` adapt the two formats; `DiagnosticRows` decides which findings
of the two engines are the same one. The CLI only prints the joined rows. `RuleInputs` names the files that
decide what the engines report, so that jb's cache is never older than a rule, and `NoWarnIds` what the
projects' `NoWarn` keeps out of both reports. `JudgedProjects` compares the projects the solution lists with
the ones its build starts: jb leaves out what the build skips, and the report names what one engine alone judges.
`RefTrace.BuildLogger` is the one assembly that runs outside the tool: MSBuild loads it into the build of
the judged solution, where it writes each warning and error, and each project the build starts, as one line
of JSON. The build's findings come
from those events and not from the console text, which prints a message of several lines as several
diagnostics. It targets `netstandard2.0`, has no runtime dependency of its own (it compiles against
`Microsoft.Build.Framework` with `ExcludeAssets="runtime" PrivateAssets="all"`), and the tool never loads it.
`SuppressionsInspector` runs one measuring build whose compiler logs name what each `#pragma` and attribute hides,
and with `--measure` the build and jb in a copy without ReSharper comments and lowered rule keys. `CSharpText` tells
code from comments, directives and literals without parsing C#; `SourceSuppressions` and `ProjectSuppressions`
read the suppressions a repository writes, `Attribution` decides which one silenced each finding, `Annotation`
reads the grammar that says why one stays and when it can go, `SuppressionScope` names where each belongs, and
`SuppressionBaseline` asks Git which ones the branch added since its merge base with the default branch.
`OutdatedInspector` asks `dotnet list package`, `dotnet package search` and Microsoft's release index
(`DotNetReleases`) and compares versions through `ReleaseCatalog`. `CleanupInspector` hands `jb cleanupcode`
the named files and asks Git which other files changed. `UnusedInspector` combines MSBuild evaluations,
`AssetsInspector.ReadTargetAssets`, `LayersInspector`, `AssemblyUsageInspector` (which detects PE references,
dynamic-loading caveats and `[Conditional]` attribute types via `System.Reflection.Metadata` without Roslyn),
and `ConditionalAttributeScanner` (over `CSharpText`) to classify direct references via the C# 15
`PackageUsageOutcome` union and report dead packages, dead CPM `<PackageVersion>` entries, over-scoped shared
`.props` references, helper-library fan-out bloat, and SDK/transitive bloat. `MachineHost` is what the solution
commands take from the machine: processes, the cache folder, the Rider installation and the release index; tests
replace it.

`EffectsInspector` answers `ref effects`. `EffectProgram` opens the scanned assemblies together and resolves tokens,
overrides and interface implementations. `MethodEffects` interprets one method body: it follows each value along the
control flow to the objects it can be, keeps what those objects hold for the whole body, and condenses the result into an
`EffectSummary`, which says which paths from a parameter are written and what is returned. `EffectSolver` reads
callees before their callers, repeats the ones that call each other in circles, and then searches the shortest way
from each method to each effect. What code outside the scan does is known by name alone, in `EffectCatalog` (clock,
files, culture and the like) and `ExternalCalls` (what it writes to and hands back). Summaries, circles and the fan-out of one
call are bounded. Each bound drops knowledge, so it can hide an effect and doesn't invent one. `CallGraphBuilder` is the simpler graph
that `ref shapes` uses for reachability.

## Report serialization and usage analysis

`RefTraceJsonContext` generates the JSON serializers for CLI report envelopes. Some
report properties carry evidence exposed only in JSON; the compact terminal views
do not read every property. The generated serializers are their production consumers.

`RefTrace.sln.DotSettings` includes source-generated files in JetBrains solution-wide
analysis so those reads participate in unused-member checks. Rider uses this shared
solution setting. The gate, `make warnings`, builds the Release solution with warnings-as-errors
and code-style analyzers enabled (`Directory.Build.props` and `ANcpLua.NET.Sdk`, including
`EnforceCodeStyleInBuild=true`), restores `jb`, and runs `ref warnings RefTrace.slnx --gate -c
Release --rider-only` of the working tree, which reads the same shared settings without
solution-wide analysis: `build` fails on any warning or error of the build, and `ref warnings`
fails on any warning or error of Rider. `make purity` then runs the built CLI
(`artifacts/bin/RefTrace.Cli/release/RefTrace.Cli.dll effects
artifacts/bin/RefTrace.Model/release/RefTrace.Model.dll --pure`) over the compiled model assembly
and checks that no tracked `*.cs` file holds `"WD8901`.

## Different questions require different evidence

| Question | Source | What it establishes |
| --- | --- | --- |
| Why is a package in this restored target? | `project.assets.json` | Selected versions, asset groups and recorded dependency edges |
| What does a DLL declare/reference? | PE/ECMA-335 metadata | Identity, attributes, static references, declared/forwarded types |
| What API does a package version declare? | Package bytes from the source, PE metadata | Declared public and protected signatures of one framework folder; not behavior |
| Where are known reflection APIs referenced? | Method-body IL | Static calls/delegate targets at exact offsets; not execution or reachability |
| What does a method touch, and is it pure? | Method-body IL of the scanned assemblies, portable PDBs | Paths by which code can reach an effect or write to memory it does not own; not that it runs, and nothing about code outside the scan beyond the catalogue |
| Do namespaces or types cross layer boundaries or form cycles? | Metadata signatures, attributes, fields and IL references | Static dependency edges and Tarjan SCC cycles; not reflection, dynamic loading, or string-based DI resolution |
| What mechanical shapes, dead methods, DI traps or gate keys are present? | Static reachability, constructor/registration graph, decorator delegation, `ldstr` gate calls | Unreachable non-public methods, captive dependencies, constructor cycles, wrappers and literal gate keys; not factory delegates or dynamically computed keys |
| What loaded in this process? | EventPipe + completed rundown | Observed assemblies/modules over a recorded interval; not an atomic snapshot |
| Does this configured app publish with Native AOT? | Explicit SDK publish | That command's SDK, RID, output, compiler diagnostics and exit status |
| Which warnings do the build and Rider report? | The warning and error events of a full rebuild into a separate folder, and InspectCode's SARIF report | The findings of that SDK, that jb version and the repository's settings for the files on disk; not what another jb version or a machine's personal Rider settings would show |
| Which pinned versions are behind? | `dotnet list package --outdated`, `dotnet package search`, Microsoft's .NET release index | What those sources listed at that moment for the versions the repository pins; not whether a newer version works |
| What do the repository's suppressions silence, and which can go? | Compiler SARIF `suppressions` log, a build with `NoWarn` emptied, optional copy run with `--measure` | What each suppression silences and whether its annotation trigger is met (issues checked with `--online`); unexecuted code is marked unmeasured, never dead |
| How are the named files formatted under Rider's style? | `jb cleanupcode` on the named files and Git status/content hashes | In-place formatting/syntax edits for those files; exit 1 if any other non-`bin`/`obj` file changed while jb ran |
| Which NuGet dependencies are dead, over-scoped, leaking via helper fan-out, or bloated? | MSBuild evaluation, `project.assets.json`, PE/IL metadata (`LayersInspector`, `AssemblyUsageInspector`), and compiled C# files (`CSharpText`) | Static references, verified `[Conditional]` attribute usages, non-IL asset classifications, reachability across helper libraries, and `ref why` chains; dynamic loading is flagged as a caveat rather than guessed |

An `IsAotCompatible` declaration is not a publish result. No matching reflection call is
not proof of no reflection. A native executable is not automatically a .NET Native AOT
executable. A dependency-policy pass is not a vulnerability/security verdict.

## Extension rules

* Keep raw evidence and its source in reports; mark unsupported or incomplete evidence.
* Add new artifact formats in their adapter, with fixtures for version/alias/invalid cases.
* Change the reflection catalog version when matching semantics change. Tests must cover
  operand boundaries, framework facades, generic calls and known benign cases.
* Do not hide compiler diagnostics or turn missing metadata/rundown into a successful check.
* Keep package SemVer, JSON schema version and reflection catalog version independent.
* Bump the JSON schema when fields change meaning. In the 0.x versions (no API-freeze
  baseline yet), change APIs directly and update their consumers rather than adding
  compatibility layers.
* Native AOT validation belongs to an application with a concrete RID and reachable code.
  Keep metadata-only validation separate from the full CLI/diagnostics dependency closure.
* Audit existing projects in their original SDK/feed/environment context. Isolating a
  generated test fixture and evaluating an existing project are different operations.
* Keep pre-publish MSBuild evaluation distinct from properties after target execution.
  Use a fresh output/log directory per audit. Never reuse a single mutable binlog as
  evidence for several runs, and do not infer final properties from pre-evaluation values.

These boundaries reduce the maintenance surface. SDKs, artifact formats and dependencies
still evolve; pinned versions and behavioral tests are part of the design, not a promise
that future maintenance is unnecessary.
