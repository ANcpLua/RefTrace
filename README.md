# RefTrace

`ref` answers questions about .NET code from evidence: the packages a project restored, the metadata and IL of a
DLL, what a running process loaded, and whether a real Native AOT publish succeeds. It reads existing artifacts and
runs nothing from the code it inspects. When the evidence does not support a conclusion, it says so.
`ref warnings` runs the two engines that judge a solution, the build and Rider's inspections, and lists every
warning and error with the engine that reports it. `ref outdated` lists newer versions of everything a
repository pins, and `ref cleanup` runs Rider's cleanup on the files you name and no others. `ref suppressions`
lists every suppression of a solution with what it silences, and says which can go and where each belongs.
`ref unused` finds dead `<PackageReference>` and CPM `<PackageVersion>` entries, over-scoped shared
`Directory.Build.props` references, helper-library fan-out bloat, and SDK-injected or transitive bloat across a solution.

It is made for coding agents and scripts first: every command has `--json` output with a versioned schema, typed
error codes and a meaningful exit code. In a terminal, people get tables and trees.

## Install

```sh
dotnet tool install --global RefTrace
ref help
```

The package is **RefTrace**; the command is **ref**. It needs the .NET 11 runtime.
`ref update` or `ref --update` asks the .NET SDK to update the running installation to the latest stable version.
Use `ref help update` for options and `ref version` to check the result. For a global version that predates
this command, use `dotnet tool update --global RefTrace`. To pin the version per repository, install it into
a tool manifest and call `dotnet tool run ref`:

```sh
dotnet new tool-manifest
dotnet tool install RefTrace
```

`ref help` gives the overview. `ref help assembly` or `ref assembly --help` shows one command's arguments and options.
`ref version` or `ref --version` prints the installed version and the commit it was built from, as one line of text.

## Which command answers which question

