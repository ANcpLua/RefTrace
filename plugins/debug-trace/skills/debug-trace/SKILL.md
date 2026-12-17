---
name: debug-trace
description: Debug wrong results, crashes, hangs, failing tests, and misleading or missing diagnostics. Trace execution, requests, unexpected loads, or dependencies in any language, including problems found mid-task. Use RefTrace for NuGet, managed assemblies, and CLR loader events. Also use when a question about a .NET solution concerns its warnings, suppressions, code style, pinned versions, or dependency hygiene - which engine reports a warning (the build or Rider, jb inspectcode), why Rider shows something the build does not, dead or unjustified suppressions, Rider's cleanup of changed files (jb cleanupcode, reformat), outdated packages/tools/SDKs, or dead PackageReference, unused CPM PackageVersion, over-scoped Directory.Build.props, helper-library fan-out, and SDK or transitive NuGet bloat (ref unused).
---

# Debug and trace

In a mixed repository, follow the failing test, frame, request, or dependency to its owning project or process.

- **Code paths and failures.** For a source walkthrough, follow calls from the specified entry point. For an observed failure, inspect the reproducer and stack with the runtime's debugger, such as Python's `pdb`, the Node inspector, LLDB for native code, or the managed debugger for .NET.
- **Misleading or missing diagnostics.** Run the affected checker on a valid input that should report and a neighboring input that should stay silent. Compare the diagnostic ID, count, and location before and after the fix. When equivalent source spellings give different results, compile them with the same settings and inspect the bound symbol, operation, and source span. Check a claim about runtime behavior by varying the input or setting it depends on.
- **Requests crossing services.** Follow the request's trace ID through existing spans and logs. Compare parent and child spans to locate the failing or slow operation.
- **Dependency origin.** Use the package manager that resolved the component, such as `npm explain <package>` for an installed npm dependency. Use RefTrace for a NuGet restore graph.

## RefTrace

The NuGet tool `RefTrace` runs on .NET 11. Invoke it as `ref`, or use `dotnet tool run ref -- …` when the repository pins it in a tool manifest. Check `version` through that same installation when diagnosing version-dependent behavior. If RefTrace is unavailable, continue with the project's existing diagnostics.

When asked to upgrade RefTrace 0.12.0 or later, use `update` through the same command prefix. An older copy needs `dotnet tool update` with its original installation scope. For a Windows shim reporting `scheduled`, read the reported completion file for the SDK outcome before confirming the new version.

| Question | Command | Evidence |
| --- | --- | --- |
| Why is this NuGet package here? | `ref why <package> <project> --json` | One shortest path in the last restore. Use `ref packages <project> --json` for the resolved inventory. |
| Which dependencies violate a project boundary? | `ref check <project> --forbid-package 'Legacy.*' --forbid-project '*.Tests.csproj' --json` | Repeat either option to check all patterns against the same restore. Each violation records the matching pattern and the shortest path when reachable. |
| Which API or reflection call is in this DLL? | `ref assembly <dll> --type 'Namespace.Type' --json` or `ref reflection <dll> --json` | Declared signatures or static IL call sites in a managed assembly. |
| Do namespaces or types violate layer boundaries or form cycles? | `ref layers <dll>... --forbid 'From=>To' --cycles --json` | Metadata signatures, attributes, fields and IL references; Tarjan SCC cycles. |
| What side effects does a method or type reach directly or transitively? | `ref effects <dll>... --type 'Namespace.*' --forbid filesystem --json` | Static IL call graph and effect catalog with shortest witness call paths. |
| Which dead methods, DI lifetime traps, decorators or feature-flag gate keys are in these DLLs? | `ref shapes <dll>... --fail-on captive-dependency --fail-on ctor-cycle --json` | Static reachability, DI registrations + constructor graph, decorator delegation and `ldstr` gate calls. |
| Which assembly did this process load? | `ref processes --json`, then `ref runtime --pid <pid> --seconds 1 --json` | CLR loader events and rundown for the selected PID. This also works for a foreign host that exposes compatible .NET diagnostics. |
| Which SDK was selected? | `ref sdk <directory> --json` | The .NET SDK selected in that directory. This can succeed in a pure Node or Python project. |
| Will Native AOT publish succeed? | `ref aot inspect <dll> --json` for static findings. | Static inspection reports `not-established`. To test the requested configuration, `ref aot publish <app.csproj> --rid <rid> --output <dir> --json` runs a real publish. |

For a missing .NET analyzer diagnostic, run `ref packages <project> --package '<package>' --assets --json`. If `data.analyzerAssetsRecorded` is false, refresh the evidence with `dotnet restore <project> --force -p:RestoreEnableAnalyzerAssets=true` and repeat the query. When it is true, `analyzerAssets` lists the paths NuGet recorded for that package and target. Check the `Csc` task's `Analyzers` in the failing build's MSBuild binary log to see which DLLs reached the compiler.

For graph queries, pass the relevant `.csproj`, `.fsproj`, `.vbproj`, or restored `project.assets.json`. On `ambiguous-target`, select the intended target from `data.candidates` with `--framework`. On `restore-required`, restore the selected project if current dependency evidence is needed, then retry.

