# Technical reference

This document covers report details, limitations, build setup, and packaging.
Start with the [README](../README.md) for everyday commands.

Run the development commands below from the RefTrace repository root.

Trace resolved .NET dependencies and inspect assembly metadata from the command line.
RefTrace reads existing artifacts and can explicitly observe a live .NET process.
Explicit artifact inspection does not restore projects, load target assemblies, or invoke their code.
Project inputs evaluate MSBuild properties without running build targets; imported project
configuration and property functions are evaluated in the project's existing environment.
Every `dotnet` command that RefTrace starts runs without the MSBuild server, which .NET 11 uses by
default: with `MSBUILDUSESERVER=0`, and for .NET 10 and older `DOTNET_CLI_USE_MSBUILD_SERVER=0`. With the
server, a command that can't reach it in time writes a notice to standard error before its answer, and what
runs on one that was already there is no child of RefTrace and goes on after a deadline or Ctrl+C.
Live observation is a separate command using the target's diagnostics endpoint.

Requires the .NET 11 runtime. Development uses the SDK pinned in `global.json`.

## Commands

```sh
ref assets path/to/project.assets.json --framework net10.0
ref packages path/to/project.assets.json --framework net10.0
ref why System.Security.Cryptography.Pkcs path/to/project.assets.json --framework net10.0
ref check path/to/project.assets.json --forbid-package 'Basic.Reference.Assemblies.*'
ref check path/to/project.assets.json --forbid-project '*Other.Tests.csproj'
ref assembly path/to/library.dll
ref assembly path/to/library.dll --type 'Some.Namespace.Outer+Nested'
ref api Some.Package
ref api Some.Package 2.0.0 --since 1.4.0
ref api path/to/Some.Package.2.0.0.nupkg --framework netstandard2.0 --type 'Some.Namespace.*'
ref diff path/to/old.dll path/to/new.dll
ref dif path/to/old.nupkg path/to/new.nupkg --framework net10.0
ref diff Serilog 4.3.0 4.4.2
ref diff
ref sdk path/to/App.csproj
ref review . --catalog-only
ref review path/to/App.csproj --refresh --package 'NuGet.*'
ref review path/to/App.slnx --catalog-only --refresh
ref versions path/to/index.json --current 1.2.3    # for scripts; the list of `ref help` leaves it out
ref help update
ref update --json
ref processes
ref runtime --pid 12345 --seconds 1 --timeout 30
ref reflection path/to/library.dll --json
ref reflection path/to/library.dll --fail-on-findings
ref layers path/to/library.dll --forbid 'MyApp.Domain.*=>MyApp.Infrastructure.*' --cycles
ref layers path/to/a.dll path/to/b.dll --types --json
ref layers path/to/a.dll path/to/b.dll --namespaces-only --json
ref layers path/to/App.dll --mermaid --depth 2
ref effects path/to/library.dll --type 'MyApp.Domain.*' --pure
ref effects path/to/new/library.dll --since path/to/old/library.dll
ref effects path/to/library.dll --forbid filesystem --forbid network --json
ref shapes path/to/App.dll --fail-on captive-dependency --fail-on ctor-cycle
ref shapes path/to/App.dll --gate-call 'MyApp.FeatureFlags.IsEnabled' --json
ref aot inspect path/to/library.dll
ref aot publish path/to/App.csproj --rid osx-arm64 --framework net10.0 --output ./artifacts/aot-audit
ref warnings path/to/App.slnx
ref warnings --files src/App/Program.cs --json
ref warnings --gate -c Release
ref warnings --gate -c Release --rider-only
ref outdated path/to/App.slnx --json
ref cleanup src/App/Program.cs --solution path/to/App.slnx
ref suppressions path/to/App.slnx --gate -c Release
ref suppressions --measure --json
ref unused path/to/App.slnx -c Release
ref unused --gate -c Release --json
```

The default terminal view uses Spectre.Console tables, trees and status panels. ANSI is
disabled for redirected output and `NO_COLOR`. A terminal's width breaks long lines; a pipe or a file
has no width, so there each name, path and table row stays on one line. `--plain` gives compact unstyled text.
Add `--json` to any command for structured output; it contains no presentation markup.
`--plain` and `--json` are mutually exclusive. Quote wildcard patterns so the shell
passes them to RefTrace. Package and project library IDs match case-insensitively. The ID of a
project is its package ID, such as `ANcpLua.Ward` for `Ward.Analyzers.csproj`, so `why` and
`--forbid-project` also find it by its file, `Ward.Analyzers` or `Ward.Analyzers.csproj`, and
`--forbid-project` by its path, `src/Ward.Analyzers/*`. On Linux the case of the path counts. `--type` takes a type's own name, `Scaffold` or `List`, or its full
metadata name, with `+` for nesting and a backtick followed by the generic parameter count:
`Ward.Cli.Scaffold`, ``System.Collections.Generic.List`1``. Case counts. A pattern with `*` or `?` is
about the full name: `*Client*`, `Ward.*`. A `--type` that matches nothing ends with exit 2, because
an empty answer reads as a clean one.

`ref api` prints its Markdown document in the terminal view and with `--plain` alike; it has no table view.
The document is written with line feeds on every platform. `ref warnings`, `ref outdated`, `ref cleanup`,
`ref suppressions`, `ref unused` and `ref runtime` print their text reports the same way.

`--seconds` and `--timeout` accept a decimal point in every locale, as well as the local
decimal separator. For example, under `de_AT`, `0.25` and `0,25` both mean a quarter
of a second. Omit thousands separators.

`ref update` and `ref --update` select the latest stable RefTrace package from nuget.org.
Pass `--source <feed>` for an alternate NuGet feed or local package directory. A global or
custom tool-path shim updates its own directory. A manifest tool updates the existing pin
identified by the SDK in the current project. The command requires the .NET SDK.

For synchronous updates the `update` report includes the target, outcome, SDK exit code, stdout
and stderr. On Windows a running shim locks files the SDK needs to replace. The command starts
a Windows PowerShell worker and returns `scheduled` with a `resultFile` path once the worker
acknowledges the handoff. That file appears
after the shim exits and the SDK finishes. It contains the final outcome, exit code and output.
Read it, check `ref version`, and discard it when done.

`--framework` accepts an exact recorded target name, a TFM, or a TFM/RID such as
`net10.0/linux-x64`. Without it, `why` and `check` read every framework of a project, while
`assets` and `packages` return `ambiguous-target` when there are several. A restore for a
runtime identifier records `net10.0/linux-x64` beside `net10.0`. `why` and `check` read that target too,
and `why` shows it where it alone has the package, such as
`runtime.linux-x64.Microsoft.DotNet.ILCompiler`. `assets` and `packages` read it only when `--framework`
names it. `--framework net10.0` means its runtime identifiers too in `why` and `check`, and leaves out
the projects of a solution or directory that are not for it.

`assets`, `packages`, `why` and `check` accept an optional project: project file, `.slnx` or
`.sln` solution, directory, or explicit assets JSON. Omission means `.`. A directory with one
`.slnx`, or with one `.sln` and no `.slnx`, means that solution, and an answer about it says so
(`in 18 projects of Shop.slnx`), because a project that it doesn't list is not read. In any other, discovery
excludes build outputs, version-control folders and symlinked subdirectories. `assets` and
`packages` need a single project; several produce `ambiguous-project` with candidate paths.
`why` and `check` read all of them, four at a time, and `review` includes all of them too.
MSBuild's evaluated `ProjectAssetsFile` is honored, and its recorded project identity must match
the project. Missing or mismatched restore evidence requires the caller to restore the project. A
multi-targeted project gets `ProjectAssetsFile` only from the props file that restore writes;
before its first restore RefTrace names `project.assets.json` in `MSBuildProjectExtensionsPath`
and returns `restore-required`. A project in the old format with a `packages.config` never gets this file and
returns `unsupported-project`.

The restore leaves out a project reference with `ReferenceOutputAssembly="false"`, as analyzers and source
generators are referenced, and so `why` and `check --forbid-project` don't see it.

The `why` command takes the dependency first and shows one deterministic shortest path for each
project that has it, including the root project. The other direct dependencies that lead to it
stand below the path (`Also through:`), because removing the one shown would not remove the
package. The last lines name the projects without it (`Not in:`) and those that gave no answer
(`Not restored:`, or `Not read:` with the reason), with their paths. It ends with exit 0 when a project has it, 1 when
none has it and all were read, and 2 when none has it and one could not be read. When nothing has
the name but some IDs contain it, `why` and `packages --package` name up to five of them.
`check` puts the violations of all projects into one report, a violation that several frameworks
share once, with the targets that have it. A project that cannot be read ends it with exit 2 and is named, and a
pass says what it looked at: `PASS: none of 214 packages in 4 projects matches Newtonsoft.Json.` A
`--forbid-package` that no package ID can match is `invalid-argument`, because it would pass whatever `check` reads:
`A,B`, `ID@version`, or `--json` where the variable in `--forbid-package $RULE --json` was empty. `--forbid-project`
refuses an empty value and one that begins with `-`.

Explicit `.slnx` or `.sln` input selects only listed `.csproj`, `.fsproj` and `.vbproj` entries;
it does not scan the solution's directory. Paths resolve relative to the solution file,
including entries in logical solution folders. Both slash styles are accepted, repeated normalized paths are
selected once, and non-.NET projects and solution items are ignored. In a `.slnx`, malformed XML,
an invalid root, or a project without a Path returns `invalid-solution`; a missing
listed .NET project returns `file-not-found` with its resolved path. An empty solution
or one with no .NET projects returns `project-not-found`. Solutions are never read as
assets JSON, and XML DTDs are not accepted.

`packages` omits asset arrays by default. `--assets` includes compile, analyzer and runtime
paths, `--direct` restricts
the result to direct dependencies, and `--package` filters IDs by a case-insensitive glob.
JSON and plain output retain full values. A filter with no matches produces an empty list.
See [package reviews](PACKAGE-AUDIT.md) for `review` and its saved evidence contract.

`reflection` reads actual managed IL instructions. Its versioned catalog identifies known
reflection, dynamic loading and dynamic-code method references with caller tokens and IL
offsets. Operands are not mistaken for opcodes. It does not prove execution or reachability.
`--fail-on-findings` makes these references an explicit exit-1 policy.
`caller`, `callerToken` and `ilOffset` locate the IL that contains the call. When that IL
is the generated `MoveNext` of an async or iterator state machine, `declaredMethod` and
`declaredMethodToken` name the method the source declared, found through its `AsyncStateMachineAttribute`,
`IteratorStateMachineAttribute` or `AsyncIteratorStateMachineAttribute`. A runtime-async
method (C# 15, `runtime-async=on`) has no state machine: its calls have the method itself as
`caller` and no `declaredMethod`. Lambdas and local functions are reported under their
compiler-generated names only. A call in a type with `[GeneratedCode]` has `isGenerated` in the JSON.
The text counts these and lists the others, and `--fail-on-findings` leaves them out: the JSON source
generator writes hundreds of them so that a program can be trimmed. `reflection`, `effects`, `layers`,
`shapes` and `aot inspect` refuse a reference assembly, which has no code to read.

`layers` reads managed metadata and IL across one or more DLL/EXE files without loading them
to build the static type and namespace dependency graph. Every edge records its source type,
member, target type, target assembly, and evidence kind (`inheritance`, `interface`, `field`,
`signature`, `attribute`, `local`, `il-call`, `il-field`, `il-type`), including generic type
arguments in `TypeSpecification` and `MethodSpecification` blobs and the types that an attribute
names (`[JsonConverter(typeof(Converter))]`; of `typeof(List<Order>)` only the list). Compiler-generated state
machines and closure display classes are attributed to their enclosing declared types; implicit
CLR root base types (`Object`, `ValueType`, `Enum`, `Delegate`) and compiler-infrastructure
attributes are omitted. `--forbid 'From=>To'` enforces repeatable case-sensitive glob rules
matched against both namespace and metadata type name. There and in `--namespace` a namespace covers
those below it, so `Shop.Domain=>Shop.Infrastructure` needs no `.*`, and `(global)` is the one without
a name. A type covers those inside it. Top-level statements are the class `Program`, in `(global)`. A left side or a `--namespace` that matches nothing in the scanned files ends with exit 2;
that nothing matches the right side is what a kept rule looks like. Namespace cycles (and type
cycles with `--types`) are computed via iterative Tarjan strongly connected components; `--cycles` turns any
detected cycle into an exit-1 policy failure. Reflection, dynamic loading, and string-based DI
lookups are outside static metadata and IL evidence.

`--mermaid` writes the graph of the namespaces as a [Mermaid](https://mermaid.js.org) flowchart and nothing else, for a
Markdown file or mermaid.live. It draws only what lies in the named files; the number on an arrow counts the references. The
arrows of a cycle come first, thick and red. `--depth 2` takes `Shop.Domain.Orders` and `Shop.Domain.Stock` for
`Shop.Domain` and adds their references up, and a cycle that is left then is one between those. A node is called after its
namespace, so a new namespace adds lines to a diff and changes no other. Mermaid draws fewer than 500 arrows unless its
configuration says otherwise, and from there on `ref` says so on standard error. `--mermaid` ends with 0 and takes no
`--json`, `--forbid`, `--cycles` or `--types`, which are for the report.

In the JSON report `edges` holds every single reference and grows to many megabytes for a large application.
`--namespaces-only` leaves it empty; `namespaceDependencies`, `cycles` and `violations` stay as they are.

`effects` says for each method what it touches, from the IL of one or more managed DLL/EXE files. It follows every
value of a method body back to its owner: a parameter, `this`, a static field, or an object the method made itself.
Writing to what the method made is no effect, so filling a local list and returning it is pure. The categories:

| Category | The method |
| --- | --- |
| `mutates-argument` | writes to memory it reaches through a parameter; an `out` parameter is a second return value and doesn't count |
| `mutates-state` | writes through `this`, outside constructors and `init` accessors |
| `mutable-static` | writes through a static field, or reads one that can change: it is not `readonly`, and something other than its type's own initializer writes it or code outside the scan could |
| `non-determinism` | reads the clock, randomness, a timer or a hash code that differs per process |
| `environment` | reads environment variables, host/app context or the local time zone, or reads or writes the console, a log, the current directory, the current `Activity` or the current culture |
| `filesystem`, `network`, `database`, `process` | calls an API of that kind; `database` is ADO.NET by its member names, and `process` includes `Environment.Exit`, `FailFast`, `set_ExitCode` and `SetEnvironmentVariable` |
| `locking`, `sync-over-async`, `async-void`, `reflection`, `unsafe` | uses that construct |

- **Calls.** What a scanned method does to its parameters counts for the caller by owner: a method that fills the list
  it is handed is `mutates-argument`, and a caller that hands it a list of its own stays pure. Everything else a callee
  touches counts for its callers too. `--direct-only` leaves calls out.
- **Generated code.** Lambdas and local functions, closures, async and iterator state machines, delegate caches and
  the caches of a `JsonSerializerContext` belong to the method they are written in and are no state of the program.
  Top-level statements are the method `Program.<Main>$`. A lambda counts where it is created. A `GetHashCode` and a record's generated `ToString` don't answer for a seeded hash
  or the culture themselves; a method that calls them does.
- **Interface and virtual calls** are followed to the scanned implementations. Such a step is marked
  `(possible: IClock.get_Now)` in the path, unless the receiver's own type is known, and a path without one is preferred.
  Interfaces and base types of .NET itself (`IDisposable`, `IEnumerable<T>`, `object`) are followed only from a
  receiver whose type is known, and a call with more than 32 possible targets is not followed: either would tie every
  caller to every implementation.
- **Culture.** `d.ToString()` and `$"{d}"` count for `double`, `float`, `Half`, `decimal` and dates, not for integers, whose
  negative sign alone depends on the culture, nor with a culture passed or a round-trip format (`O`/`o`, `R`/`r`, `s`,
  or `u`) on `DateTime`, `DateTimeOffset`, `DateOnly`, `TimeOnly` (or their `Nullable<T>` wrappers). With
  `System.Globalization.Invariant` in the application's `.runtimeconfig.json` beside a scanned DLL, nothing depends on
  the culture.
- **Blocking.** `task.GetAwaiter().GetResult()` counts like `Wait()` and `Result`, also in an `async` method or an iterator. It
  doesn't where every way to it has made sure of this very task, by an `await` of it or by `if (task.IsCompleted)`,
  `IsCompletedSuccessfully`, `IsFaulted` or `IsCanceled`: the same variable, field or property, which the method hasn't set since.
- **Code outside the scan** is known by a catalogue of names. A method that returns nothing is taken to change what it
  is called on; anything else that is not listed counts as leaving its arguments alone, because a false alarm costs the
  reader more than a miss.

`--pure` forbids every category and `--forbid <category>` (repeatable) one, for the methods that `--type` (repeatable)
and `--method` select. `--method` takes the name alone or behind its full type: `Write`, `Ward.Cli.Scaffold.Write`. A
glob that selects nothing is exit 2, with or without `--pure`, so that a misspelled gate can't pass. Run `--pure` and
`--forbid` against a Release build: Debug builds keep compiler temporaries that can make null-guard analysis stricter,
and when `--pure` or `--forbid` is set `ref effects` prints a note on `stderr` (without changing the exit code)
whenever a scanned assembly carries `DebuggableAttribute` with `DisableOptimizations`. Each violation is one line in the
format MSBuild reads as an error, with file and line from the PDB beside or inside the DLL, or the DLL's path without one:

```text
src/Orders.cs(12,9): error effects-non-determinism: Shop.Orders.Total(Shop.IClock) can have the effect non-determinism through Shop.SystemClock.get_Now (possible: Shop.IClock.get_Now): Reads the clock, … (src/Clock.cs:7)
```

A build target can therefore call it, and the build fails at the line:

```xml
<Target Name="PureCore" AfterTargets="Build">
  <Exec Command="ref effects &quot;$(TargetPath)&quot; --type &quot;Shop.Core.*&quot; --pure" />