| Question | Command | The answer rests on |
| --- | --- | --- |
| Which packages does this project resolve, and which of them directly? | `ref packages [project] [--framework <tfm>] [--direct] [--package 'glob'] [--assets]` | the restored `project.assets.json` |
| Why is this package here, and in which projects? | `ref why <dependency> [project] [--framework <tfm>]` | for each project that has it one shortest path, and the other direct dependencies that lead to it |
| What does the whole graph look like, project references included? | `ref assets [project] [--framework <tfm>]` | the same assets file |
| Does a project contain something it must not contain? | `ref check [project] [--framework <tfm>] --forbid-package 'glob' --forbid-project 'glob'` | the graph of every project; exit 1 when a forbidden dependency is found |
| Are newer package versions listed, and what changes with them? | `ref review [input] [--catalog-only] [--refresh] [--offline] [--package 'glob'] [--prerelease] [--output <dir>] [--probes <file>]` | NuGet release metadata, package bytes, declared API signatures |
| Which of a package's versions is the newest stable one, the newest prerelease, and the one to move to? | `ref versions <index.json> --current <version> [--prerelease]` | a saved NuGet flat-container index, in NuGet's version order; made for scripts, so `ref help` doesn't list it |
| What is a package version's public API, and what changed in it since an older version? | `ref api <package> [version] [--since <older>] [--framework <tfm>] [--type 'glob'] [--prerelease] [--source <url>]` | the package from nuget.org or a `.nupkg` file; the DLLs' metadata, not loaded |
| What changed between two DLL/EXE builds, `.nupkg` packages, files or directories, or what does an update of a package really change? | `ref diff [<old> [<new>]]` (alias `dif`) or `ref diff <package> <old version> [<new version>] [--source <url>]`, both with `[--framework <tfm>] [--type 'glob']` | identity, public API, what each method does, attributes, hidden base types and constants, embedded files, effects, shapes and layers; of a package also its files, dependencies and `.nuspec`; of two directories every managed DLL and EXE that both have, and `git diff --no-index` over both. Without paths it asks for them, and both fit into one paste |
| What does this DLL contain, and what is the exact signature of this type? | `ref assembly <file> [--type 'Namespace.Type']` | metadata; the DLL is not loaded |
| Does this DLL call reflection or dynamic code? | `ref reflection <file> [--fail-on-findings]` | method references in IL |
| Do namespaces or types cross layer boundaries or form cycles? | `ref layers <file>... [--forbid 'From=>To'] [--cycles] [--types] [--namespace 'glob'] [--namespaces-only]`, and as a Mermaid picture `ref layers <file>... --mermaid [--depth <n>]` | metadata signatures, attributes, fields and IL references; exit 1 on a violation or cycle |
| What does each method touch (clock, files, statics, memory it doesn't own), is this core pure, and which effects does a change add? | `ref effects <file>... [--type 'glob'] [--method 'glob'] [--pure] [--forbid <category>] [--since <old.dll>] [--direct-only]` | IL: every value followed back to its owner, calls followed to the scanned implementations, with the path to each effect; exit 1 on a forbidden one, printed as MSBuild errors |
| What mechanical shapes, dead methods, DI lifetime traps or gate keys are in these DLLs? | `ref shapes <file>... [--type 'glob'] [--entry 'glob'] [--gate-call 'glob'] [--fail-on <kind>]` | static reachability, constructor/registration graph, decorator delegation and `ldstr` gate calls; exit 1 on a `--fail-on` hazard |
| What points for or against Native AOT, and does a publish succeed? | `ref aot inspect <file>` and `ref aot publish <project> --output <dir> [--rid <rid>] [--framework <tfm>] [--timeout <sec>] [--dotnet <path>]` | declarations and annotations; a real publish |
| Which assemblies did this process load, and from which directory? | `ref processes`, then `ref runtime --pid <pid> [--seconds <n>] [--timeout <sec>]` | the process's diagnostics endpoint, for that time window |
| Which SDK and compiler does this project select, and why? | `ref sdk [input]` | the `global.json` context of the input directory |
| Which warnings and errors do the build and Rider report, and which engine reports each? | `ref warnings [solution] [--files <file>...] [--gate] [--all] [--rider-only] [-c <configuration>]` | a rebuild into a folder of its own (skipped with `--rider-only`), and `jb inspectcode`, Rider's inspections without Rider |
| Which packages, local tools, MSBuild SDKs and .NET SDK have a newer version, and is jb at Rider's version? | `ref outdated [solution] [--prerelease]` | `dotnet list package --outdated`, the package sources, Microsoft's .NET release index, the installed Rider |
| How do I apply Rider's code style to the files I changed, and only to them? | `ref cleanup <file>... [--solution <solution>] [--profile <name>] [-c <configuration>]` | `jb cleanupcode` on the named files; Git says whether another file changed meanwhile |
| What does each suppression silence, which can go, and where does each belong? | `ref suppressions [solution] [--gate] [--measure] [--online] [-c <configuration>]` | one build that writes the compiler's SARIF log; with `--measure` the build and `jb inspectcode` in a copy without the ReSharper comments and lowered rule keys |
| Which NuGet packages are dead, over-scoped, leaking through helper libraries, or bloated? | `ref unused [solution] [--gate] [-c <configuration>] [-f <framework>] [--build]` | MSBuild evaluation, `project.assets.json`, PE/IL metadata (`layers`), and C# source scanning for `[Conditional]` attributes; exit 1 on actionable findings |

`[project]` is a project, a `.slnx` or `.sln` solution, a directory, or a restored assets file; leave it out for the
current directory. A directory with one solution means that solution. `why` and `check` read every project of a
solution or directory, and every framework and runtime identifier of a project.
`packages` and `assets` show one of each: name the project, and add `--framework net11.0` when it has several.
RefTrace asks MSBuild where a project keeps its assets. It does not restore or build; when the restore is missing or
belongs to another project, it returns `restore-required` or `mismatched-assets` and you run `dotnet restore`. Quote
glob patterns so the shell passes them through.

## Read the result

Add `--json` for one line of JSON, or `--plain` for unstyled text. Every JSON report has the same envelope:

```json
{"schemaVersion": 2, "kind": "packages", "data": {}}
```

Check `schemaVersion` and tolerate additional fields. A failure has `kind` `error`; its `data` carries a stable `code`
such as `restore-required`, `ambiguous-project`, `ambiguous-target` or `file-not-found`, a message, and where they
apply the failing `input` and the valid `candidates` to choose from. The
[technical reference](https://github.com/ANcpLua/RefTrace/blob/main/docs/REFERENCE.md) lists every kind and code.

| Exit code | Meaning |
| --- | --- |
| `0` | The inspection completed, the dependency path exists, or the policy passed |
| `1` | A forbidden dependency was found, no path leads to the requested dependency, `reflection --fail-on-findings` found a call, `layers` found a boundary violation or cycle under `--cycles`, `effects` found a forbidden effect, `shapes` matched a `--fail-on` hazard, a publish failed, a package review has incomplete evidence, `warnings` lists a warning or an error, `outdated` lists something to raise, another file changed while `cleanup` ran, `suppressions` lists one that fails, or `unused` lists a failing dependency finding |
| `2` | RefTrace could not complete the request or reach a reliable conclusion; for `check` also when it could not read one of the projects, for `why` when it could not and no other project has the dependency; for `outdated` also when one of its checks could not run, for `suppressions --online` when an issue could not be checked (with what the others found in the report), and for `unused` when required restore/build artifacts are missing or a `[Conditional]`-attribute package's source file cannot be read (`unreadable-source`) |

Treat exit code 2 as "no answer", never as a pass. For `runtime`, exit code 0 also requires a complete observation;
a partial one is returned with exit code 2.

An argument that starts with `-` and is no option of the command is refused before anything runs, with
`invalid-argument` and exit code 2. A path or name that starts with `-` goes after `--`: `ref packages -- -odd.csproj`.

What a result establishes:

- `packages`, `why`, `assets` and `check` describe the last restore of a project. A passed `check` is a statement
  about the graph and says how many packages and projects it read. RefTrace is no vulnerability scanner.
- `assembly` and `reflection` read the file. A call that is present in a DLL may never run.
- `aot inspect` gives you things to review; its assessment stays `not-established`. `aot publish` runs the project's
  build with Native AOT enabled and warnings as errors, and its success holds for that configuration.
- `runtime` reports what the process loaded inside the observation window.
- `warnings` reports what both engines say about the files as they are on disk: the build with the SDK that
  `global.json` pins, Rider's inspections with the jb that the repository's tool manifest pins. Exit code 0 means
  neither reported a warning or an error; suggestions never fail.
- `outdated` reports what the package sources and Microsoft's release index list at that moment, so its answer
  changes with the day, and it needs the network. Exit code 0 means every check ran and found nothing newer.
- `cleanup` changes the named files in place. Exit code 0 means jb ran and, inside a Git working tree, no other
  file changed while it ran; whether the result compiles is for the build to say.

## Use it from a coding agent

Put the cases your repository cares about into its `CLAUDE.md`, which Claude Code reads (`AGENTS.md` for
agents that read that file), for example:

```markdown
## Dependencies and binaries: ask `ref`

- Read the real signature of an API before you rely on it:
  `ref assembly <path to the DLL> --type '<metadata name of the type>' --json`
- Before you write against a package, read the API of the version you will use, not the documentation of
  another one: `ref api <PackageId> <version>`. After raising a version:
  `ref api <PackageId> <new version> --since <old version>`.
- Before you add or raise a package: `ref review . --catalog-only --json`, then `ref why <package> --json`.
- After `dotnet restore`, prove a boundary for every project: `ref check --forbid-package 'Unwanted.*' --json` exits
  with 0.
- A DLL that must stay free of reflection: `ref reflection <file> --fail-on-findings --json` exits with 0.
- Before you push, see what the build and Rider say about the files you changed:
  `ref warnings --files <file> <file>` exits with 0. In a gate: `ref warnings --gate`.
- Apply the repository's code style to the files you changed, and to no other agent's files:
  `ref cleanup <file> <file>`, then `git diff` and the tests.
- Keep "no warnings" honest: `ref suppressions --gate` exits with 0 only when every suppression silences
  something and says why it stays and when it can go.
- Before you raise a version by hand, see everything that is behind: `ref outdated` lists packages, local
  tools, MSBuild SDKs and the .NET SDK, and exits with 0 when nothing is.
- Catch dead, over-scoped, fan-out, and bloated NuGet dependencies across a solution:
  `ref unused --gate -c Release` exits with 0 when none are found.
- Exit code 2 means RefTrace reached no conclusion. Report that and fix the input it names.
```

Type names are metadata names: `+` joins nested types, and a backtick with the number of type parameters marks a
generic type, as in ``System.Collections.Generic.List`1``.

Agents have the [`ref` skill](plugins/debug-trace/skills/ref/SKILL.md): it says which command answers which .NET
question (a wrong result, a package's API, what a method touches, warnings, dependencies) and how to read the answer.
A test keeps its commands and options in step with the tool. This repository is also its plugin marketplace.

- In Claude Code, run `claude plugin marketplace add ANcpLua/RefTrace` and
  `claude plugin install debug-trace@reftrace --scope user`. In `/plugin` → **Marketplaces**,
  turn on auto-update for `reftrace`. Updated skills load at the next launch or with `/reload-plugins`.
- In Claude on the web or in the Claude app, open **Customize → Plugins**, add the marketplace from
  the GitHub repository `ANcpLua/RefTrace`, and choose **Add** on **Debug trace**. In **Manage
  marketplaces → RefTrace**, turn on **Sync automatically**. The synced commit identifies the copy
  Claude is serving.

The plugin and the RefTrace NuGet tool have independent version numbers.

## Examples

Find a dependency:

```sh
ref packages MyApp.csproj --direct
ref packages MyApp.csproj --package 'NuGet.*' --assets
ref why Some.Package
ref why Some.Package MyApp.csproj
ref check --forbid-package 'Unwanted.*' --forbid-package 'Other.Unwanted'
ref check MyApp.csproj --forbid-package 'Unwanted.*' --forbid-project '*Other.Tests.csproj'
```

`--assets` adds compile, analyzer and runtime paths. Analyzer paths appear when the project sets
`RestoreEnableAnalyzerAssets` (NuGet 8.0, SDK 11.0.100).

Review package updates:

```sh
ref review . --catalog-only
ref review MyApp.slnx --catalog-only --refresh
ref review MyApp.csproj --package 'NuGet.*' --refresh
ref review MyApp.csproj --offline --json
```

`review` accepts one project, a `.slnx` or `.sln` solution or a repository with several projects. `--catalog-only` compares
the resolved versions with the listed NuGet releases. Without it, the review also collects package bytes, declared
API signatures and configured source probes. Every review saves its report in a new folder under
`artifacts/.package-audit/` next to the input and prints the path. It reports candidates and leaves your version
pins as they are. Like `versions` and `outdated`, it compares a stable version with stable releases and a
prerelease with prereleases too (reason `newer-prerelease`), as `dotnet list package --outdated` does; `--prerelease`
compares every version with prereleases. `--offline` uses only what an earlier online review cached in
`artifacts/package-audit-cache/` next to the input and fails for anything missing there. `review` needs uv and
Python 3.14 on the machine, plus
`ilspycmd` for configured decompilation probes; see
[package reviews](https://github.com/ANcpLua/RefTrace/blob/main/docs/PACKAGE-AUDIT.md).

Read a package's API:

```sh
ref api System.CommandLine
ref api System.CommandLine 3.0.0 --since 2.0.15
ref api System.CommandLine 3.0.0 --type 'System.CommandLine.Option*' --framework netstandard2.0
ref api artifacts/packages/MyLibrary.1.2.0.nupkg --since artifacts/packages/MyLibrary.1.1.0.nupkg --json
```

`api` downloads the package from nuget.org, or from the NuGet V3 source given with `--source`. A `.nupkg` path,
also after `--since`, is relative to the current directory. Without a
version it takes the newest listed stable release; `--prerelease` takes the newest listed release of any kind.
It reads the newest .NET framework folder of the package unless `--framework` names another, and prefers a
reference assembly under `ref/` to the implementation under `lib/`. The output is a Markdown document with one
declaration per line in a fixed order, so saving it per version and diffing two files shows what changed.
`--since` computes that difference by type. An experimental or obsolete type or member has
`[experimental <diagnostic ID>]` or `[obsolete: <message>]` in front of its declaration.

Look inside a DLL:

```sh
ref assembly MyLibrary.dll
ref assembly MyLibrary.dll --type 'MyNamespace.MyType'
ref reflection MyLibrary.dll
```

`assembly` shows versions, references and other recorded details. With `--type` it adds the declared public and
protected signatures: overloads, return types, generics, constructors, fields, events and property accessors.

Watch a running app:

```sh
ref processes
ref runtime --pid 12345
```

`runtime` lists each loaded assembly under the directory it came from, so two copies of one DLL are told apart. The
app's directories come first, those of the shared frameworks last.

See every warning, of the build and of Rider:

```sh
ref warnings
ref warnings MyApp.slnx --files src/App/Program.cs src/App/Worker.cs
ref warnings --gate -c Release
ref warnings --gate -c Release --rider-only
ref warnings --all --json
```

`warnings` takes a `.slnx` or `.sln` solution, a project file, or a folder with one. It rebuilds it with
`dotnet build` into a folder of its own, which it deletes afterwards, and runs `jb inspectcode`, the engine
inside Rider, on the solution as it is on disk. Each finding is marked `build only`, `Rider only` or `build + Rider` (the
same rule at the same file and line) and carries its source: the compiler, an analyzer of the SDK, an analyzer
package, or a Rider inspection. Exit code 1 means a warning or an error was listed, 2 that an engine could not
run. A pass has no findings left out; with `--rider-only` it says that the build was not run.

The header names what ran and how long it took: the SDK, the jb version, the wall time of the build, of
Rider and of the whole run, and the IDs that the projects' `NoWarn` hides. On a library with two broken
references in XML comments and `IsTrimmable` set for `netstandard2.0`:

```text
ref warnings  shapes/Shapes.slnx
  dotnet build       0 errors, 3 warnings  (SDK 11.0.101, pinned by global.json, build succeeded, 0.3 s)
  Rider inspections  0 errors, 2 warnings  (JetBrains Inspect Code 2026.3.1, jb 2026.3.1 pinned in dotnet-tools.json, 5.1 s)
  settings           Rider: .editorconfig and the team-shared .DotSettings layers, solution-wide analysis off; off: GlobalAll, GlobalPerProduct, SolutionPersonal, ProjectPersonal
  time               5.7 s in all: restore 0.1 s, build in place 0.4 s, then the build and Rider side by side

warning  CS1574 (2)  ·  C# compiler
  Lib/Worker.cs:3  build + Rider  Cannot resolve symbol 'Missing'
  Lib/Worker.cs:6  build + Rider  Cannot resolve symbol 'Gone'
  docs: https://www.jetbrains.com/help/resharper/CSharpWarnings_CS1574_CS1584_CS1581_CS1580.html
  Rider category: CompilerWarnings

warning  NETSDK1212 (1)  ·  .NET SDK
  Lib/Lib.csproj  build only     IsTrimmable and EnableTrimAnalyzer are not supported for the target framework. Consider multi-targeting to a supported framework to enable trimming, and set IsTrimmable only for the supported frameworks. For example: …
  MSBuild raised it in Microsoft.NET.Sdk.FrameworkReferenceResolution.targets:121, a file outside the solution's folder such as an SDK's or a package's, for the project it is listed at

FAIL  0 errors, 3 warnings
```

- `--files` limits both engines and the report to the files you name, relative to the current folder, the solution's folder, or absolute.
  On a solution of twelve projects one file took about 20 s (the technical reference has the measurements).
- Rider's solution-wide analysis is off, so a file gets the same findings alone and with the whole solution.
  The inspections that need it, the ones whose name ends in `.Global`, are not in the report.
- `--gate` prints one line per failing finding, sorted by file, line and rule, so two machines print the same
  lines for one commit; the header's times are the run's own. It prints no suggestions. It needs jb pinned
  in the repository: `dotnet new tool-manifest`, then `dotnet tool install JetBrains.ReSharper.GlobalTools`.
  Without `--gate` and without that pin the global `jb` runs, and the report says so.
- `--all` also lists Rider's suggestions, which never fail. Without it none is listed, and `--gate` does not
  take it. `-c Release` selects the configuration for both engines.
- `--rider-only` runs Rider's inspections without the rebuild. It is for a gate whose own build treats
  warnings as errors and has just succeeded on the same files: after such a build the rebuild can only report
  `0 errors, 0 warnings` again. On nami, whose gate builds Release that way before it runs
  `ref warnings --gate -c Release`, that run took 148.9 s with the rebuild at 57.8 s and Rider at 105.5 s
  beside it, and `jb inspectcode` alone with the same arguments took 79 s directly after (measured on
  2026-12-15; the technical reference has the other runs). The solution is still restored and built in place,
  which finds nothing to do after the caller's build, and jb reads those outputs. The report does not stand
  for the build; in a worktree of RefTrace itself, directly after its Release build (2026-12-15):

  ```text
  ref warnings --gate --rider-only  RefTrace-wt-rider-only/RefTrace.slnx
    dotnet build       not run (--rider-only): this report has none of the build's warnings and errors  (SDK 11.0.101, pinned by global.json, Release, build in place succeeded)
    Rider inspections  0 errors, 0 warnings  (JetBrains Inspect Code 2026.3.1, jb 2026.3.1 pinned in dotnet-tools.json, 42.0 s)
    settings           Rider: .editorconfig and the team-shared .DotSettings layers, solution-wide analysis off; off: GlobalAll, GlobalPerProduct, SolutionPersonal, ProjectPersonal
    time               43.2 s in all: restore 0.3 s, build in place 0.8 s, then Rider

  PASS  no warnings or errors from Rider; the build was not run (--rider-only)
  ```

  Every finding is `Rider only`. In JSON, `build` has `notRun` in place of `succeeded`, `errors` and
  `warnings`, and `seconds` has no `build`. A restore or a build in place that fails is exit code 2 and is not
  tried again with warnings left as warnings: the build the option relies on has not succeeded, and the
  message says to run without the option, which lists the build's findings. The command does not read
  whether the solution treats warnings as errors; that is the caller's to know. `--rider-only` combines with
  `--gate`, `--all`, `--files` and `-c` as they combine without it.
- One finding is one row. A message of several lines, such as NETSDK1212's or NuGet's for a package downgrade
  (NU1605), is one finding: the build's findings come from a logger that `warnings` hands to MSBuild, which
  gets each message in one piece, where the console text prints every line as a diagnostic of its own. A
  Rider finding whose ID lists several compiler codes, such as `CS1574,CS1584,CS1581,CS1580`, shares its row
  with the build's finding of one of them at that place. What MSBuild raises for a project from a `.targets`
  or `.props` file of an SDK or a package is listed at the project, and a note names that file; a
  `Directory.Build.targets` above the solution's folder is named from that folder, as `../Directory.Build.targets`.
- `NoWarn` hides a finding from the build and from Rider alike, so no run can list it. The header therefore
  names the IDs that each project's `NoWarn` holds beyond the .NET SDK's own (CS1701, CS1702, and IL2121 in a
  project that is published trimmed), with the projects and the files of the solution's folder that name them:

  ```text
    NoWarn             hides findings with these IDs from the build and from Rider, so this report cannot list them:
                       CS1574, NETSDK1212 in Lib/Lib.csproj; named in Lib/Lib.csproj
                       CA1014, CS1591 in every project; no NoWarn in a project, .props or .targets file here names them: an SDK, a package or another property does
  ```

  These lines are no findings: nothing is counted, and the exit code stays 0 when nothing else is listed.
  Remove an entry and run again to see what it hides. A project that hides an ID only for some of its target
  frameworks is named with them, as in `Lib/Lib.csproj (net11.0 only)`. In JSON the lines are `noWarn`.
- Both engines judge the same projects where they can, and the header names the ones they cannot. A project
  that the solution lists but its configuration does not build (`<Build Project="false" />` in a `.slnx`), such
  as a sample that fails on purpose, is skipped by jb as well: neither engine judged it. A project that the
  build compiles but the solution does not list, such as a tool that a test project references, is read by jb
  only as an assembly, so its findings come from the build alone. Run `ref warnings` on such a project for
  the rest. A project file run alone has the same note for the projects it references.
- A compiler error that only Rider reports after a build without an error is most likely jb misreading code
  the compiler accepts: jb 2026.3.1 read `condition ? dictionary : [with(comparer)]` as an error (fixed in
  2026.3.2, `RSRP-505490`). The header says so, and the finding still fails the run, because Rider shows it as
  an error; write that code another way until a jb release reads it.
- A warning stays a warning where the solution treats warnings as errors. Such a build stops at the first
  project with a warning and never compiles the projects that reference it, so their findings would be
  missing. Both engines run with `TreatWarningsAsErrors=false`, `CodeAnalysisTreatWarningsAsErrors=false`,
  `MSBuildTreatWarningsAsErrors=false` and an empty `WarningsAsErrors` and `MSBuildWarningsAsErrors`, so the
  first run lists every finding, by its code and as a warning, and a warning fails the run. A rule that
  `.editorconfig` or another rule file sets to `error` stays an error: the projects that reference the
  failing project are not compiled then, a note says so, and the list is complete after the fix.
- Rider reads packages, source generators and generated code from the solution's own `bin` and `obj`. So
  `warnings` first restores the solution and builds it in place, as `dotnet build` does; with `--files` it
  builds the projects of the named files. A fresh clone's first run gives the result of every later one.
  When that restore or build fails, it runs once more with warnings left as warnings, except with
  `--rider-only`. A project that
  compiles only that way would be up to date for the repository's next build, which would skip it and pass.
  So `warnings` then removes those outputs with `dotnet clean` when it ends and says so. A restore that
  fails both times is exit code 2, and so is a build in place that fails both times while the rebuild
  compiles.
- Rider's settings come from the repository: `.editorconfig` and the team-shared `.DotSettings` files. Settings
  saved on one machine are off, and the run asks no network once the solution's packages are on the machine.
- jb's cache for a solution is the folder `<cache>/inspectcode/<jb version>/<solution name>-<hash>`, with
  `.rules` and `.lock` files of that name beside it. The `.lock` file serializes concurrent `ref warnings` runs
  on the same solution (default wait: 1 hour, else `cache-lock-timeout` and exit 2). `<cache>` is the folder that the environment variable
  `REFTRACE_CACHE` names, else `~/Library/Caches/RefTrace` on macOS, `$XDG_CACHE_HOME/RefTrace` or
  `~/.cache/RefTrace` on Linux and `%LOCALAPPDATA%\RefTrace\Cache` on Windows. `<hash>` is the first 16 hex
  digits of the SHA-256 of the solution file's full path, so each checkout has its own folder:
  `printf %s "$(pwd -P)/MyApp.slnx" | shasum -a 256 | cut -c1-16` prints it. Deleting the folder costs one slower
  run. jb does not notice a changed rule there, so `warnings` empties the cache when a rule file, a project
  file, the restore or a project's `NoWarn` changed; the run after such a change takes as long as the first one.

See what is behind, and what follows Rider:

```sh
ref outdated
ref outdated MyApp.slnx --json
ref outdated --prerelease
```

`outdated` takes the same input as `warnings`. It lists the packages that `dotnet list package --outdated`
reports and what that command leaves out: the local tools of the tool manifest, the `msbuild-sdks` and the .NET
SDK of `global.json`, and a tool manifest with tools that dotnet never reads because the manifest before it
sets `isRoot`. A version that several projects resolve, or several files pin, is one row. The versions that
are pinned come first.

- A stable version is compared with stable releases, a prerelease with prereleases too; `--prerelease` compares
  every version with prereleases.
- The packages that MSTest.Sdk adds and versions itself (`MSTest.*`, `Microsoft.Testing.*`) are one line that
  says to raise MSTest.Sdk.
- On a Mac with Rider installed it names Rider's version next to the jb that the repository pins and the jb
  installed globally. For a jb that is older than Rider it prints the exact `dotnet tool update`; in JSON the
  same command is a list of arguments under `rider.jb[].update`, to run in `root`. Without Rider it says so.
- Exit code 1 means something is listed; 2 that a check could not run, with what the other checks found and a
  line per check that did not run. Without the network it says that it needs it.

Clean up the files you changed:

```sh
ref cleanup src/App/Program.cs src/App/Worker.cs
ref cleanup src/App/Program.cs --profile "Built-in: Full Cleanup"
ref cleanup src/App/Program.cs --solution MyApp.slnx -c Release
```

`cleanup` runs `jb cleanupcode` on the files you name. `jb cleanupcode MyApp.slnx` on its own rewrites every
file of the solution, and with it the half-finished edits of another agent in the same checkout. The solution
is the `.slnx` or `.sln` in the current folder unless `--solution` names it; a file outside the solution's
folder is refused.

- The default profile, `Built-in: Reformat & Apply Syntax Style`, formats and applies syntax style, and keeps
  member order and usings, so the diff stays about your change. `Built-in: Full Cleanup` also removes unused
  usings, adds `readonly` and reorders members.
- It runs the jb that the repository's tool manifest pins, with the repository's settings and none of the
  machine's, as `warnings` does. jb builds the solution first, in the configuration `-c` names.
- Each named file is reported as `changed` or `unchanged`. Inside a Git working tree, any other file that
  changed while jb ran is named and the exit code is 1; build output in `bin` and `obj` does not count.

See what each suppression silences, and which can go:

```sh
ref suppressions
ref suppressions MyApp.slnx --gate -c Release
ref suppressions --measure --json
ref suppressions --online
```

`suppressions` takes the same input as `warnings` and reads every suppression the repository writes:
`#pragma warning disable`, `[SuppressMessage]` and `[UnconditionalSuppressMessage]` (also as assembly attributes,
as in `GlobalSuppressions.cs`, and under a `using` alias), `// ReSharper disable` comments, IDs in a `NoWarn` or
`MSBuildWarningsAsMessages` property and in the `NoWarn` of an item such as a `PackageReference`, keys of the
repository's own rule files that set a rule lower than the shared rule set does (the global rule files that reach the
build from outside the solution's folder, such as ANcpLua.NET.Sdk's) or, where the set does not decide, lower than a
warning's default level or off, keys for many rules at once (`dotnet_analyzer_diagnostic`), code-style
severities and `generated_code = true`, and the entries of a file named `accepted-warnings.json`. Text in strings and comments is no suppression. For each one it names what it
silences, by ID and place, for example `silences 2: CA2000 at tests/SearchTests.cs:35, CA2000 at
tests/SearchTests.cs:41`, and gives it a class. The output explains each class it prints in one line, with what to
do next; `ref help suppressions` has the rest.