Read the exit status alongside `schemaVersion`, `kind`, and `data`. In schema 2, exit 1 has a command-specific meaning, such as an absent path for `why`. Exit 2 is inconclusive, even when a partial runtime report contains assemblies. `diagnostics-unavailable` means the endpoint could not be used. Report the artifact, target, or observation window that supports the finding.

## Warnings, suppressions, code style, versions and unused dependencies of a .NET solution

Five RefTrace commands answer solution-wide questions for a `.slnx` or `.sln` solution; `warnings`, `outdated`, `suppressions` and `unused` also take a project. Run them in the solution's folder or name the solution. Check `ref version`: `warnings`, `outdated` and `cleanup` shipped in 0.19.0, `suppressions` in 0.20.0 (`fixture:` in 0.23.2), `warnings --rider-only` in 0.24.0, and `unused` on `main` (next release after 0.24.0).

| Question | Command | Evidence |
| --- | --- | --- |
| Which warnings and errors does this solution have, and which engine reports each: the build or Rider? Why does Rider show something the build does not? | `ref warnings`, or `ref warnings --files <file>...` for the files you changed. `--all` adds Rider's suggestions. | A full rebuild into a folder of its own, and `jb inspectcode`, Rider's inspections without Rider and without its solution-wide analysis. Each finding is marked `build only`, `Rider only` or `build + Rider`, with the source of its ID. |
| Does this commit pass a gate on warnings? | `ref warnings --gate`, with `-c Release` when the gate builds Release (add `--rider-only` after a passing warnings-as-errors build) | One line per failing finding in a fixed order, the same on every machine. It needs jb pinned in the repository's tool manifest. |
| What does each `#pragma`, `[SuppressMessage]`, `NoWarn`, ReSharper comment or lowered `.editorconfig` rule silence, and which can go? | `ref suppressions`, or `ref suppressions --gate -c Release` (`--measure` also checks ReSharper comments and lowered rule keys; `--online` checks issue URLs) | Compiler SARIF suppression logs from a measuring build with `NoWarn` emptied; fails closed on `dead`, `fixable`, `unannotated`, `ready` and `unmatched` rows. |
| How do I apply the repository's code style to the files I changed? | `ref cleanup <file>...` | `jb cleanupcode` on those files and no others. |
| Are packages, local tools (`dotnet-tools.json`), MSBuild SDKs or the .NET SDK (`global.json`) outdated? Is a tool manifest never read? Is jb behind Rider? | `ref outdated` | `dotnet list package --outdated`, the package sources and Microsoft's release index. It needs the network. |
| Which NuGet dependencies are dead, dead CPM `PackageVersion` pins, over-scoped in `Directory.Build.props`, leaking via helper-library fan-out, or SDK/transitive bloat? | `ref unused`, or `ref unused --gate -c Release` (`--build` builds first; `-f` filters one TFM) | Read-only MSBuild evaluation, `project.assets.json`, PE/IL reachability (`layers`), and C# source scanning for `[Conditional]` attributes; classifies analyzers, build targets, native/runtime-only, packable and non-CPM pins separately so they are not flagged as unused, and attaches `ref why` chains. |

Exit status 0 means nothing failing to report, 1 that something failing is listed, 2 that a check could not run (including missing restore/build outputs for `unused`); treat 2 as no answer. Add `--json` for a report to parse.

- **Read the header of `ref warnings`.** It names the SDK and jb it ran and what explains a surprising result: a `Rider only` finding that older jb versions report falsely, with its YouTrack ID; a jb that differs from the installed Rider; compiler errors only Rider reports after a clean build, most likely a jb defect, which still fail; a project only the build judged (built but not listed in the solution) or neither engine did (listed but not built). Its `NoWarn` lines name the IDs a project's `NoWarn` hides from both engines; they never fail, and removing an entry shows what it hides.
- **Name your files for a cleanup.** Several agents can edit one checkout. `jb cleanupcode App.slnx` rewrites every file of the solution, so another agent's half-finished edits land in your diff. `ref cleanup` hands jb the named files only and names any other file that changed while jb ran, with exit status 1. Review `git diff`, then build and run the tests. The default profile keeps member order and usings; `--profile "Built-in: Full Cleanup"` also removes unused usings, adds `readonly` and reorders members.
- **The repository's rules decide.** `ref warnings` and `ref cleanup` run the jb that the repository's tool manifest pins, with its `.editorconfig` and team-shared `.DotSettings` files and none of the machine's settings. `ref warnings` and `ref outdated` change no source file. `ref warnings` first restores the solution and builds it in place, as `dotnet build` does, because Rider reads generated code from the solution's own `bin` and `obj`; its findings come from a second, full rebuild in a folder of its own.
- **`ref outdated` lists, it does not raise.** Raise a version where its row says it is pinned, then run the repository's gate. The packages that MSTest.Sdk adds are one line that says to raise MSTest.Sdk. For a jb older than Rider it prints the exact `dotnet tool update`.

`ref why` is a different question: why a package is in the dependency graph.

## Finish an investigation

Keep disposable reproducers and captures in a task-owned directory. Once the results have been read, remove those probes and this run's temporary logs, dumps, reports, and build outputs before committing or pushing. Preserve requested deliverables, regression tests, and pre-existing files in shared checkouts.