</Target>
```

Name the DLLs that implement its interfaces as well, usually the application's, and those of the projects it calls: a
call that ends outside the scanned files has no known effect beyond the catalogue.

`--since <old.dll>` (repeatable, or a folder of old builds) reports only the methods whose effects differ from the old
build: what each gained, with the path, and what it lost. Methods that have the new effect themselves come before the
ones that only call them. A scanned assembly without an old build is new, and all its methods count as added; for the
other assemblies it is read as it is now, so what they call there counts as unchanged. With
`--pure` or `--forbid` only gained effects fail. Every report has the
number of selected methods and the pure ones per assembly: at its end with `--pure`, `--forbid` or `--since`,
else at its beginning, with how many methods each category has. Projects of the same build that the scanned
ones use and that were not named stand there too (`notRead`; a PDB beside the DLL tells them from packages),
because what they do is missing in the answer.

An application of 8,580 methods took 1.2 s of CPU time on 2026-12-22 (nami's five assemblies, an M-series Mac). Code whose
methods call each other in large circles takes longer: 39 s for the 16,330 methods of `System.Private.Xml` and two
minutes for the 39,928 of Roslyn's C# compiler.

What slips through:

- A call to an interface whose implementations are not scanned, or into an assembly that is not. The catalogue covers
  .NET itself and what follows from a name or a signature.
- A delegate that comes from outside the scan, or is stored and invoked elsewhere. When a scanned method invokes a
  function it was passed, what the function does to its own argument is not carried back.
- What a static initializer does when a method triggers it. It is listed as a method of its own, `.cctor`.
- A call with more than 32 possible targets, and objects more than three fields deep.
- `GetAwaiter().GetResult()` behind a check of a field or a property that another method has given a new task in between.

What is reported although it can't happen:

- An effect in a branch that the caller's arguments rule out.
- Blocking on a task that is finished. `Wait()` and `Result` count always, also in `if (task.IsCompleted) return task.Result`.
  `GetAwaiter().GetResult()` counts when the method waited for the task only as a part of something, as in
  `await Task.WhenAll(task, other)`, when the task comes out of a list, and when a `yield return`, a `catch` that goes on or, in
  an async iterator, another `await` stands between.
- A write to an own object inside a collection that also holds objects of an argument: the collection is one place.
- A write to an own object in a field that first held an argument's: `box.Tags = other.Tags; box.Tags = box.Tags.ToList();
  box.Tags.Add("a")`. Fields are read regardless of order. The variables of a closure and of an async method or iterator
  that is compiled to a state machine are fields too, so `items = items.ToList()` doesn't help there.

`shapes` runs four deterministic metadata and IL checks across one or more managed DLL/EXE files:
unreachable private/internal methods from entry points, externally accessible APIs, DI-registered
constructors, types that ASP.NET Core or the host creates and calls (`UseMiddleware<T>`,
`AddHostedService<T>`, `MapGrpcService<T>` and others, by name), types that an attribute names
(`[assembly: RazorCompiledItem(typeof(Page), …)]`, which Razor writes for every view, or
`[JsonConverter(typeof(Converter))]`), test/initializer attributes and `--entry` globs. Where the code
uses an instance and no constructor that it can reach made one, a deserializer or other reflection did,
so its constructors count as reached. In a class that the code creates itself, the one with `[JsonConstructor]` does, and
the accessors of a property with `[JsonInclude]` are not reported. Reading a static field runs the static constructor of its class.
The constructor of a class that has none of its own is reported only where nobody uses the class. Each
finding has its line (`location`) when the portable PDB is there; DI constructor cycles and captive dependencies (`Singleton` depending directly or
transitively on `Scoped` or `Transient` services registered via `Add*`/`TryAdd*`; a hosted service is a
singleton, a context of `AddDbContext<T>` scoped and a client of `AddHttpClient<T>` transient);
decorator and composite wrapper shapes (implements `T`, stores `T` or a collection of `T`, accepts it
in a constructor, and delegates to `T` in IL); and string
literals (`ldstr`) passed to built-in feature-flag/configuration/`AppContext`/environment gates
or custom `--gate-call` method globs. `--fail-on` (`captive-dependency`, `ctor-cycle`,
`unreachable`) enforces an exit-1 policy. Known limit: generic interface or base-class dispatch is
matched by method name and parameter-shape arity without comparing closed type arguments, so a call
through `IHandler<Order>` treats every `IHandler<T>` implementation's matching override (such as
`IHandler<Invoice>`, even if never constructed) as reachable. A constructor that takes its own type,
as a copy constructor or a linked list does, is a cycle only when the container creates that type. A parameter with
`[FromKeyedServices("sql")]` gets only the services registered with that key, and every other one only those without a key. A
key that is no string literal, such as an enum, stands for every key, and `[FromKeyedServices(null)]` asks for a service without one.

`aot inspect` reads compatibility declarations, annotations and static reflection evidence.
Its assessment remains `not-established`, even when compatibility is declared or no known
method reference is found. Annotation data identifies whether arguments were decoded.
ReadyToRun is not treated as Native AOT.

`aot publish` explicitly runs the project's restore/build/publish targets with Native AOT
enabled and warnings as errors. It requires a dedicated output directory and records the
selected SDK version, exact arguments, working directory, RID, UTC interval, exit code,
compiler diagnostics, unique text log and binary log. The linker and most errors of the Native AOT
targets have no code, so a failure without a coded reason ends with the last 15 lines of the log
(`severity` is `log`). Each run gets a new subdirectory
under `--output`, so older outputs cannot be mistaken for the latest audit. `--framework`
selects the inner target of a multi-targeted project. The report also contains a labeled
MSBuild property snapshot from evaluation before publish; targets may change values later.
The audit inherits the project's environment, without the MSBuild server as in every command, and does not
rewrite its SDK/feed settings.
It does not push a NuGet package. Project-supplied
suppression/build settings remain in effect. Success applies to that configuration only.

`warnings` runs two engines and joins what they report; with `--rider-only` it runs the second one alone (see
there). It takes a `.slnx` or `.sln` solution, a project
file, or a folder that holds exactly one of the first kind it has (`.slnx`, `.sln`, then project files); the
path is resolved to its spelling on disk, links included, because a build started under another spelling of
its folder can ignore `.editorconfig` sections.

* **The build.** `dotnet build --no-incremental -p:EnforceCodeStyleInBuild=true -p:NuGetAudit=false
  -p:ArtifactsPath=<folder>` and the five properties under "Warnings stay warnings", run in the solution's
  folder, so `global.json` selects the SDK. Every run is a
  full rebuild, because an incremental build that compiles nothing prints no warnings. Its output goes to a
  folder of its own below the user's cache folder (`~/Library/Caches/RefTrace` on macOS, `$XDG_CACHE_HOME` or
  `~/.cache/RefTrace` on Linux, `%LOCALAPPDATA%\RefTrace\Cache` on Windows), which the run deletes when it
  ends, so a full rebuild does not touch the solution's own `bin` and `obj`. A repository that sets its output folders
  without `ArtifactsPath` receives the build there. `EnforceCodeStyleInBuild` runs the SDK's code-style
  analyzers (IDE rules) in the build. `NuGetAudit` is off: it asks the package source for known
  vulnerabilities, and its answer changes with the day and the network. The restore inside the build reads
  the packages already on the machine and reaches a package source only for one that is missing.
* **The build's findings** come from a logger, not from the console text. `warnings` adds
  `-logger:RefTrace.BuildLogger.DiagnosticLogger,<RefTrace.BuildLogger.dll>;<file>` to the build; the
  assembly lies beside the tool's own, targets `netstandard2.0` and writes each warning and error that MSBuild
  raises as one line of JSON (`level`, `code`, `file`, `line`, `message`, `project`), and each project file the
  build starts once, as `{"started": "<path>"}`. The build in place gets it as well, for that second purpose
  only; a logger changes no output. The console text cannot
  carry that: MSBuild prints every line of a message as a diagnostic of its own, with the same file, code and
  project, so a message of two lines reads exactly like two diagnostics at one place. Measured on 2026-12-10
  with SDK 11.0.101 on a library for `netstandard2.0` that sets `IsTrimmable`: the console printed NETSDK1212
  as two lines per event, and 0.17.1 listed two findings; the logger got one event with a message of two
  lines. NuGet's NU1605, NU1608 and NU1107 have such messages, too. Up to 0.17.1 `warnings` read the console
  text. Three things follow from reading events:
  * A warning that a task or a tool raises without an ID is a finding with an empty `code`; the console
    reader left it out. `--gate` prints it as MSBuild does, `warning : text`. For a tool's line such as
    `ld : warning : text` MSBuild takes the name before the first colon as the file. A name without a folder,
    an extension and a line is read as the tool's: the finding has no file, and the name stays in the message
    (`ld: text`), except for `CSC`, `MSBUILD` and `EXEC`.
  * A `.targets` or `.props` file of an SDK or a package lies outside the solution's folder, at a path that
    each machine spells its own way (`/usr/local/share/dotnet/sdk/…` on macOS). What MSBuild raises there
    for a project of the solution is listed at the project file, without a line, and the finding's `note`
    names the file and line it came from. So `--gate` prints the same line for it on every machine, and
    `--files` with the project file reports it. The same holds for a file that the repository keeps beside
    the solution's folder. A file in a folder above it, such as a `Directory.Build.targets` that MSBuild finds
    by its name, keeps its own place and is named from the solution's folder: `../Directory.Build.targets`.
  * A build that succeeds without the logger's file has said nothing about its warnings and is
    `build-failed`, exit 2. A build that fails before MSBuild loads the logger is reported with the last
    lines of its console text, as every build that fails without a diagnostic is.
  * MSBuild splits `-p:` and `-logger:` at commas and semicolons, which a folder's name can have. Measured on
    2026-12-10 with SDK 11.0.101: such a folder in `-p:ArtifactsPath=` is MSB1006, which every version since
    0.16.0 ran into when the cache folder had one, and in the logger's paths MSB1021. The property now carries
    them as `%2C` and `%3B`, and the logger's paths are quoted. `WarningsBuildTests` builds with such a cache
    folder.
* **Warnings stay warnings.** A solution that treats warnings as errors stops its build at the first project
  with a warning. The projects that reference it are never compiled, so their findings are missing, and a
  second run after the fix lists new ones. On nami's Release configuration 0.17.0 listed 24 of 32 findings
  that way (2026-12-10). Since 0.17.1 the rebuild passes five global properties, and each finding is listed
  on the first run, by its code and as a warning; a warning fails the run as an error does. Each property
  answers another way of asking for errors. Measured on 2026-12-10 with SDK 11.0.101 on a solution where B
  references A and both have a compiler warning (CS0168), an analyzer warning that is on by default (CA2200)
  and a code-style warning (IDE0051):

  | The solution sets | Its own build | Left a warning by |
  | --- | --- | --- |
  | `TreatWarningsAsErrors=true` | A's three as errors, B not compiled | `TreatWarningsAsErrors=false` |
  | `WarningsAsErrors` with CS0168 | A's CS0168 as an error, B not compiled | `WarningsAsErrors=` (empty) |
  | `CodeAnalysisTreatWarningsAsErrors=true` | A's CA2200 as an error, B not compiled | `CodeAnalysisTreatWarningsAsErrors=false` |
  | `MSBuildTreatWarningsAsErrors=true` | all six as errors, both compiled | `MSBuildTreatWarningsAsErrors=false` |
  | `MSBuildWarningsAsErrors` with CS0168 | both CS0168 as errors, both compiled | `MSBuildWarningsAsErrors=` (empty) |

  No property of one row changed the result of another row, and with all five each of the solutions listed
  six warnings. The first three reach the compiler: the SDK's targets hand `TreatWarningsAsErrors` and
  `WarningsAsErrors` to `Csc`, and `CodeAnalysisTreatWarningsAsErrors` selects the SDK analyzers' rule files
  that end in `_warnaserror`. The last two are read by MSBuild itself, which turns what a project logs into
  errors without stopping the build. `WarningsAsErrors=` also leaves the two the SDK adds, NU1605 and
  SYSLIB0011, as warnings. jb gets the same five as `--properties`: jb 2026.3.1 reported the compiler's and
  the analyzers' warnings as errors for the first three rows and as warnings with the properties, and its
  cache did not carry the level from one run to the next.

  What stays an error:

  * A rule that `.editorconfig`, `.globalconfig` or a rule set file sets to `error`. With CA2200 set to
    `error` the build listed A's CA2200 as an error next to A's two warnings and did not compile B. Rider
    still inspects B from its source, so B's findings that only the build reports are missing until the
    error is fixed; a note says that the build column can be incomplete.
  * `-warnaserror` in a `Directory.Build.rsp` is a switch of MSBuild's command line and no property: both
    projects were compiled and every finding was listed, as an error.
* **Rider's inspections.** `jb inspectcode --no-build --no-updates --no-swea` with the SDK version the build
  selected (`--dotnetcoresdk`) and `--disable-settings-layers=GlobalAll;GlobalPerProduct;SolutionPersonal;ProjectPersonal`.
  `.editorconfig` and the team-shared `.DotSettings` layers of the solution and its projects count; settings
  saved on one machine do not. For `App.slnx`, jb 2026.3.1 reads the solution's layer from `App.sln.DotSettings`
  and from `App.slnx.DotSettings` alike (measured on 2026-12-09 with a severity set in each file). jb is the one that `dotnet tool list --local` resolves for the solution's
  folder (package `JetBrains.ReSharper.GlobalTools`), started with `dotnet tool run jb`; without such a pin
  the `jb` on `PATH` runs and a note says so, and `--gate` exits 2 instead. With `--no-build` jb reads source
  generators and references from the solution's own `bin` and `obj` of the selected configuration and leaves
  its design-time files in `obj`, as Rider does when it opens the solution. `--properties` carries the
  configuration, when one is selected, and the five properties of "Warnings stay warnings". jb leaves out the
  folders of the projects that the solution lists but does not build (`--exclude`, see "Projects that one
  engine judges"). For a project run alone with a configuration, jb's environment carries `Configuration`
  as well, see there.
* **The solution's own outputs.** Before either engine starts, `warnings` runs `dotnet restore
  -p:NuGetAudit=false` (plus `-p:Configuration=<config>` when `-c` is set) on the solution and then `dotnet build --no-restore` in place, in the selected
  configuration and with no other property, so the outputs are the ones the repository's own build leaves.
  Rider reads each project's packages from the restore in the project's own `obj` folder, a source generator
  that is a project of the solution from that project's output, and generated code from `obj`; a build can read
  the solution's outputs too. Measured on 2026-12-10: on a fresh clone without a restore, jb 2026.3.1 reported
  `Cannot resolve symbol` for a name from a package, on every run; with a restore alone it still could not
  resolve what an in-solution source generator adds; and nami's rebuild failed with CS0006 for four reference
  assemblies, because its test fixtures are built against the solution's own outputs. With the build in place,
  a fresh clone's first run prints what every later run prints. With `--files` the build in place compiles
  what the rebuild compiles, the projects of the named files, so a project that another agent is editing does
  not stand in the way; the restore covers the whole solution. Names that Rider cannot resolve where the
  build reports no error stay in the report as findings, with a note.

  A solution that treats warnings as errors fails this restore or this build at its first warning, and then
  Rider and the rebuild lack the outputs of that project and of the projects that reference it. So a restore
  or a build in place that fails runs once more with the five properties of "Warnings stay warnings"; with
  `--rider-only` it does not, see there. A
  restore that fails both times is `restore-failed`, exit 2. A build in place that fails both times while the
  rebuild succeeds is `build-failed`, exit 2; when the rebuild fails as well, its errors are the report.

  Outputs that such a second build leaves in place must not stay. Measured on 2026-12-10 with SDK 11.0.101:
  after it, the solution's own `dotnet build` found both projects up to date, compiled nothing and exited 0,
  although the same build fails on a fresh clone; `TreatWarningsAsErrors` is no input of the compiler's
  up-to-date check. So when both engines have finished, also after one of them failed, `warnings` runs
  `dotnet clean` on what it built in place, with the configuration and no other property, and a note says so.
  After the clean the solution's own build failed again at the same warnings. A clean that fails is
  `build-failed`, exit 2, and its message says to run `dotnet clean`. The clean runs only when the second
  build printed a warning that the first had not printed as a warning. When each of its warnings was a
  warning for the solution's own build already, as when a project does not compile, it compiled nothing
  that build refuses, and the outputs stay. A solution whose own build succeeds never gets the second build
  or the clean: its outputs stay, as before. A second restore needs no undoing:
  after it the solution's own build restored again and failed at the restore warning as before (measured with
  NU1510 the same day).
* **jb's cache.** jb keeps its caches in a folder per jb version and solution, which makes later runs
  faster: `<cache>/inspectcode/<jb version>/<solution name>-<hash>`, with `.rules` and `.lock` files of that
  name beside it. The `.rules` file holds the state of the rule inputs the cache belongs to; the `.lock` file
  serializes concurrent `ref warnings` runs on the same solution (default wait: 1 hour, else
  `cache-lock-timeout` and exit 2). `<cache>` is the folder
  that the environment variable `REFTRACE_CACHE` names, else the user's cache folder named under "The build".
  `<jb version>` is the pinned version, or `global` for the `jb` on `PATH`. `<solution name>` is the file name
  of the solution or project without its extension, and `<hash>` the first 16 hex digits of the SHA-256 of
  its full path as the disk spells it, so two checkouts of one repository have two folders:
  `printf %s "$(pwd -P)/MyApp.slnx" | shasum -a 256 | cut -c1-16` prints the hash on macOS and Linux. Deleting a
  folder, or all of `<cache>/inspectcode`, costs one slower run and nothing else. 0.16.0 gave jb the version
  folder itself for all solutions; the folders jb named there, `_<solution>.<number>.00`, are no longer read.
  The folder `<cache>/runs` holds each run's rebuild until the run ends.

  jb 2026.3.1 also answers from that cache after a rule changed: a CA rule set to
  `none` in `.editorconfig`, or named in a project's `NoWarn`, was still reported, and an empty cache reported
  nothing (measured on 2026-12-10; a ReSharper inspection and a compiler warning followed the change). So
  the cache belongs to one state of the rule inputs, and `warnings` empties it when they change. jb 2026.3.2.1 answered
  right from the filled cache, in a small project where only the configuration or an environment variable put a CA
  rule into `NoWarn`, in both orders (2027-01-02). The rule
  inputs are: every `.editorconfig`, `.globalconfig`, `*.DotSettings`, `global.json`, `*.props`, `*.targets`
  and project file in the solution's folder (`bin`, `obj`, `artifacts`, `node_modules` and dot-folders such
  as `.git` left out); `.editorconfig`, `.globalconfig`, `global.json` and the `Directory.*` files of the
  folders above it; and, read from an MSBuild evaluation of every project, the files its `EditorConfigFiles`
  and `GlobalAnalyzerConfigFiles` items name, which is where a package or an SDK brings rule files in from
  its own folder, its `project.assets.json`, which names every analyzer package's resolved version, and its `NoWarn`,
  which a condition can give another value in Release than in Debug.
* **The join.** A build diagnostic and a Rider finding are one row when they have the same ID at the same
  file and line: Rider repeats compiler diagnostics in its own implementation (`CSharpWarnings::CS8600`, or
  an inspection whose documentation is the compiler's page, such as `UnusedVariable.Compiler` for CS0168) and
  runs Roslyn analyzers itself. IDE1006 and Rider's `InconsistentNaming` at one place share a row. A
  diagnostic repeated for each target framework counts once.

  Rider names some compiler warnings together. Of the 3,232 rules that jb 2026.3.1 lists with
  `--dumpIssuesTypes` (read on 2026-12-10), 247 are in a `CompilerWarnings` category: 217 carry one compiler
  code (`CSharpWarnings::CS8600`), 6 are the inspections named `*.Compiler` whose documentation is the
  compiler's page, 18 belong to C++ and XAML, and 6 list several codes: `CS0108,CS0114`, `CS0252,CS0253`,
  `CS0660,CS0661` and `CS1574,CS1584,CS1581,CS1580` for C#, `BC42105,BC42106,BC42107` and
  `BC42353,BC42354,BC42355` for Visual Basic. The lists are no `*.Compiler` inspection: their documentation
  is a JetBrains page, so that rule does not reach them, and up to 0.17.1 such a finding was a `Rider only`
  inspection beside the build's `build only` row. A Rider finding of such a list now shares its row with the
  build's finding of any of its codes at that file and line, under the build's code; when two of the codes
  are at one line, each Rider finding takes one, in the order of Rider's report: the engines word their
  messages differently, so nothing says which of the two belongs to which code. Where the build reports
  none, the row keeps the list as its ID. Each row names where it was seen (`build only`,
  `Rider only`, `build + Rider`) and the source of its ID: `CS` the C# compiler, `CA` and `IDE` the SDK's
  analyzers, `IL` ILLink, `SYSLIB`, `NETSDK`, `NU` NuGet restore, `MSB` MSBuild, anything else an analyzer from
  a package or project reference, and for a Rider inspection ReSharper's engine.
* **Notes.** Known false findings of the jb version in use, with their YouTrack IDs (below 2026.3.0.1:
  RSRP-505432; below 2026.3.1: RSRP-505479 and RSRP-505485; below 2026.3.2: RSRP-505490); a jb version that
  differs from the Rider installed on a Mac; Rider's built-in naming rules seen in its findings; a failed build, whose findings can be incomplete
  because the projects that reference a failing project are not compiled; a build in place that ran with
  warnings left as warnings and was cleaned afterwards; projects that one engine judges or neither does (see
  there); compiler errors that only Rider reports. After a build without an error such an error is most likely
  jb's reading of code the compiler accepts, and the note says so: jb 2026.3.1 read
  `condition ? dictionary : [with(comparer)]`, valid C# 15, as 9 compiler errors in one repository
  (2026-12-10), and as `Cannot convert expression type 'collection expression'` on a two-line sample
  (2026-12-11); jb 2026.3.2 reports no error on `condition ? dictionary : [with(comparer)]` or
  `dictionary ??= [with(comparer)]` (checked with SDK 11.0.101 on 2026-12-18). Such an error still counts and
  fails the run: Rider shows it as an error, the construct has a form both engines read
  (`new Dictionary<,>(comparer)`), and the same kind of finding, 7 names jb could not resolve, was the only
  sign of a run that read the wrong outputs (see "Projects that one engine judges"). After a failed build the
  note names only what Rider cannot resolve, since the outputs it reads can be missing. (When a `global.json`
  SDK pin differs from the SDK dotnet selected, the `dotnet build` header line states it directly as
  `SDK <selected> (<global.json> pins <pinned>)` instead of repeating it as a note.)
* **Projects that one engine judges.** jb loads the projects that the solution lists, or the one project
  named; the build compiles what the solution's configuration and the project references reach. The logger
  names the projects that the build in place starts, and the header names where the two differ. Neither is a
  finding: nothing is counted, and the exit code does not change.
  * A project that the solution lists but does not build, because its configuration turns the build of it
    off (`<Build Project="false" />` in a `.slnx`, no `Build.0` line in a `.sln`), is left out of jb with
    `--exclude=<its folder>/**`, so neither engine judges it, and a note names it. In one repository a demo
    whose code fails on purpose had given 9 errors that only Rider reported (2026-12-10). A project whose
    folder holds the folder of a project that jb inspects, or that lies outside the solution's folder, cannot
    be left out by its folder; nor can one whose folder lies in such a folder, since the SDK compiles every
    file below a project's folder. jb inspects such a project, and a note says that Rider alone judged it, so
    that a compiler error there is not taken for a jb defect. With `--files` the build compiles the projects
    of the named files instead of the solution, and a build in place that failed may not have started every
    project it would have, so in both cases nothing is left out.
  * A project that the build compiles but the solution does not list, such as a tool that a test project
    references, is read by jb only as an assembly: Rider never inspects its code, and its findings come from
    the build alone. A note names it. In one repository that was a docs generator (2026-12-10). For a project
    run alone, the projects it references are such projects.
  * jb reads a project that its solution does not hold from that project's output. Measured on 2026-12-11
    with jb 2026.3.1 and SDK 11.0.101 on `App` referencing `Lib`: for `App.csproj` run alone with
    `Configuration=Release` in `--properties` and only Release outputs on disk, jb logged `Referenced project
    'Lib' not found in the solution, it's output assembly wasn't found either` and reported `Cannot resolve
    symbol 'Lib'`; with Debug outputs of `Lib` it reported nothing. With `Configuration=Release` in its
    environment, which MSBuild takes as a property that a global property may still set, it read the Release
    outputs. `dotnet build App.csproj -c Release` compiles `Lib` in Release, so for a project run alone with a
    configuration jb's environment carries it; RefTrace 0.17.1 had given 7 such errors on a docs generator
    run alone with `-c Release` (2026-12-10). A solution is the reverse: for `App.slnx` listing `App` and not
    `Lib`, jb read `Lib` in the configuration of `--properties`, Release, while `dotnet build App.slnx -c
    Release` compiled `Lib` in Debug, because MSBuild removes `Configuration` from a reference that the
    solution does not list. So for a solution with a configuration, `warnings` also builds each such project
    in place in that configuration; without a configuration both are Debug. On its own such a project can fail
    where it builds as a reference (every target framework is built, and no reference hands it properties):
    then a note says that jb lacks its outputs, and the run goes on. A build that succeeds only with warnings
    left as warnings is removed afterwards with `dotnet clean`, as under "The solution's own outputs".
* **`NoWarn`.** An ID in a project's `NoWarn` reaches neither report: the compiler drops the diagnostic,
  MSBuild turns its own into a message (the SDK fills `MSBuildWarningsAsMessages` from `NoWarn`), and jb
  leaves the finding out. Measured on 2026-12-10 with SDK 11.0.101 and jb 2026.3.1 on the library above:
  with `<NoWarn>$(NoWarn);CS1574;NETSDK1212</NoWarn>` the build raised nothing and jb reported nothing, where
  both had three findings without it. So `warnings` names what is hidden that way. It reads the `NoWarn`
  that MSBuild evaluates for each project, in the evaluation that names the rule inputs. A project built for
  several target frameworks is evaluated for each of them, and one that hides an ID only for some is named
  with those (`Lib/Lib.csproj (net11.0 only)`), because its findings for the others are listed. IDs are compared as the engines print them: a bare number is a
  warning of the project's compiler, so `1591` in a C# project is CS1591 and `42353` in a Visual Basic
  project BC42353. Left out are the IDs that the SDK's
  own files put there, read in SDK 11.0.101: CS1701 and CS1702 (`Microsoft.NET.Sdk.CSharp.props`, when the
  project sets none), IL2121 (`Microsoft.NET.ILLink.targets`, for a project that is published trimmed, which
  `PublishAot` implies) and the ten of `Microsoft.NET.Sdk.VisualBasic.props`. For each remaining ID the header
  lists the projects and the files that name it in a `NoWarn` property: the project files, `.props` and
  `.targets` files of the solution's folder and the `Directory.*` files above it. An ID that none of them
  names comes from an SDK or a package, or reaches `NoWarn` through another property; the line says so. IDs with the same projects and files share
  a line, and `every project` stands for all projects of the run. With `--files` the lines cover the projects
  that were built for the named files; a project that the solution does not list is built but not read. The lines are in the header, in `--gate` too, because they say what
  the run could not judge. They are no findings: they have no level, are not counted, and change neither the
  verdict nor the exit code. Other ways to hide a finding are not read: `#pragma warning disable`,
  `[SuppressMessage]`, a `NoWarn` on one `PackageReference`, and `MSBuildWarningsAsMessages` set on its own.
* **`--files`.** Named files are given relative to the current folder, the solution's folder, or absolute,
  and must lie in the solution's folder (relative paths resolve against the current folder first, falling back
  to the solution's folder; a directory is refused with `invalid-argument`). jb gets them as `--include`; the
  build compiles the nearest project above each file,
  with the projects it references, instead of the whole solution, and falls back to the solution when a file
  has no single project above it. The report keeps findings in the named files, and build errors elsewhere
  when the build failed, because they stop the build before it reaches the named files.
* **Solution-wide analysis is off** (`--no-swea`) since 0.17.0, so a file gets the same findings alone and in
  a run on the whole solution, and the inspections that need the whole solution are not in the report: the
  ones whose name ends in `.Global`, such as `UnusedMember.Global` and `NotAccessedPositionalProperty.Global`.
  Measured on 2026-12-10 with jb 2026.3.1 on nami, a solution of twelve projects, with a rule set that leaves
  the `.Global` inspections off (ANcpLua.NET.Sdk 5.0.0), each run with an empty cache: the whole solution gave
  the same 20 warnings with and without solution-wide analysis, in 248 s and 62 s; one file gave none either
  way, in 288 s and 21 s. On the solution's own rules, the day before, solution-wide analysis had found 6 of
  156 warnings, all `NotAccessedPositionalProperty.Global`. 0.16.0 ran with solution-wide analysis on. The
  price is paid with a filled cache: jb then took 62 s again for the whole solution without solution-wide
  analysis and 20 s with it, because its cache holds the solution-wide results. An empty cache is the common
  case where it matters most: on a CI runner or in a cloud session, and after every change to a rule or a
  project file, which empties the cache.
* **Timings**, measured on 2026-12-10 on a MacBook Air with SDK 11.0.101 and jb 2026.3.1 on nami, with
  everything restored and built: one file with `--files` took 26 s and 27 s (the restore 0.3 s, the build in
  place 0.4 s, the rebuild of the file's project 3 s, jb 19.5 s); the whole solution took 63 s (the rebuild
  6 s, jb 62 s). On a fresh worktree, never restored or built and with an empty cache, the whole solution
  took 65 s. Since 0.18.0 every run prints its own: the build's and Rider's wall time at the end of their
  header lines, and a `time` line with the whole run, the restore and the build in place. The build's time is
  that of the rebuild; Rider's is that of its side of the run, which reads the rule inputs (an MSBuild
  evaluation of every project) before jb starts. The rebuild and Rider run side by side, so the whole run is
  shorter than the sum of its parts.
* **`--gate`.** Prints the header and one line per warning or error,
  `path:line: level ID: message  [where; source]`, sorted by path, line, ID and message, then `PASS` or `FAIL`.
  Notes that depend on the machine, such as the installed Rider, are left out; the times in the header are
  the run's own, and every other line is the same on every machine for one commit. Rider's suggestions are
  never printed: jb runs with `--severity=WARNING`, and `--gate` refuses `--all`.
* **`--all`** runs jb with `--severity=SUGGESTION` and lists its suggestions as level `note`; they never fail.
  Without `--all` jb runs with `--severity=WARNING`, and no suggestion is listed or counted.
  **`--configuration`** passes `-c` to the build and `Configuration` to jb.
* **`--rider-only`** (since 0.24.0) runs Rider's inspections and not the build engine: the rebuild of "The
  build" does not start, and the run's folder below `<cache>/runs` holds jb's report and no build. It is for a
  caller whose own build treats warnings as errors and has just succeeded on the same files. Measured on
  2026-12-15 on nami, on one Mac: its gate first runs `Compile`, a Release build in which every warning is an
  error (`TreatWarningsAsErrors=true` and `EnforceCodeStyleInBuild=true`, as MSBuild evaluates them), and only
  then `ref warnings --gate -c Release`. After that green build the rebuild can only report
  `0 errors, 0 warnings` again, and it costs: one such `ref warnings --gate` took 148.9 s, with the rebuild at
  57.8 s and Rider at 105.5 s beside it, and `jb inspectcode` alone with the same arguments took 79 s directly
  after (71, 80 and 79 s in three runs). In four gates that night Rider took 158.8, 174.7, 218.3 and 284.2 s
  beside the rebuild. So a caller that has just built with warnings as errors loses about 27 s of wall time
  to the rebuild on a calm machine, more on a busy one, and the CPU of a full solution build on every core.
  On RefTrace itself, directly after its Release build, a run with the option took 43.2 s the same day (the
  restore 0.3 s, the build in place 0.8 s and Rider 42.0 s), and the gate's run without it 44.4 s, with the
  rebuild at 6.6 s beside Rider at 43.6 s: a solution whose rebuild is short gains about a second.

  What stays as without the option: the restore; the build in place with RefTrace's logger, from which the
  projects that one engine judges are read; the build in place of a project that the solution's build
  compiles but the solution does not list, with its second try and its `dotnet clean` (see "Projects that one
  engine judges"), because the caller's build of the solution says nothing about that project built on its
  own; the rule inputs, jb's arguments and its cache; the `NoWarn` lines; and `--gate`, `--all`, `--files`
  and `--configuration`, which combine as without it. After the caller's build the build in place finds
  every project up to date.

  A restore or a build in place of the solution's targets that fails says that the build the option relies
  on has not succeeded. It is `restore-failed` or `build-failed`, exit 2, at the first failure, and the
  message names running without the option, which lists the build's findings. Neither runs once more with
  the five properties of "Warnings stay warnings": no rebuild would list what they let pass. So nothing is
  compiled that the repository's own build refuses, and no `dotnet clean` follows. `WarningsBuildTests`
  builds such a solution with the SDK: after the failure its `bin` and `obj` hold no assembly, and its own
  build fails at the same warning as before.

  The report holds no result of the build engine. The header's first line carries the option, its build
  line has no counts, no `build succeeded` and no time of a rebuild, and the `time` line ends `then Rider`.
  The verdict comes from Rider's findings alone, and the last line says so. The run on RefTrace named
  above, in a worktree of it, printed:

  ```text
  ref warnings --gate --rider-only  RefTrace-wt-rider-only/RefTrace.slnx
    dotnet build       not run (--rider-only): this report has none of the build's warnings and errors  (SDK 11.0.101, pinned by global.json, Release, build in place succeeded)
    Rider inspections  0 errors, 0 warnings  (JetBrains Inspect Code 2026.3.1, jb 2026.3.1 pinned in dotnet-tools.json, 42.0 s)
    settings           Rider: .editorconfig and the team-shared .DotSettings layers, solution-wide analysis off; off: GlobalAll, GlobalPerProduct, SolutionPersonal, ProjectPersonal
    time               43.2 s in all: restore 0.3 s, build in place 0.8 s, then Rider

  PASS  no warnings or errors from Rider; the build was not run (--rider-only)
  ```

  A run with findings ends with a line such as
  `FAIL  0 errors, 2 warnings from Rider; the build was not run (--rider-only)`.
  Each finding is `Rider only`, and none carries the note that compares it with the build's findings
  (`the compiler does not report this here`, `the build does not show it`), since no rebuild gave any. The
  note on compiler errors that only Rider reports stays: the build in place succeeded, or there would be no
  report. In JSON `build.notRun` is `--rider-only`, and `build.succeeded`, `build.errors`, `build.warnings`
  and `seconds.build` are absent; `build.targets` names what was built in place. Without the option
  `notRun` is absent and the other four are present, as up to 0.23.2.

  The command does not read whether the solution treats warnings as errors, nor what the caller's build
  ran. The rebuild sets `EnforceCodeStyleInBuild=true`; a caller whose build leaves the code-style analyzers
  off, or leaves a warning a warning, gets no report of those findings with this option.

Every process that `warnings`, `outdated` and `cleanup` start runs in the solution's folder with
`DOTNET_CLI_UI_LANGUAGE=en`, so messages read the same on every machine, and without `DOTNET_ROLL_FORWARD`.
Fallout's command line starts a build with `DOTNET_ROLL_FORWARD=Major`, which every process below it inherits;
on a GitHub runner that also had the .NET 8 and 9 runtimes, jb 2026.3.1 then failed at startup with exit 134,
unable to load `System.Runtime` 10.0.0.0 (2026-12-11, in Paperless's gate). Since 0.19.0 an inherited value is
removed. `WarningsBuildTests` sets it and reads the variables of a process started for jb.

`warnings` exits 2 when an engine could not run: no SDK for the folder, no jb, a jb that fails or writes no
readable SARIF report, a restore or a build in place that fails also with warnings left as warnings, or with
`--rider-only` fails at all, a
`dotnet clean` that fails after such a build, a project MSBuild cannot evaluate, a build that fails
without a diagnostic, or one that ran without RefTrace's logger. Otherwise it exits 1 when a warning or an
error is listed, else 0. Its JSON `data` has `verdict` (`pass` or `fail`), the counts, `build` and `rider`
(versions, pins, settings), `notes`, and `findings` with `level`, `code`, `path` relative to the solution
folder, `line`, `message` (with its line breaks), `where`, `source` and `count`. Since 0.18.0 it also has
`seconds` (`total`, `restore`, `buildInPlace`, `build` and `rider`, wall time to a tenth of a second),
`projects` (the number of projects whose `NoWarn` counts: since 0.19.0 without the ones neither engine judged) and `noWarn`: one entry per hidden ID with `id`,
`projects` and `namedIn`. A project has its `path` and, when it hides the ID only for some of its target
frameworks, `frameworks`. Paths are relative to the solution folder, and `namedIn` is empty when no file
there names the ID. Since 0.24.0, a run with `--rider-only` has `notRun` in `build`, set to the option, and
no `succeeded`, `errors` and `warnings` there and no `build` in `seconds`.

`outdated` is the one version check: it asks for newer versions of everything a repository pins. It takes the
same input as `warnings` and runs in the solution's folder.

* **Packages.** `dotnet list <solution> package --outdated --format json`, which restores in place. One row
  per package and version step; the projects that resolve it are its places. Packages the SDK adds itself
  (`autoReferenced`) are left out. When `dotnet list package --outdated` returns a non-version answer (such as
  `"Not found at the sources"`) for a prerelease package without `--prerelease`, `outdated` looks that package
  up once with `dotnet package search <ID> --exact-match --prerelease --format json` so prerelease-only packages
  follow the same rule as tools and MSBuild SDKs. Remaining unresolvable package answers are grouped per package,
  version and answer across the projects that hit them. An error-level problem in the answer, such as a restore that failed inside
  the command, is a check that could not run; the answer still is valid JSON without projects, and would
  otherwise read as "nothing outdated". `is not a PackageReference project`, which every `.esproj` gets, is
  no failure, but a project with a `packages.config` gets it too, and those are named as not checked.
* **Pins.** What that command leaves out: the local tools that `dotnet tool list --local` resolves, the
  `msbuild-sdks` of the `global.json` the SDK uses (the first one up the folders, comments allowed), and the
  tools of a manifest that dotnet never reads. dotnet looks for `.config/dotnet-tools.json`, then
  `dotnet-tools.json`, in each folder up to the repository's root and stops at the first one that sets
  `isRoot`; a manifest with tools after that one is reported as `not read`. Each pin is looked up with
  `dotnet package search <ID> --exact-match --format json` on the sources NuGet uses in that folder. A pin
  that no source lists is a check that could not run.
* **The .NET SDK.** The `sdk.version` of `global.json` against Microsoft's release index
  (`https://builds.dotnet.microsoft.com/dotnet/release-metadata/releases-index.json`), which names the newest
  SDK of every channel: one row for the newest SDK of the pin's own channel, such as 11.0, and one for the
  newest SDK of a later channel. The step is `major`, `minor`, `feature band` (11.0.1xx to 11.0.2xx) or `patch`.
* **The one rule.** Versions order by NuGet's rules. A stable version is compared with stable releases and a
  prerelease with prereleases too, which is what `dotnet list package --outdated` does; `--prerelease` compares
  every version with prereleases. `ref versions` and, through it, `ref review` apply the same rule from the
  same code (`ReleaseCatalog`), so the three commands agree on what "newer" means. Until 0.16.0, `versions`
  and `review` selected a newer prerelease for a stable version as well; `--prerelease` gives that back.
* **MSTest.Sdk.** When `global.json` pins MSTest.Sdk, the outdated `MSTest.*` and `Microsoft.Testing.*` packages
  are left out of the rows and named in one line, because MSTest.Sdk sets their versions. The line says to
  raise MSTest.Sdk when it has a newer version, and that there is nothing to raise when it has none,
  or that MSTest.Sdk could not be looked up.
* **jb and Rider.** On macOS, Rider's version comes from `Rider.app` in `/Applications` or `~/Applications`.
  It is compared with the jb the repository pins and the jb installed globally (`dotnet tool list --global`).
  For a jb that is older, the report prints `dotnet tool update JetBrains.ReSharper.GlobalTools --version
  <Rider's version>`, with `--tool-manifest <manifest>` or `--global`, when a package source lists that version.
  A jb that is newer than Rider is named with the advice to update Rider in JetBrains Toolbox; that does not
  fail. Without Rider the report says so and compares nothing.
* **Without the network.** NuGet keeps answers of a package source for 30 minutes, so a run shortly after
  another one can still succeed. Otherwise every lookup fails, each check that could not run is named, and the
  report says that `outdated` needs the network (measured on 2026-12-10 with the network off for the process:
  `dotnet list package` exits 1 and prints `error: Unable to load the service index for source ...` in place of
  JSON; `dotnet package search` exits 0 and reports the same sentence as a problem of the source).

`outdated` exits 2 with an `error` when it cannot start: no SDK for the folder, or no solution. When one of its
checks could not run, it still prints the report with what the others found, with `verdict` `incomplete`, one
`not checked:` line per check and exit 2. Otherwise it exits 1 when something is listed (an outdated
version, a manifest dotnet never reads, a jb older than Rider), else 0. Its JSON `data` has `verdict` (`pass`,
`fail` or `incomplete`), `outdated` with `kind` (`package`, `tool`, `msbuild-sdk` or `sdk`), `id`, `current`,
`latest`, `step` and `places`, `unreadManifests`, `rider` (`version`, `app`, and `jb` with `scope`, `version`,
`manifest`, `relation` and the `update` arguments), `notes` and `problems`.

`cleanup` runs `jb cleanupcode <solution> --profile=<profile> --include=<files>` with the jb that the tool
manifest pins (`dotnet tool run jb`; without a pin the `jb` on `PATH`, with a note), `--no-updates`, the SDK
version dotnet selected and the settings layers of `warnings`. `--include` takes the named files relative to
the solution's folder; jb builds the solution before it cleans up, which is its default and lets it resolve
the names its style rules depend on. The files are given relative to the current folder, the solution's folder, or absolute; a directory, a file
outside the solution's folder, a solution among the files, or a project in place of the solution is refused.
Before and after jb runs, `git status --porcelain` lists the changed and new files below the solution's
folder, and each is hashed: a file that is not among the named ones and whose content differs afterwards is
reported under `otherChanges`, and the exit code is 1. Folders named `bin` and `obj` do not count. Outside a
Git working tree the report says that other files were not watched. `cleanup` exits 2 when jb could not run
(`cleanup-failed`, `tool-unavailable`). Its JSON `data` has `verdict`, `tool`, `origin`, `manifest`,
`pinnedVersion`, `profile`, `files` with `path` and `changed`, `watchedOtherFiles`, `otherChanges` and `notes`.

`suppressions` lists the suppressions a repository writes and measures what each silences. It takes the same
input as `warnings`. Evidence for each step, measured with SDK 11.0.101 and jb 2026.3.1 on 2026-12-11:

* **Inventory.** The C# files below the solution's folder are read by a lexer that tells comments, directives,
  strings (regular, verbatim, interpolated with holes, raw) and characters apart from code
  (`CSharpText`); it parses no C#. `#pragma warning disable` names each ID once, a bare number as the
  compiler's (`612` is `CS0612`), and lasts until a later `#pragma warning` names the ID or all IDs. Attributes
  named `SuppressMessage` or `UnconditionalSuppressMessage`, with or without `Attribute` and a namespace, cover
  their declaration up to its closing brace or `;`; one on a type also covers the type's other `partial` parts,
  and an assembly or module attribute covers what its `Target` names (members are not told apart within a
  type). `// ReSharper disable once` covers the next statement or declaration header, up to the first `;`,
  `{` or `}` outside parentheses; `// ReSharper disable` a region up to a restore of the ID or of `All`. `NoWarn`
  entries come from the MSBuild files of the solution's folder and the `Directory.*` files above it up to the
  Git repository's folder, at the line of their element. An ID that `NoWarn` takes from another property of these files, as in
  `<NoWarn>$(NoWarn);$(SharedNoWarn)</NoWarn>`, stands at the line of that property, where that brings it into the `NoWarn` of
  a project. Rule keys come from the repository's `.editorconfig`
  and `.globalconfig` files: `dotnet_diagnostic.<ID>.severity` and `resharper_<inspection>_highlighting`, when
  they set a severity lower than a global rule file (`is_global = true`) that reaches the build from outside the
  solution's folder does (`none` < `silent`/`hint` < `suggestion` < `warning` < `error`; where two such files set
  a key, the higher `global_level` wins). An `.editorconfig` above the solution, such as one in the home folder,
  is the machine's and no part of the set. The keys of the repository's own `.editorconfig` and `.globalconfig` files between
  the solution's folder and the top of the repository are not listed, and a note names those that the build follows: an
  `.editorconfig` is not among them when each compiled file below it has a nearer one with `root = true`. A global one counts
  as a file of the set; one with a name of its own, such as `rules.globalconfig`, is missing in the note.
  A comment after a value (`none # reason`) is no part of the value. Where the set does not decide a key, `dotnet_diagnostic.<ID>.severity` counts when it is lower than the
  rule's default level in the compiler's log and that default is a warning or an error. The log lists a rule
  of the compiler's own only where it found something; without, each `CS` number counts as a warning, but for the six that Roslyn 5.12.0 hides or only
  suggests (`CS8019`, `CS8020`, `CS8040`, `CS8933`, `CS9236`, `CS9337`); any other key whose default no log gives counts when it turns its rule off (`none`, `silent`, `do_not_show`, `hint`). The keys for many rules
  (`dotnet_analyzer_diagnostic.severity`, `.category-<category>.severity`), a code-style option's `:<severity>` and
  `generated_code = true` count by the same rule and are not measured. A global rule file of the repository
  (`is_global = true`) is a rule set of its own: its keys count only where the shared set decides them higher and
  the file's `global_level` is not lower than the set's. The repository's own rule files are its
  `.editorconfig` and `*.globalconfig` files and the ones in the solution's folder that the build read. `NoWarn`
  and `MSBuildWarningsAsMessages` properties and an item's `NoWarn` (attribute or element, as on a
  `PackageReference`) count too; the last two are not measured, because MSBuild and NuGet apply them before any
  build RefTrace runs reports. An attribute counts under a `using X = ...SuppressMessageAttribute;` alias, also a
  `global using` in another file. A file named `accepted-warnings.json` holds an object whose `accepted` array has entries
  with `code` and optionally `package`, `version`, `assembly` and `reason`, nami's format for lines a gate
  accepts (PRD R13).
* **The measuring build.** First `dotnet build` in place, as the repository builds, because a build can read the
  solution's own outputs: dotcov embeds a DLL from another project's `bin/Debug` folder, and a build into another
  folder failed with CS1566 without them. Its result is no measurement. Then `dotnet build --no-incremental`
  with `EnforceCodeStyleInBuild`, without `NuGetAudit`, with the five properties of "Warnings stay warnings",
  RefTrace's logger, `ArtifactsPath` pointed at a folder of its own, and `CustomAfterMicrosoftCSharpTargets`
  pointed at a file that `Microsoft.CSharp.CurrentVersion.targets` imports after the project's own files. That
  file gives each compilation an `ErrorLog` of its own (`<guid>.sarif,version=2.1`, the GUID from a property
  function, so each project and target framework writes its own), keeps the project's `NoWarn` and empties it
  down to `CS1701;CS1702;IL2121`, and after `CoreCompile` writes the project, the target framework, the kept
  `NoWarn`, the assets file, the compiled files, the rule files and whether the trim, AOT or single-file
  analyzer ran. In the SARIF log the compiler (5.12.0-1.26569.104) writes each diagnostic that a `#pragma` or an
  attribute silences, with `"suppressions": [{"kind": "inSource", "properties": {"suppressionType": "Pragma
  Directive"}}]` or `"SuppressMessageAttribute"` and the attribute's `justification`;
  `[UnconditionalSuppressMessage]` appears as `SuppressMessageAttribute`. A diagnostic that `NoWarn` or a rule
  key set to `none` silences is not in the log at all, which is why the build empties `NoWarn`. With it emptied,
  the warnings that `NoWarn` silenced are reported as warnings, and the logger has the ones MSBuild and NuGet raise.
  IDs that MSBuild and the SDK raise before the build can empty `NoWarn` (MSB, NETSDK) are not measured:
  `Microsoft.Common.CurrentVersion.targets` copies `NoWarn` into `MSBuildWarningsAsMessages` before the file is
  imported; nor are NuGet's audit IDs matching the `NU190` prefix (`NU1900`–`NU1909`, including `NU1900`–`NU1904`),
  because the build runs without `NuGetAudit`. A
  `NoWarn` entry whose ID no project of the build has in its `NoWarn` (a `Condition` that does not hold, a
  project the solution does not build, a file only a package's consumers import) is not measured: it silences
  nothing here and can silence something elsewhere. Emptying `NoWarn` fails the build where a rule file
  sets one of its IDs to `error`, since the compiler applies `NoWarn` first; the build then runs once more with
  `NoWarn` as it is, and the `NoWarn` entries are not measured. IDE0079 (unnecessary suppression) reported nothing in a command-line build at severity `warning`,
  so it is no source.
* **Attribution.** A finding goes to the `NoWarn` entries that name its ID, when its project's kept `NoWarn` has
  the ID: `NoWarn` keeps the ID from the compiler before a `#pragma` or an attribute is read. That holds for a finding outside the
  solution's folder too, in code that a source generator wrote or in a linked file: it counts for the project. Otherwise the
  compiler's `suppressionType` decides: the last `#pragma` before the line that disables the ID, or the
  attributes that cover the place, those with the `Justification` the compiler names when any has it. Where
  several attributes cover it, each is credited, so that no attribute is called dead for a finding it may have
  silenced. A finding counts once across target frameworks. Only warnings and errors count. A finding that the
  compiler names as suppressed and that no suppression read here covers is named in a note, and the suppressions
  of its form and ID (in its file, for a `#pragma`) are then not measured rather than dead. So is a `#pragma`
  inside an `#if` region that silences nothing, which another configuration or target framework can compile
  otherwise, an IL suppression where no build of its file ran the analyzer that reports its ID (IL2xxx the trim
  analyzer, IL3000 to IL3049 the single-file one, other IL3xxx the AOT one), and a
  `[SuppressMessage("ReSharper", ...)]` or another attribute whose check ID is no diagnostic ID, which no build
  reports. These rules came from a review of the first version on 2026-12-11, which found inputs that made
  needed suppressions look dead.
* **Fail closed** (owner, 2026-12-11). Every suppression counts, also in generated code (marked in the output) and
  in files that no build of the solution compiles. What the run did not execute is not measured, never dead, and
  fails unless annotated: a file no build compiles; a `NoWarn` whose ID no project of the build has in `NoWarn`;
  an ID that no compilation's log lists among the rules of the analyzers that ran (the compiler writes every
  descriptor of every analyzer it ran into `runs[].tool.driver.rules`, `AddAnalyzerDescriptorsAndExecutionTime` in
  Roslyn's `SarifV2ErrorLogger`), which covers an analyzer whose rules are all off, one no project references and
  IDs that only a later step such as a publish raises; and a suppression that silences nothing and reaches `#if`
  code: its own region or declaration, the other parts of its type, or for `NoWarn`, rule keys and assembly
  attributes any file its compilations compiled. A warning that the compiler's log names as suppressed (`Pragma
  Directive`, `SuppressMessageAttribute` or no type) and that no suppression read here covers becomes a row of
  form `unmatched` at the warning's place, class `fixable`. One that a `DiagnosticSuppressor` silenced (its
  `suppressionType` starts with `DiagnosticSuppressor`) comes from an analyzer package, not from a file of the
  repository; a note counts it by suppressor ID, and it does not fail.
* **`--measure`.** jb 2026.3.1 reported neither the findings a ReSharper comment silences nor
  `RedundantDisableWarningComment` for a comment that silences nothing, also with `--swea` and
  `--severity=INFO`, and its SARIF has no `suppressions` (checked again on jb 2026.3.2 on 2026-12-18: still no
  `RedundantDisableWarningComment`). So `--measure` copies the solution's folder (the
  files `git ls-files --cached --others --exclude-standard` lists there, else the folder without build output)
  and the files that the folders above it hand down by name (`Directory.Build.props` and the like,
  `.editorconfig`, `global.json`, `NuGet.config`, tool manifests) into the system's temporary folder, one short
  folder per level above the solution's that holds such a file, because Windows starts no process in a working
  folder longer than 260 characters (a copy below the cache folder reached 274 on GitHub's Windows runner). A file
  it cannot copy ends the run with exit 2. It comments out each ReSharper comment and each lowered rule key line
  for line, and changes no other byte: it decodes the file as the inventory read it (a byte-order mark, else
  UTF-8), writes it back only when that decoding gives back the file's bytes exactly, replaces the comment where
  the lexer found it (`//`), not text in a string on the same line, and puts `# ` in front of a key's line. A
  suppression it leaves in place, as in a file that is not UTF-8, is not measured. It builds the copy in place with the same file and runs `jb inspectcode
  --no-build --no-swea --severity=WARNING` with the settings layers of `warnings`. A Rider inspection's
  finding at a line that a comment for its ID, or for `All`, covered is what that comment silenced; a finding of
  the copy's build or of jb under a lowered ID, in a file the key's section applies to, is what that key silenced. Only
  Rider's own inspections count for a comment: the compiler does not read it, and with `// ReSharper disable
  All` jb still reported CA1822 and `UnusedVariable.Compiler` (its copy of CS0168) inside the region. jb kept
  honouring `// ReSharper disable once RedundantCast` with `// text` or ` - text` after the ID. When the copy's
  build does not read one of the shared rule set's files, because a path outside the copied files names it,
  the keys are not measured. On dotcov at `ec6c07f` it found that 35 of its 36 `disable once` comments
  silence nothing and one silences `UnusedMethodReturnValue.Local`, as a hand measurement had found, in 49 s.
* **Annotations and triggers.** `Annotation` reads the grammar of the README's section: `unavoidable until
  <trigger> [or <trigger>]...: <reason>`, `refactor until <issue or pull request URL>: <change>` or `fixture:
  <what the tests read>`, keywords in any case, at the start of the comment or of one of its lines and running on to its end. The triggers end at
  the first colon that a space or the end follows, so the colon of `https://` belongs to a trigger. A version
  trigger compares, by NuGet's rules (`ReleaseCatalog.Compare`), the selected SDK for `sdk`, else the local tool
  whose package ID or command it names, else the lowest version that the assets files of the suppression's own
  projects selected: the projects that compile its file, the project whose file holds its `NoWarn`, or every
  project for the other forms. A name that none of them has meets the trigger, so a trigger cannot wait for a
  package that the code it silences does not use. `no <framework>` is met when no compilation of the file, or
  for a project-level suppression of the solution, targeted it. An issue or pull request is closed when GitHub's
  REST API says `"state": "closed"` or YouTrack's API gives `resolved`, and missing when YouTrack, or GitHub asked
  with a token, answers 404. GitHub also answers 404 for an issue of a private repository that the request may not
  read, so without a token a 404 is no answer (`failed`). The first non-empty of `GITHUB_TOKEN` and `GH_TOKEN` is
  sent to GitHub. Each address is asked once in a run: GitHub answers 60 requests an hour without a token.
* **Annotations are checked, not only found.** The owner's review of the first version (2026-12-11) named the
  gap: under a gate that must turn green, an agent can write the reason that makes its own suppression pass. So
  a `refactor` names the issue or pull request that tracks its change, `refactor` without one is no annotation,
  a version trigger is compared with the version that the suppression's own projects resolve, and `--online`
  asks about every issue and pull request an annotation names: a closed one meets its trigger, so the
  suppression is `ready`, and one that the tracker does not know (`missing`) makes the annotation none. The gate
  stays offline by default, as `warnings` does; a note counts the issues it did not ask about.
* **A fixture is kept for good** (0.23.2, 2026-12-13). RefTrace's own `ref suppressions` listed a `#pragma` around
  the message-less `[Obsolete]` of `tests/RefTrace.LanguageFixture/Stability.cs` as `fixable` after 0.23.1: the
  tests read that construct, so no event ever removes the suppression, and neither `unavoidable` nor `refactor`
  could say so. `fixture: <reason>` takes a reason and no trigger (`fixture until ...` is no annotation) and makes
  the class `fixture`, which does not fail. A fixture that silences nothing is still `dead`. RefTrace checks no
  more than the grammar: whether the construct is test input is the reviewer's call, and a new or changed one is
  listed first as `new`.
* **New since the default branch.** In a Git repository, `SuppressionBaseline` asks Git for the default branch
  (the target of `origin/HEAD`, else the first of `origin/main`, `origin/master`, `main` and `master`), the merge
  base of `HEAD` with it, the files that differ from the merge base with rename detection, and the files Git does
  not track yet anywhere in the repository. For each such file that holds a suppression today, it reads the file
  at the merge base, under its old name for a renamed one, with the same readers. A suppression counts by its form,
  file and ID, and for a rule key its section, for an accepted line its package and version: adding an ID to a `#pragma` line
  makes only that ID new, and a moved file brings its suppressions along. An ID that a `NoWarn` newly takes from a property that
  was there before is not marked. Where there are more of one than at the
  merge base, the ones on lines that `git diff -U0` shows as added are `added`; one whose annotation is new or
  changed is `reason`. New ones are listed first and marked `new`; they fail only by their class. The Git settings
  that change paths or diff headers (`diff.relative`, `diff.noprefix`, `diff.mnemonicPrefix`) are set to their
  default (`false`), and `core.quotePath` is explicitly set to `false` (disabling Git's default `true` octal quoting
  of non-ASCII paths) for these calls. Without Git, without a default branch or without a merge base, as in a shallow clone
  that `actions/checkout` makes by default, the header says that nothing was compared, and the rest of the report
  is as it would be.
* **Scope.** For a `fixable`, `refactor`, `unavoidable` or `fixture` suppression that silences something, `SuppressionScope`
  compares how far it reaches with what it silences. Reach: a `#pragma` or a ReSharper region with an end, a
  `disable once`, an attribute on a declaration and an assembly attribute with a `Target` reach one place; a
  `#pragma` or region that nothing ends reaches the rest of its file; a rule key in a section that names one path
  (with a slash, without a wildcard) reaches that file, and one whose section has no slash every file of that name;
  `NoWarn`, a global rule file, a section with a wildcard and an assembly attribute without a `Target` reach more. Need: findings on one line need one place, findings in one file one
  file, findings in several files a section for each file or the shared rule set, and a finding outside the C#
  files (a project file, a package's assembly, NuGet) the project. When the reach is wider, `narrower` names the
  form to write: `#pragma warning disable` and `restore` around the line, a `restore` after it for a `#pragma`
  that nothing ends, `// ReSharper disable once` for Rider's inspections, or a section of the `.editorconfig` in
  the solution's folder, with the path from there, and `dotnet_diagnostic.<ID>.severity = none` or
  `resharper_<inspection>_highlighting = none`.

`suppressions` exits 2 with an `error` when the solution's measuring build fails (`build-failed`), when jb
fails in the copy, or for `--measure --gate` without jb pinned in a tool manifest. With `--online`, an issue
that could not be checked makes the verdict `incomplete` and the exit code 2, with the rest of the report.
Otherwise it exits 1 when a suppression fails, else 0. Its `dotnet build` header line uses the same SDK roll-forward format as `warnings` (`SDK <selected> (<global.json> pins <pinned>)`). Its JSON `data` has `verdict` (`pass`, `fail` or
`incomplete`), `gate`, `measured`, `online`, `sdkVersion`, `globalJson`, `pinnedSdkVersion`, `configuration`, `riderTool`,
`notes`, `base` (`ref` and `commit` of the merge base the new ones were found against) or `baseProblem` (why
there is none), `counts` (one per category and `new`), `seconds` (`total`, `build`, and with `--measure` `copy`
and `rider`) and `suppressions`. Each has `category`, `form` (`pragma`, `attribute`, `resharper`, `nowarn`,
`msbuild`, `editorconfig`, `accepted` or `unmatched`), `path`, `line`, `id`, `text`, `fails`, and where they
apply `generated`, `silences` and `silenced` (`code`, `path`, `line`, `level`, `message`, `engine`),
`unmeasured` (why it was not measured), `kind` (`unavoidable`, `refactor` or `fixture`) and `reason` of its annotation, `triggers` (`text`, `kind`,
`state` of `met`, `not-met`, `unchecked`, `missing` or `failed`, and `detail`), `problem`, which says why the
text next to it is no annotation, `scope` (`place`, `file`, `files` or `project`) and `narrower`, and `new`
(`added` or `reason`).

`unused` inspects existing restore (`project.assets.json`) and build outputs across a `.slnx`, `.sln`, project, or
folder without loading target assemblies or using Roslyn; `--build` runs `dotnet build` first, `-c` selects the
configuration, and `-f` restricts inspection to one target framework.

* **Provenance.** MSBuild evaluation (`-getProperty` / `-getItem` for `PackageReference`, `GlobalPackageReference`,
  `PackageVersion`, `ProjectReference`, `Compile`, and `Using`) distinguishes project-declared references,
  shared repository `.props`/`.targets` references, and SDK-injected references (including `MSTest.Sdk`'s
  `Sdk="MSTest"` items, which do not set `IsImplicitlyDefined`, and external `DefiningProjectFullPath` files).
  NuGet placeholder entries (`_._`) are filtered out of compile, analyzer, build, and runtime asset lists.
* **Code and `[Conditional]` attribute usage.** Each compiled output assembly is inspected with `PEReader`/
  `MetadataReader` (`AssemblyUsageInspector`) and `LayersInspector` for static `AssemblyRef`s, assembly/module
  custom attributes, type forwarders, and type/IL edges. A package also counts as used when a compiled assembly
  references a transitive sub-package that the package exclusively provides, shares its package-family prefix, or
  wraps as a metapackage. For compile-time-stripped `[Conditional]` attribute packages (such as
  `JetBrains.Annotations`), RefTrace inspects the package's compile DLL metadata for public `Attribute` types
  carrying `[System.Diagnostics.ConditionalAttribute]` and verifies namespace-qualified or imported attribute
  applications in the project's compiled C# files with `CSharpText` (ignoring comments, strings, unused `using`s,
  indexers, and same-name attributes from unrelated namespaces).
* **Honest non-IL classifications.** Before reporting a package unused, RefTrace classifies active Roslyn
  analyzers (`analyzer`, reading both target `analyzers` and `libraries[].files` when `RestoreEnableAnalyzerAssets`
  is off), functional `build/` / `buildTransitive/` / `buildMultiTargeting/` props and targets (`build-assets`,
  ignoring empty or `NETStandardCompatError_*`-only TFM warning shells), `GeneratePathProperty="true"`,
  `contentFiles/` (`content-files`), native/compile-less runtime providers (`runtime-only`), explicit non-CPM
  transitive version pins (`transitive-pin`), and non-private dependencies of explicitly packable projects
  (`packable-dependency`, checking explicit `<IsPackable>true</IsPackable>` or `<GeneratePackageOnBuild>true</GeneratePackageOnBuild>`
  rather than `Microsoft.NET.Sdk`'s default). When an assembly contains static dynamic-loading calls
  (`ReflectionInspector`), unused findings include a `dynamicLoadingNote` caveat.
* **Four finding classes.**
  1. `unused-package` and `unused-cpm-version`: dead project or shared-props `<PackageReference>` /
     `<GlobalPackageReference>` (including direct references already pinned by `CentralPackageTransitivePinningEnabled`),
     and `<PackageVersion>` entries in repo `Directory.Packages.props` files referenced by zero projects (respecting
     active transitive pins under `CentralPackageTransitivePinningEnabled=true` and scanning unlisted `.csproj` files
     under the CPM folder).
  2. `over-scoped-package`: shared repo `.props` `<PackageReference>` injected into `N >= 2` projects where
     `0 < K < N` use it (`GlobalPackageReference` is treated as repo-wide when active).
  3. `fan-out-bloat`: non-`PrivateAssets="all"` `<PackageReference>` in a non-packable library (`K >= 2` direct
     downstream projects with `ReferenceOutputAssembly != false`) whose referencing library types and callers in
     `LayersInspector` are reached by only 1 of `K` downstream projects (and by no other assembly on a path that
     bypasses that sole consumer), with exact leaked transitive packages and `GraphQueries.Explain` `why` paths.
  4. `sdk-profile-bloat` and `transitive-bloat`: separates `sdkInjected` packages, flags
     `<TestingExtensionsProfile>AllMicrosoft</TestingExtensionsProfile>` as failing, and reports transitive
     bloat — telemetry (`Microsoft.ApplicationInsights*`, `Microsoft.Testing.Extensions.Telemetry`), Fakes
     (`Microsoft.QualityTools.Testing.Fakes`, `Microsoft.Testing.Extensions.Fakes`), OS-specific transitive
     packages (`System.Windows.*`, `System.Security.Permissions`, etc.) in platform-neutral targets, and
     older-TFM transitive assets (e.g. `net8.0` in `net11.0`) — as advisory (`fails: false`) with exact `why`
     chains (collapsed to one summary line in default text; `--json` keeps every finding; use
     `ref check --forbid-package` to fail on a specific package). `<PrunePackageReference>` is recommended only
     for `Microsoft.Testing.Extensions.Telemetry`.

`unused` exits 2 with `restore-required`, `unsupported-project` (`packages.config`), `build-required`, `evaluation-failed`, `build-failed`, or
`mismatched-assets` when required artifacts are missing or unreadable. It also exits 2, with
`unreadable-source`, instead of calling a package unused when only the source could show its use, because the
compiler strips its `[Conditional]` attributes, and a source file could not be read. Otherwise it exits 1 when any finding has
`fails: true`, else 0. Its JSON `data` has `solution`, `root`, `verdict` (`pass` or `fail`), `gate`,
`configuration`, `framework`, `projectsInspected`, `counts`, `findings`, `classified`, `sdkInjected`, and `notes`.

Exit codes:

| Code | Meaning |
| --- | --- |
| 0 | Successful inspection, dependency path found, policy passed, no warning or error from `warnings`, nothing listed by `outdated`, a `cleanup` during which no other file changed, no suppression that fails, or no failing dependency finding from `unused` |
| 1 | Forbidden dependency found, no path to the requested dependency, reflection findings with `--fail-on-findings`, `layers` boundary violations or cycles under `--cycles`, `effects` that `--pure` or `--forbid` forbids (with `--since`, gained ones), `shapes` hazards matching `--fail-on`, a warning or an error from `warnings`, something listed by `outdated`, another file changed while `cleanup` ran, a suppression that fails, or a failing dependency finding from `unused` |
| 2 | Invalid input, unsupported artifact, failed restore, missing build output (`build-required`), ambiguous target, inconclusive policy, a project that `check` could not read, or that `why` could not read when no other has the dependency, an engine of `warnings`, `cleanup`, `suppressions` or `unused` that could not run, or a check of `outdated` or an issue of `suppressions --online` that could not be checked |

For `runtime`, exit 0 additionally requires completed CLR rundown with no reported lost
events and at least one assembly identity. Partial observations are returned with exit 2.
For `aot publish`, exit 0 means the requested publish succeeded, exit 1 means it failed,
and exit 2 means cancellation, timeout or incomplete evidence. Successful static inspection
does not establish AOT compatibility.

## Evidence and limits

* **Assets graphs:** `NuGet.ProjectModel` reads `project.assets.json` formats 3 and 4.
  Nodes preserve resolved versions and selected compile/runtime assets; edges preserve
  requested version constraints. Graphs are scoped to one restored target. The file is a
  snapshot of a restore: RefTrace does not prove that it matches today's project files.
* **Analyzer assets:** NuGet 8.0 (SDK 11.0.100) records a package's analyzer assets in
  each target only when the project sets `RestoreEnableAnalyzerAssets` to `true`. RefTrace
  then lists them per node (`analyzerAssets`) and sets `analyzerAssetsRecorded`. Without the
  property the field is absent and `--assets` says the assets were not recorded; an empty
  list would wrongly claim that a package has no analyzers. Restore records every
  `analyzers/dotnet/roslyn*/` folder of the project's language (Meziantou.Analyzer 3.0.317:
  `roslyn4.8` through `roslyn5.9`). Which folder the compiler loads is decided later by the
  SDK build and is not in the assets file. SDK 11.0.100 recorded them for a `net10.0` target
  as well when the project multi-targeted `net10.0;net11.0`.
* **Package API:** `ref api` asks the source's service index for its registration resource and reads the
  package's version list from it, including each version's `listed` flag, publish date and package URL.
  Without a version it selects the newest listed stable release in NuGet's version order; an explicit version
  is taken even when it is unlisted, and the report says so. The source is read over HTTPS only. The package
  bytes are not verified against a signature; the report carries their SHA-256 and the URL they came from.
  From the package it reads one framework folder: the one named with `--framework`, otherwise the newest
  platform-neutral .NET, then .NET Standard, then .NET Framework. For each DLL name it reads the reference
  assembly under `ref/` when there is one, otherwise the DLL under `lib/`. It adds an assembly that a
  `.targets` or `.props` file in `build/<framework>/` or `buildTransitive/<framework>/` references with a
  `<Reference>` item and a `HintPath`, taking the copy beside that file; a condition in the file can select
  another copy, which only an MSBuild evaluation of the consuming project can tell. In JSON, `published` and
  `listed` are omitted for a local `.nupkg` (`published` also when the source gives no date), and
  `referencedBy` names the build file that brings an assembly (omitted for `lib/` and `ref/`). Task assemblies
  (`<UsingTask>`), satellite assemblies, `runtimes/`, `tools/` and `analyzers/` are not read, and a native DLL
  is skipped. The API is what the metadata declares as
  public or protected; it says nothing about behavior. `[Experimental]` and `[Obsolete]` are read from the
  type or member they stand on: the listing prints `[experimental <diagnostic ID>]` and `[obsolete: <message>]`
  (`[obsolete error: ...]` when a use is an error) in front, and repeats a type's marker on its members and
  nested types. The `[Obsolete]` that the compiler adds together with `[CompilerFeatureRequired]`, for ref
  structs and required members, is left out. Other attributes are not shown. `--since` matches types by name across the assemblies of
  a version and members by their whole signature, so a changed signature is one removed and one added line; the `in` or `out` of a type parameter belongs to the type's line,
  and a type that moved to another assembly of the same package is no change. One that the
  newer assembly forwards to another assembly is `moved` (with `movedTo`) and not `removed`: code that uses it still finds
  it. Its members are not compared. In the JSON of `api`, and of `assembly` with `--type`, `forwards` lists the
  matching types that an assembly forwards, with the assembly each is in. When `--type` matches nothing but forwarded
  types, both commands end with exit 2 and name the first one and its assembly. Two versions are compared in the
  framework folder each of them selects; pass `--framework` to compare the same folder on both sides.
* **Packages in `ref diff`:** `ref diff Serilog 4.3.0 4.4.2` downloads both versions from `--source`, and without the
  second version it takes the newest listed stable one. Of `lib/` and `ref/` one framework folder is compared: the
  newest that both packages have, or the one of `--framework`. When they share none, a note says which two were taken.
  An assembly that lies in both is taken from `lib/`, because one in `ref/` has no method bodies. Every other DLL or EXE
  of the package (`analyzers/`, `tools/`, build tasks) is compared with the one at the same path, so an analyzer that
  lies in the folders of three Roslyn versions is compared three times. Native DLLs and satellite assemblies are
  compared by the hash of the file, as every file of the package is. Of the `.nuspec` the ID, the version, the
  description, the tags and the dependencies are compared, and any other change in it shows as another hash.
* **Effects in `ref diff`:** The text names an effect only for a method that is new, gone or changed itself, and counts
  the others: members that the compiler wrote, such as the setter of an auto-property, and methods that did not change
  themselves, because the effect came through a method they call or a field that changed. `effectChanges` in the JSON has all of them, and so has the text when method bodies are not compared.
* **Directories in `ref diff`:** Two version directories of the NuGet cache (`~/.nuget/packages/serilog/4.3.0`) are compared as packages. Else each managed
  DLL and EXE that both directories have at the same path is compared, except satellite assemblies. `git diff
  --no-index` then compares both directories as a whole, so its part also lists files that only one of them has and
  native DLLs. The compared assemblies are left out of it. So are the `.pdb` and the documentation (`<doc>`) `.xml` of the
  same name beside an assembly that differs, which every build writes anew; a note says how many. A directory can be given as a link (`current -> v2`). In it, links to files are
  followed and links to directories aren't. An assembly that can't be read is named in a note.
* **`--type` in `ref diff`:** Only the matching types are compared, and the layers, which are about namespaces, are left
  out.
* **Method bodies in `ref diff`:** A method is changed when its compiled body does something else, and a rebuild of the
  same source changes nothing. `MethodBodies.cs` writes each body as text: names and values in place of tokens, the long
  form of each opcode, jumps as distances, local variables in the order of their first use. A lambda, a local function,
  the state machine of an async method or iterator and what an iterator does in a `finally` block belong to the method
  they are written in, because their own names hold ordinals that any member above can shift. So a renamed local
  variable, a comment, members in another order, another folder or another version give no difference, and a changed
  `const` names every method that uses it. A renamed range variable of a query (`let`, a second `from`) does count, and
  so does a renamed property of an anonymous object that never leaves its method: compiled, both look like a property
  whose name ends up in JSON. `override` that became `new virtual`, `[SkipLocalsInit]` and another calling convention of
  a function pointer count as well. The line and the path that the compiler fills in for `[CallerLineNumber]` and
  `[CallerFilePath]` don't count when the called method lies in the same assembly. The attribute of a method in another
  assembly can't be seen from here, so there a moved line and another folder do count. A member that is
  `[CompilerGenerated]` in both builds is not listed: a record with one more field shows its two constructors, not its
  `Equals`. A changed method of a type with `[GeneratedCode]` is counted in a note, and the effects of such a type are
  left out. Of the same source, only 1 to 10 % of the bodies are equal between Debug and Release (three projects,
  2026-12-31), and a reference assembly has none. Changed bodies are then not listed, `methodBodyDiffStatus` is
  `not-compared`, and a note says why. Of a reference assembly the effects, shapes and layers are left out as well. An async method that one build compiles to a state machine and the other with
  `runtime-async=on` is counted in a note as well. Another version of the compiler can write other IL for the same
  source, and the report can't tell. Checked on 2026-12-31 on three pairs of `ANcpLua.Ward` packages (1.0.1 to 1.0.4):
  the 18 types it named are those of the 18 files that git shows as changed.
* **Attributes in `ref diff`:** `attributeChanges` says which attribute the assembly, the module, a type, a member, a
  parameter or a type parameter lost, gained or has with another value, for what both builds hold: a removed
  `[Authorize]` changes no method body. `[MethodImpl]`, `[StructLayout]`, `[FieldOffset]`, `[MarshalAs]` and
  `[Serializable]` are read from the flags and tables that the compiler makes of them. Attributes that stand for a
  keyword or tell of the compiler's own work (`[Nullable]`, `[IsReadOnly]`, `[AsyncStateMachine]`, `[Debugger…]`,
  `[GeneratedCode]`) are left out, and one that RefTrace doesn't know is shown. The version, the framework and Debug or
  Release stand at the head of the report, and the file version is left out. The informational version stands in the
  JSON report. The order of attributes and of named arguments, the place in the source that `[TestMethod]` and `[Fact]`
  take as a path and a line, and the version in the assembly name of a `typeof` don't count. An enum from another
  assembly shows its number, and when it isn't an `int` the attribute shows its bytes. With `--type` the attributes of
  the assembly and the module are left out.
* **Types, constants and embedded files in `ref diff`:** `typeChanges` says of each type that isn't public or protected
  which base class and interfaces it has now, and whether it is new or gone (`type`), and of each constant that isn't
  either which value it has (`constant`): an enum that is only parsed or written as text is in no method body. The
  public and protected ones stand in `apiChanges`. For a struct with sequential, explicit or extended layout, public or
  not, it also says when its fields are others or stand in another order (`struct`), which is what a native call sees. `resourceChanges` names
  each embedded file that is new, gone or has another content, with its size and the start of its SHA-256; with `--type`
  it is empty. Of a `.resources` file that both builds have it names the entries, such as a text of a `.resx` before and
  after, or the XAML of a window in `App.g.resources`. One whose entries ask for a reader of another assembly, as images
  in WinForms do, is compared as a whole. When nothing differs but the bytes, as after a rebuild with another version,
  the text ends with `No differences found, only other bytes.`
* **Missing nodes:** NuGet may retain a dependency constraint for a library excluded from
  a consuming project's target. Such nodes are marked `unresolved`, never silently presented
  as resolved packages. A policy matching one is inconclusive (exit 2). Unmatched unresolved
  nodes remain visible in policy JSON. Missing direct declarations make policy checks
  inconclusive because the root graph cannot be established completely.
* **Assembly manifests:** `PEReader` and `MetadataReader` read identity, MVID, framework,
  file/informational versions, assembly-level metadata keys, reference-assembly markers,
  debug-directory entry kinds and static assembly references. A CodeView entry is debug
  evidence, not a Native AOT verdict. Attribute matching includes namespace and assembly scope.
  Public/protected declared signatures are available with `--type`. Each member includes
  kind, accessibility, static status, value/return type, parameter names/types/ref-kinds,
  optional/default constants, generic constraints, visible accessors and a readable
  `signature`. Types include kind, base type, interfaces, generic constraints and the `variance` of a type parameter.
  Parameter `passing` describes the outer parameter as `value`, `ref`, `out`, `in`, or
  `ref readonly`. A function pointer passed by value can itself return a reference. The
  report preserves that distinction and the recorded custom modifiers. For interop
  parameters with only direction flags, `passing` reflects those flags. For example,
  `[In] ref` is reported as `in`. Character defaults and constants use escaped literal syntax.
  Constructors, fields and events are included; property/event accessors are not repeated
  as methods. This is metadata evidence, not a binary/source compatibility verdict.
  Inherited members, nullable annotations and other custom-attribute semantics are not
  expanded. Names use metadata generic arity; type names do not encode assembly scope.
* **C# 15 and .NET 11 metadata:** checked against assemblies compiled by SDK 11.0.100
  (`tests/RefTrace.LanguageFixture`).
  * Types carry `modifiers` (`abstract`, `sealed`, `static`, `closed`, `readonly`, `ref`) and
    `layout` (`auto`, `sequential`, `explicit`, or `extended CStruct`/`extended CUnion`).
  * A `closed` class is abstract in metadata and carries `IsClosedTypeAttribute`, whose
    `DerivedTypes` lists the direct subtypes; RefTrace reports them as `closedDerivedTypes`.
    Closure is not transitive, and metadata records nothing on the subtypes themselves.
  * A type with `UnionAttribute` reports its case types in `unionCases`. For a nested
    `IUnionMembers` provider, RefTrace reads the case type from each declared public, nongeneric
    static `Create` method that takes one parameter by value or `in` and returns the enclosing
    union by value. The return type must identify the same type definition with its original generic arguments in order.
    Without a provider, RefTrace reads public single-parameter constructors. An `in` parameter
    contributes its value type. The report covers both `union` declarations and hand-written
    `[Union]` types. In hand-authored IL, a default indexer getter named `Create` can also
    contribute its index parameter to the report.
  * An extension method's `signature` has `this` before its first parameter, as in C#.
  * Members of a C# 14 extension block appear on the static class with a `receiver` and an
    `extension(...)` prefix in `signature`, including extension properties and indexers. A
    generic block reports its type parameters and constraints in `extensionGenericParameters`
    and in the prefix, as in `extension<T>(List`1<T> list) where T : class`; they come from
    the marker type, because the grouping type uses compiler names such as `$T0`. The
    compiler's grouping and marker types (`<G>$…`, `<M>$…`) are not listed. The static
    implementation methods that compiled callers bind to, such as `get_IsEmpty(Buffer)`,
    remain listed as methods. A grouping member without a resolvable marker is shown with
    `extension(receiver not recorded)`.
  * An extended-layout type gets a note when .NET 11.0.0 refuses to load it (observed as
    `TypeLoadException`): it is a ref struct, or an instance field is a reference, a byref,
    or a value type with auto layout, directly or inside a value type of the same assembly.
    The note follows the path to the offending field. A field whose type is a value type from
    another assembly (`DateTime` has auto layout, `Guid` does not), a generic value type or a
    type parameter without an `unmanaged` constraint is reported as undecidable from this
    assembly's metadata. Enums are accepted.
  * `memorySafetyRulesVersion` comes from the module's `MemorySafetyRulesAttribute` (2 under
    C# 15's updated rules). Under version 2 each member reports `requiresUnsafe`, true when it
    carries `RequiresUnsafeAttribute`, and its signature shows `unsafe`. Without module rules
    `requiresUnsafe` is absent: an unmarked member then says nothing about safety. .NET
    11.0.0's reference assemblies use version 2 and mark, for example, `Marshal.Copy`; the
    implementation in `System.Private.CoreLib` records no rules and no marker.
  * A runtime-async method and a state-machine async method have the same declared
    signature. Metadata records the difference (`MethodImplAttributes.Async`, `0x2000`,
    versus `AsyncStateMachineAttribute`), but it is implementation, not API, and `assembly`
    does not print it.
  * A method that is virtual and final in metadata, such as an implicit interface
    implementation, is not printed as `virtual`.
* **Runtime observation:** `processes` lists processes advertising .NET diagnostics. It asks each one for its
  entry assembly (`entryAssembly` in `--json`) and shows it where it differs from the process name, as in
  `dotnet Shop`. A process that doesn't answer within 500 ms keeps its plain name. One whose port refuses the
  connection is left out: a killed process leaves its socket behind, and another program can have its number.
  `runtime` attaches to an explicitly chosen PID, observes loader events for `--seconds`,
  then requests CLR rundown so previously loaded assemblies can also be reported.
  The report includes target and observer PIDs, UTC interval, assembly identities,
  module paths, load/unload evidence, rundown status and event loss. This is an observed
  interval, not an atomic memory snapshot. It does not infer AssemblyLoadContext names
  or a dependency graph between the observed assemblies.
  The text has one line per assembly, `<name> <assembly version>`, under the directory it was loaded
  from: the app's directories, then assemblies without a file, then the shared frameworks. A line
  appears twice when the process loaded that DLL twice, and `(unloaded)` marks one that was unloaded
  meanwhile. Its second line is the verdict, `COMPLETE` or `INCONCLUSIVE` (exit 2). `--json` has the rest.
* **Diagnostics availability:** live observation needs an accessible diagnostic port and
  compatible EventPipe protocol. It has been exercised with .NET 10 and .NET 11 CoreCLR.
  Native AOT processes, disabled diagnostics, permissions and container boundaries can
  prevent observation. An unavailable endpoint is not evidence that no assemblies exist.
  Collection enables loader events and can affect the target's timing; it does not inject
  the observer's Spectre.Console/diagnostics dependencies into that process.
* **SDK files:** `sdk` locates the SDK selected in the supplied project/directory context
  using `dotnet --version` and `dotnet --list-sdks`, or reads an explicit SDK installation
  directory. It says why `dotnet` takes this one (`notes` in `--json`): what the `global.json` it found asks for,
  or that there is none, or none that names a version in valid JSON, and the newest installed SDK is taken. An explicit directory has no such line. It reports
  known native CLI payload files and the bundled Roslyn compiler's assembly/informational version.
  Presence does not prove activation for a particular invocation or Rider's toolset choice.
* **Artifact limits:** neither static artifact proves dynamic loads, the SDK that performed
  a historical build, the runtime binding of every reference, or the target of dynamically
  compiled source. Embedded DLLs are not automatically unpacked.

Binary logs remain local. `ProjectImports=None` avoids embedding imported project files,
but binary logs can still contain paths and build configuration; this does not redact all
sensitive values. RefTrace does not enable logging every environment variable or upload logs.

These sources are deliberately kept distinct. A NuGet package version, assembly identity
version, informational version and target framework are different pieces of evidence.

## JSON contract

Every structured report has an envelope:

```json
{
  "schemaVersion": 2,
  "kind": "assets",
  "data": {}
}
```

Kinds are `assets`, `packages`, `why`, `check`, `assembly`, `api`, `api-changes`, `diff`, `sdk`, `processes`, `runtime`,
`versions`, `update`, `review`, `reflection`, `layers`, `effects`, `shapes`, `aot-inspect`, `aot-publish`, `warnings`, `outdated`, `cleanup`, `suppressions`, `unused`, and `error`. Consumers should check
`schemaVersion` and tolerate additional fields. Removing fields or changing their meaning
requires a new schema version. Error data has `code` and `message`; diagnostic text is not
a stable machine-readable identifier. Optional `input` identifies the input that failed;
`candidates` contains valid project, framework or SDK choices. Codes include
`invalid-argument`, `file-not-found`, `path-not-found`, `directory-not-found`,
`project-not-found`, `invalid-solution`, `ambiguous-project`, `ambiguous-target`, `target-not-found`,
`restore-required`, `build-required`, `mismatched-assets`, `unreadable-source`, `restore-failed`, `evaluation-failed`,
`sdk-unavailable`, `ambiguous-sdk`, `tool-unavailable`, `output-exists`, `review-failed`,
`package-not-found`, `version-not-found`, `feed-unavailable`, `build-failed`, `inspection-failed`, `cleanup-failed`, `tool-not-pinned`, `cache-lock-timeout`,
`invalid-artifact`, `unsupported-artifact`, `unsupported-installation`, `unsupported-project`, `inconclusive-policy`, `diagnostics-unavailable`,
`access-denied`, `io-error`, `timeout` and `cancelled`. Absolute paths are machine-specific.

Asked of several projects or frameworks, `why` returns the report of the first one that has the
dependency, or of the first one, and adds `reports`, the report of each with its `project`, and
`unreadProjects`, an error for each project that could not be read. `trace.alsoThrough` holds the other
direct dependencies that lead to it. The one report of `check` then has the solution or directory as
`sourcePath` and all frameworks in `target`, and each violation has a `target` with those it is in. `summary` says what a passed `check` looked at, and
`hint`, in `why` and `packages --package`, names up to five IDs that contain a name nothing has. When a
solution, several projects or several targets were asked, `input` in `why` is that solution, directory or project.

Schema 2 removes the old compact member-name records, omits unrequested package asset
arrays, and replaces the generic `invalid-input` code with specific errors. JSON is
written on one line. The 0.x versions make no schema-1 compatibility
promise. A review with per-package failures still returns its `review` report and exit 1;
its detailed saved `report.json` has its own schema version 2.

## Develop and test

From the repository root, run `make check` with the pinned .NET SDK, Make, and uv.
It restores and builds the Release solution (with warnings-as-errors and code-style analyzers
enabled via `Directory.Build.props` and `ANcpLua.NET.Sdk`), runs the .NET and Python tooling tests,
judges Rider's warnings with `ref warnings RefTrace.slnx --gate -c Release --rider-only` built
from the working tree, which runs the version of jb pinned in `dotnet-tools.json` without repeating
the separate build, and holds `RefTrace.Model` to `effects --pure` with the tool it just built
(`make purity`, which also fails when a tracked `*.cs` file holds `"WD8901`) and its namespaces to
`layers --cycles` (`make layers`); CI does both after its
build on all three systems. `make warnings` runs `build`,
`tools`, and that step on its own, from a copy of the tool in `artifacts/warnings-tool`, because the command's build in place writes to the folder
the tool is built in. Linux CI runs `make warnings` in a parallel `warnings` job whenever code,
build, or tooling files change. Up to 0.18.0 the gate ran `jb inspectcode` itself with
solution-wide analysis and failed on its warnings; on 2026-12-11 it moved to `ref warnings` (which
also ran the build's warnings with code-style rules on and left out Rider's `.Global` inspections,
as everywhere; see "Solution-wide analysis is off"), and since 2026-12-20 `make warnings` passes
`--rider-only` after `build` has already failed on any build warning. On 2026-12-11 the last
InspectCode run, at `4cb88c1`, and the first `ref warnings` run reported no warning or error;
`make check` took 3 min 55 s with the first and 61 s with the second on a MacBook Air, with
jb's cache empty both times.

A test run that makes no progress for five minutes names the tests still running and
ends with exit code 7: `tests/RefTrace.Tests/testconfig.json` turns on the hang dump of
Microsoft.Testing.Platform with the dump type `None`. On macOS 27.2 on 2026-12-11, a
`Mini` dump of a test host that waited forever did not finish within two minutes; with
`None` and a timeout of 20 s the run ended after 22 s, with the test named.

```sh
dotnet build RefTrace.slnx -c Release
dotnet test --solution RefTrace.slnx -c Release --report-trx
dotnet run --project src/RefTrace.Cli -- --help
```

`dotnet run --project src/RefTrace.Cli -- …` and `make audit` run the code in the working tree; an installed `ref`
is a published release, not your changes.

Layout:

* `RefTrace.Model`: typed reports, graph queries and policies; no runtime package dependencies (build-time
  `ANcpLua.Ward` from `ANcpLua.NET.Sdk` with `<WardTypes>true</WardTypes>`).
* `RefTrace.Metadata`: PE/IL readers, SDK evidence and static reflection/AOT inspection.
* `RefTrace.Assets`: NuGet restore-file adapter, and the package source and `.nupkg` reader of `ref api`.
* `RefTrace.Runtime`: EventPipe observation and runtime event aggregation.
* `RefTrace.Build`: project/SDK selection, bounded process capture, publish execution and compiler evidence,
  the two engines of `warnings` with the parsers of their output, the checks of `outdated` and `cleanup`, the
  reader, the measuring build, the annotations, the comparison with the default branch and the scopes of
  `suppressions`, and the dependency-hygiene analysis of `unused`.
* `RefTrace.BuildLogger`: the MSBuild logger that `warnings` hands to the build it runs. It targets
  `netstandard2.0`, because the SDK that the judged solution pins loads it, and it compiles against
  `Microsoft.Build.Framework` without shipping it. The tool reads two constants from it and never loads it.
* `RefTrace.Cli`: command parsing, Spectre.Console presentation and exit-code mapping.
* `RefTrace.Tests`: reader, graph, policy, metadata and CLI tests using MSTest with native MTP.
* `RefTrace.DiffFixture`: `Old`, `New` and `OldAgain` assemblies, one type for each row of the truth table for `ref diff`
  (`DiffTruthTableTests`).
* `RefTrace.EffectsFixture`: C# constructs whose IL `ref effects` tests read.
* `RefTrace.EffectsSinceFixture`: `Old` and `New` assemblies for `ref effects --since` tests.
* `RefTrace.RuntimeFixture`: a controlled child process for live-observation integration tests.
* `RefTrace.AnalyzerAssetsFixture`: a project that restores with `RestoreEnableAnalyzerAssets`.
* `RefTrace.LanguageFixture`: C# 15 and .NET 11 constructs whose metadata the tests read.

Keep artifact-format adaptation in the readers. Keep graph policy independent of files and
the CLI. The core reads streams as well as paths so new formats and tests do not require
mocking a process or an SDK installation. Package versions are in `Directory.Packages.props`.
See [ARCHITECTURE.md](../ARCHITECTURE.md) for dependency and evidence boundaries.

## Native AOT and dependencies

The published tool currently runs on CoreCLR. Native AOT tool packaging is supported by
.NET SDK 10 and later, but that does not make every tool dependency AOT-compatible.
An `osx-arm64` Native AOT publish audit of the tool reported trimming/AOT errors
in TraceEvent and Newtonsoft.Json. On SDK 11.0.100, `ref aot publish` of the CLI project
stops earlier, with IL3000 for the two `Assembly.Location` reads in `ReviewCommand.cs` that
find the bundled review collector. None of these errors is suppressed, and `PublishAot` is
not enabled for the shipped package. The CLI's own JSON output uses source generation.

The isolated Model and Metadata modules enable AOT compatibility analysis. A metadata-only
fixture was also published as Native AOT on macOS ARM64, then its native executable was
used to analyze a managed DLL. That result is separate from full-CLI compatibility.

Spectre.Console belongs only to the presentation project. A graph of RefTrace's own
dependencies correctly includes it; that is not contamination of an inspected project
or process. Runtime diagnostics dependencies are isolated in `RefTrace.Runtime`.

## Relationship to GitHub security features

[GitHub's dependency graph](https://docs.github.com/en/code-security/concepts/supply-chain-security/dependency-graph)
aggregates manifests, lock files and submitted dependency snapshots. RefTrace's restored
target graph is local evidence and is not automatically uploaded to GitHub.
[Dependency submission](https://docs.github.com/en/code-security/concepts/supply-chain-security/dependency-graph-data)
would be an explicit export/integration step.
[Code scanning](https://docs.github.com/en/code-security/concepts/code-scanning/code-scanning)
finds source-code problems using tools such as CodeQL or SARIF-producing analyzers.
RefTrace is not a vulnerability scanner; a passed dependency policy is not a security verdict.

## Package and try locally

```sh
dotnet pack src/RefTrace.Cli/RefTrace.Cli.csproj -c Release -o artifacts/packages
dotnet tool install RefTrace --version <version> --source ./artifacts/packages --tool-path ./artifacts/tools
./artifacts/tools/ref --help
```

The version comes from `Directory.Build.props`; use a new one for each release. Local packaging does not reserve
the package ID. A release runs through the manually started workflow that [Publishing](PUBLISHING.md) describes.
`CHANGELOG.md` tracks behavior changes; package SemVer and `schemaVersion` are maintained independently.