| Class | Means, and what to do | Fails |
| --- | --- | --- |
| `dead` | It silences no warning or error: remove it. | yes |
| `fixable` | It silences warnings or errors and gives no reason to stay: fix them and remove it, or annotate it where it belongs. | yes |
| `unannotated` | The run did not measure it, and it gives no reason to stay: annotate it, or remove it and run the gate. | yes |
| `ready` | A trigger of its annotation is met: remove it and run the gate. | yes |
| `refactor` | Its annotation names the change that removes it and the issue or pull request that tracks that change. | no |
| `unavoidable` | Its annotation names what it waits for, and nothing of that has happened. | no |
| `fixture` | Its annotation says that the construct it keeps is input the tests read on purpose, such as a fixture's message-less `[Obsolete]`. | no |

The gate fails closed: no suppression of these forms passes it unexamined.
- Every suppression counts, also in generated code (marked, because a regeneration can write it again) and in
  files that no build of the solution compiles.
- What the run did not execute is `not measured`, never `dead`, and fails unless annotated: a file no build
  compiles, a `NoWarn` whose `Condition` does not hold, an analyzer that did not run, a step after the build such
  as a publish, an `#if` branch.
- A warning that the compiler names as suppressed by a `#pragma` or an attribute that RefTrace did not read fails
  as an `unmatched` row at the warning's place.
- What an analyzer package's `DiagnosticSuppressor` silences no file of the repository writes; a note counts it,
  and it does not fail.

- **One build measures most of it.** `suppressions` builds the solution in place, as `dotnet build` does, then
  once more into a folder of its own with each compilation's ErrorLog pointed at a file of its own. In that
  log the C# compiler names every diagnostic that a `#pragma` or an attribute silenced, with a `suppressions`
  entry. The same build empties each project's `NoWarn` down to the SDK's own IDs, so what `NoWarn` silenced is
  reported, too. Only warnings and errors count; a suppression that silences a suggestion silences nothing a
  gate sees. IL suppressions count only where the build ran the trim, AOT or single-file analyzer.
- **`--measure`** also measures the ReSharper comments and the lowered rule keys, which leave no trace in a
  build: it copies the solution's folder, comments each of them out line for line, and runs the build and
  `jb inspectcode` in the copy. A finding there at a line that a comment covered, or in a file a key applies
  to, is what it silenced. It takes about as long as `ref warnings` and a second build.
- **Where it belongs** is the narrowest scope that holds what it silences, so nobody has to remember the rule:

  | What it silences | Where it belongs |
  | --- | --- |
  | one line | one place: `#pragma warning disable` and `restore`, or an attribute, with its annotation |
  | lines of one file | one file: a section `[path/File.cs]` of the `.editorconfig` |
  | findings no line of code carries (a package's, NuGet's, MSBuild's, the SDK's) | a project: `NoWarn` |
  | a rule every repository should have lower | the shared rule set |

  A kept or fixable suppression that reaches further than what it silences, such as a `NoWarn` that silences
  one line of one file, gets a line `narrower:` with the form to write instead. Findings in several files leave
  the choice between a section for each file and the shared rule set.
- **The annotation** sits next to the suppression: a trailing comment, the comment lines directly above it,
  its `Justification`, the XML comment directly above a `NoWarn` element, or the `reason` of an accepted line.
  It has one grammar for every form, and needs no `--`, which an XML comment cannot hold:

  ```text
  unavoidable until <trigger> [or <trigger>]...: <reason>
  refactor until <issue or pull request URL>: <the change that removes it>
  fixture: <what the tests read in the construct it keeps>
  ```

  A trigger is `<package, local tool or sdk> > <version>` (or `>=`), compared with the versions that the
  projects compiling the suppression restored, the tool manifest and the selected SDK; `no <target framework>`,
  met when no build of the file targets it any more; or the URL of a GitHub issue or pull request or of a
  YouTrack issue. A package that those projects do not resolve meets its trigger, which also catches a misspelt
  name. A `refactor` names the issue or pull request that tracks its change; without one it is no annotation,
  and the suppression is `fixable` or `unannotated`. A `fixture` waits for nothing: it marks test input that has to
  keep the construct the suppression silences, and takes a reason and no trigger. It says so to the reviewer, who reads a
  new or changed one first; it is no way to keep a warning in code that ships. `--online` asks GitHub and YouTrack about every issue and
  pull request an annotation names: a closed one meets its trigger, and one the tracker does not know makes the
  annotation none (GitHub tells a missing issue from a private one only with `GITHUB_TOKEN` or `GH_TOKEN`). Without `--online` the gate stays offline and a note counts what it did not ask. An entry of
  `accepted-warnings.json` with a `package` and a `version` and no annotation of its own waits for that package
  to change its version.

  ```csharp
  #pragma warning disable CS0618 // unavoidable until no net10.0: the net10.0 build calls the obsolete overload
  [SuppressMessage("Reliability", "CA2000", Justification = "refactor until https://github.com/example/lib/issues/31: the builder becomes IAsyncDisposable")]
  // ReSharper disable once UnusedMethodReturnValue.Local // unavoidable until https://github.com/example/lib/issues/12: P/Invoke result
  #pragma warning disable CA1041 // fixture: [Obsolete] without a message is the case the tests read
  ```

  ```xml
  <!-- unavoidable until Microsoft.CodeAnalysis.Analyzers > 5.3.0: RS1041 for the second target framework -->
  <NoWarn>$(NoWarn);RS1041</NoWarn>
  ```

- **New since the default branch.** In a Git repository, the suppressions that the working tree adds since its
  merge base with the default branch (the one `origin/HEAD` names, else `origin/main`, `origin/master`, `main` or
  `master`), and the ones whose annotation it adds or changes, are marked `new` and listed first, so that a
  reviewer reads them before the rest. A new one fails only by its class. Without a default branch to compare
  with, as in a shallow clone, the header says so.
- **`--gate`** prints one line per suppression that fails, `path:line: [new ]class ID: suppression  [why]`,
  sorted by path, line and ID, then the kept ones, new ones first, as `kept refactor`, `kept unavoidable` or `kept fixture`, one
  line for each class it named, and `PASS` or `FAIL`. Exit code 1 means one fails, 2 that the build failed or,
  with `--online`, an issue could not be checked.

Find dead, over-scoped, fan-out, and bloated NuGet dependencies:

```sh
ref unused
ref unused MyApp.slnx -c Release
ref unused MyApp.slnx --gate -c Release
ref unused MyApp.slnx --build --json
```

`unused` inspects existing restore (`project.assets.json`) and build outputs read-only across a `.slnx`, `.sln`,
project, or folder (pass `--build` to run `dotnet build` first; `-c` selects the configuration and `-f` restricts to
one target framework). It checks four classes of dependency waste without loading assemblies or depending on Roslyn:

- **`unused-package` and `unused-cpm-version`**: direct `<PackageReference>` items with zero IL/attribute/conditional-attribute
  usage and no active analyzer, functional MSBuild target, `contentFiles`, native/runtime-only, explicit packable, or
  non-CPM transitive-pin role; and `<PackageVersion>` entries in `Directory.Packages.props` referenced by zero projects
  (respecting active transitive pins when `CentralPackageTransitivePinningEnabled` is `true`).
- **`over-scoped-package`**: shared `Directory.Build.props` `<PackageReference>` items injected into N projects where
  fewer than N actually use them. Compile-time-stripped `[Conditional]` attribute packages (such as `JetBrains.Annotations`)
  are detected in package metadata and verified against each project's compiled C# source files so real consumers are counted
  accurately.
- **`fan-out-bloat`**: non-`PrivateAssets="all"` `<PackageReference>` items in a non-packable helper library whose
  referencing types and callers (via `layers` metadata/IL reachability) are only reached by 1 of K direct downstream
  projects, reporting the exact library types, leaked transitive packages, and `ref why` path.
- **`sdk-profile-bloat` and `transitive-bloat`**: separates SDK-injected packages (such as `MSTest.Sdk` and
  `ANcpLua.NET.Sdk`) from project declarations, fails on broad profiles (`<TestingExtensionsProfile>AllMicrosoft</TestingExtensionsProfile>`),
  and reports all four `transitive-bloat` kinds (`telemetry`, `fakes`, `os-specific`, and `older-tfm` — including
  `Microsoft.ApplicationInsights*`, `Microsoft.Testing.Extensions.Telemetry`, `Microsoft.QualityTools.Testing.Fakes`,
  `Microsoft.Testing.Extensions.Fakes`, OS-specific packages such as `System.Windows.*` or `System.Security.Permissions`
  in platform-neutral targets, and older-TFM transitive assets such as `net8.0` in `net11.0`) as advisory (`fails: false`)
  with their `ref why` chains (collapsed to one summary line in default text; `--json` keeps every finding; use
  `ref check --forbid-package` to fail on a specific package).

Non-IL packages (`analyzer`, `build-assets`, `content-files`, `runtime-only`, `transitive-pin`, `packable-dependency`,
`conditional-attribute`) are classified transparently with their asset evidence and never reported as false-positive
unused. Exit code 0 means no failing findings, 1 that failing findings exist, and 2 that required restore/build
artifacts are missing, a `[Conditional]`-attribute package's source file is unreadable (`unreadable-source`), or evaluation failed.

Check Native AOT, and see what an installed SDK contains:

```sh
ref aot inspect MyLibrary.dll
ref aot publish MyApp.csproj --rid osx-arm64 --output artifacts/aot-check
ref sdk MyApp.csproj
```

`aot publish` writes its result and logs into a new folder below `--output` on every run. For a multi-targeted
project, add `--framework net11.0`.

## More

- [Technical reference](https://github.com/ANcpLua/RefTrace/blob/main/docs/REFERENCE.md): report formats, limits,
  the JSON contract, building from source.
- [Package reviews](https://github.com/ANcpLua/RefTrace/blob/main/docs/PACKAGE-AUDIT.md): repeatable package,
  source and DLL comparisons.
- [Async and threading](https://github.com/ANcpLua/RefTrace/blob/main/docs/ASYNC-THREADING.md): verified API choices
  and a reusable modernization goal. Its latest application is the
  [RefTrace self-review](https://github.com/ANcpLua/RefTrace/blob/main/docs/SELF-REVIEW.md), followed by the
  [transitive compatibility review](https://github.com/ANcpLua/RefTrace/blob/main/docs/TRANSITIVE-REVIEW.md).
- [Architecture](https://github.com/ANcpLua/RefTrace/blob/main/ARCHITECTURE.md): code layout and design decisions.
- [Changelog](https://github.com/ANcpLua/RefTrace/blob/main/CHANGELOG.md) and
  [publishing](https://github.com/ANcpLua/RefTrace/blob/main/docs/PUBLISHING.md).

RefTrace is [MIT licensed](https://github.com/ANcpLua/RefTrace/blob/main/LICENSE). Dependencies keep their own
licenses; see [third-party notices](https://github.com/ANcpLua/RefTrace/blob/main/THIRD-PARTY-NOTICES.md).
