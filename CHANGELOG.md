# Changelog

## 0.31.0 (2027-01-02)

`ref` reads what it left out without a word, such as `Program.cs`, and takes back findings that were wrong.

* **A gate that was green can turn red, and rightly so:**
  * **`ref effects` and `ref layers` read `Program.cs`** when it has top-level statements. Both left it out and didn't say so, and
    `--pure`, `--forbid` and `--cycles` passed what nobody had read. Only where the statements `await` something did `layers` list
    what they use. With a `partial class Program`, which a web project has since .NET 10, it was in already. To check the rest
    alone, name it: `effects --type 'Shop.*'` leaves out `Program`, which has no namespace. A class that `Program.cs` calls and that
    names `Program`, as in `AddUserSecrets<Program>()`, is now a cycle with `(global)`, where `Program` stands: name another class of
    the project there.
  * **`ref effects` finds `task.GetAwaiter().GetResult()` in an `async` method or an iterator,** where it blocks as it does anywhere
    else, for example in Npgsql's `NpgsqlDataReader.Cleanup` and Azure.Core's `MultipartResponse.GetNextSectionAsync`. In an `async`
    method write `await task` instead, also behind `await Task.WhenAll(first, second)`: ref doesn't follow which tasks were handed
    in there.
  * **`ref effects` finds writes through a view:** `segment[0] = 1` on an `ArraySegment<T>` changes the array behind it, and
    `dictionary.GetAlternateLookup<ReadOnlySpan<char>>()[word] = 1` the dictionary. The same goes for `TryGetAlternateLookup` and
    for the lookups of `HashSet<T>` and `ConcurrentDictionary`. What has to stay pure writes to a copy of its own.
  * **`ref layers` sees the types that an attribute names,** as in `[JsonConverter(typeof(Converter))]` or
    `[ServiceFilter(typeof(Filter))]`, on a type or a member. A domain class that names a class of the infrastructure there passed
    `--forbid`, and `--cycles` too where the converter uses the domain class. Move such a converter next to the class, or register
    it where the program starts: `options.Converters.Add(new Converter())`.
  * **`ref reflection --fail-on-findings`** knows two more calls that load code: `Assembly.LoadWithPartialName`, which
    Newtonsoft.Json uses, and `Assembly.LoadModule`. In `--json` its `catalogVersion` is 2.
  * **`ref suppressions` lists an ID that `NoWarn` takes from another property.** Of `<SharedNoWarn>CS1591</SharedNoWarn>` and
    `<NoWarn>$(NoWarn);$(SharedNoWarn)</NoWarn>` it listed nothing and said PASS. Now CS1591 is in the list, at the line of
    `SharedNoWarn`, for example in `Directory.Build.props`. Fix what it silences, or annotate it in a comment above that line, as
    `ref help suppressions` says.
  * **`ref suppressions` lists `dotnet_diagnostic.CS1591.severity = suggestion`** in an `.editorconfig` also when nothing is left that
    it lowers. Then it can go. With `none`, and for the rules of analyzers, it was listed already.
* **A gate that was red without a reason passes:**
  * **`ref effects` took a finished task for a blocking one.** Behind `if (task.IsCompletedSuccessfully)` or an `await` of this very
    task, `task.GetAwaiter().GetResult()` only takes what is there, and is no longer `sync-over-async`. `Result` and `Wait()` count
    always, as before.
  * **`ref effects` said that closing a stream changes a static field,** because a delegate out of that field lies in the same list
    as the stream. A delegate that the scanned code declares is no stream.
  * **`ref shapes` mixed up keyed services.** A cache that takes `[FromKeyedServices("sql")] IStore` and is registered as `IStore`
    was a constructor cycle with itself, and a singleton that takes `IClock` captured the scoped one that has a key. Now a
    parameter gets only the services of its key, and one without the attribute only those without a key.
  * **`ref shapes` called dead what only the serializer calls:** a constructor with `[JsonConstructor]` when the code creates the
    class with another one, and the accessors of a property with `[JsonInclude]`.
  * **`ref suppressions` called a needed `NoWarn` dead** when everything it silences stands in code that a source generator wrote, or
    in a linked file outside the solution's folder. Whoever deleted it had the warnings back. Now it passes with its annotation.
  * **`ref unused` called a needed central pin unused** (`CentralPackageTransitivePinningEnabled`): with `--framework net10.0` one
    that only another framework of the project needs, and always one that only a runtime identifier needs. Deleting it changes the
    version of the package.
* **`ref api`, `ref assembly` and `ref diff` write `in` and `out`:** `<in T>` and `<out T>`. An interface that lost its `out` breaks
  its callers, and `ref api --since` listed no change. In the JSON of `api` and `assembly` it is `variance`, left out where there is
  none. Whoever keeps the text of `ref api` to compare it sees these lines change once.
* **`ref diff` of two reference assemblies** lists what they declare and nothing about code they don't have. Between
  Microsoft.Build.Framework 18.0.2 and 18.13.1 it had 1,465 lines about unreachable methods.
* **`ref diff`** also names a struct with `LayoutKind.Explicit` or `[ExtendedLayout]` when a private field of it has another type. It
  could say "No differences found, only other bytes."
* **`ref suppressions` names the rule files whose keys it doesn't list.** An `.editorconfig` at the top of the repository counts for a
  solution in `src/` unless one below it has `root = true`, and what it turns off is not in the report. A note says so now.
* **`ref outdated` said that MSTest.Sdk has no newer release** when its lookup had failed. Now it says that the lookup failed.
* **`ref warnings`:** two precautions; no run here gave another answer for them. Of two naming findings on one line the more severe
  one counts, and jb's cache is emptied also when only the configuration or an environment variable gives a project another
  `NoWarn`.

## 0.30.1

* **`ref why` and `ref check` gave a notice for the reason.** Of a project that MSBuild can't evaluate they could say
  `Not read: Broken.csproj (MSBuild server unavailable: …)`, and not what is wrong with it. Since .NET 11 `dotnet` hands its work
  to a server in the background, and when that doesn't answer in time, MSBuild says so before its answer. Now every command of
  ref works without this server. So ref leaves none running, and a build that it stops at a deadline or with Ctrl+C no longer
  goes on in one. Evaluating a project takes about 0.1 s longer for it.

## 0.30.0

`ref shapes` no longer calls code dead that runs, and `ref layers` draws the namespaces as a picture.

* **`ref shapes` called code dead that runs**, above all in Razor Pages and MVC apps. Of 22 unreachable methods in a small one
  3 are left, the 3 that nothing calls:
  * Razor names every view in an assembly attribute, and ASP.NET Core creates it from there. So a view, its `Model` and
    `ViewData` and every method that only the view calls were reported. Now a type that an attribute names counts as created,
    and so does the one in `[JsonConverter(typeof(Converter))]`.
  * A record that only a deserializer, Entity Framework or Dapper creates: when the code uses an instance that no reachable
    constructor made, reflection made it. A second constructor that nobody calls is still reported.
  * `Comparer.Instance` runs the static constructor of `Comparer`, and what that calls is reached.
  * The constructor of a class that has none of its own is reported only where nobody uses the class. One that somebody wrote,
    also an empty private one, is reported as before.
* **`ref shapes` says where an unreachable method stands,** file and line, also in a `.cshtml`. In `--json` it is `location`,
  as in `effects`, and it needs the portable PDB.
* **`ref layers --mermaid` draws the namespaces** of the named files as a Mermaid flowchart, for a Markdown file or
  mermaid.live, with the number of references on each arrow and the arrows of a cycle first, thick and red. `--depth 2` takes
  `Shop.Domain` for all that lies below it.
* **`ref layers --json --namespaces-only`** leaves `edges` empty, each single reference, which made 55 MB for one application.

## 0.29.0

The commands answer in the folder you stand in, say less, and call nothing clean that they didn't look at.

* **A gate that was green can turn red, and rightly so:**
  * A name that matches nothing is an error (exit 2) and no clean answer: `--type` in `effects`, `shapes`, `assembly`, `api`
    and `diff`, `effects --method`, and in `layers` `--namespace` and the left side of `--forbid`.
  * `ref layers --forbid 'Domain=>Infrastructure'` covers the namespaces below both sides, as it did with `.*` behind them,
    and `--namespace Shop` the ones below `Shop`.
  * `ref check` reads every project of the solution or directory, every framework and every runtime identifier, and a
    project that it can't read ends it with exit 2. `--forbid-project` also finds a project by its path and by its file,
    `Orders` or `Orders.csproj`. A `--forbid-package` that no package ID can match is refused, because it always passed:
    `A,B`, `ID@version`, or `--json` where the variable in `--forbid-package $RULE --json` was empty.
  * `ref shapes` counts a hosted service as a singleton, a context of `AddDbContext<T>` as scoped and a client of
    `AddHttpClient<T>` as transient, so a singleton that takes one is a captive dependency.
  * `effects`, `shapes`, `layers`, `reflection` and `aot inspect` refuse a reference assembly, which has no code to read.
  * A project that a `.sln` lists and that doesn't exist is an error in `warnings` and `unused`, as in a `.slnx`.
  * `ref outdated` said "nothing is outdated" of projects with a `packages.config`, which it doesn't read. Now it names them
    and ends with exit 2.
* **A gate that was red without a reason passes:**
  * `ref unused` only advises on the packages that others bring along (`transitive-bloat`), in one line; `--json` has them
    all. To forbid one, use `ref check --forbid-package`.
  * `ref reflection` counts the calls in types with `[GeneratedCode]` and lists the others. An assembly with a
    `JsonSerializerContext` had hundreds of rows, and `--fail-on-findings` could not pass. `--json` keeps them, with
    `isGenerated`.
  * `ref shapes` knows that the framework calls the public methods of a type handed to `UseMiddleware<T>`,
    `AddHostedService<T>`, `MapGrpcService<T>`, `Configure<T>` and others. A constructor that takes its own type is a cycle
    only when the container creates that type.
* **`ref why` in the root of a repository** asks every project, and no longer wants you to choose one. It shows the path in
  each project that has the package and names the others (`Not in:`, `Not restored:`) and the other direct dependencies that
  lead to it (`Also through:`). For part of a name it says `Nothing is called Swashbuckle. Similar: Swashbuckle.AspNetCore`,
  and so does `ref packages --package`. A passed `check` says what it looked at: `none of 214 packages in 4 projects of
  Shop.slnx matches Newtonsoft.Json`. A directory with one solution means that solution.
* **A classic `.sln`** works in `why`, `packages`, `assets`, `check` and `review` too. A project with a `packages.config` is
  called one and no longer sent to `dotnet restore`, which has nothing to do there.
* **`ref diff <package> <old version> [<new version>]`** downloads both versions and says what changed, such as
  `ref diff Serilog 4.3.0 4.4.2`. Without the new version it takes the newest listed stable one. Two version directories of
  `~/.nuget/packages` are compared as packages.
* **`ref diff` is shorter:** it names an effect only for a method that changed itself and counts the others
  (Microsoft.OpenApi 3.11.0 to 3.11.1: 99 lines instead of 556). An assembly with the same changes as one above says so in a
  line. Of two directories the part of git leaves out the compared assemblies and only counts the
  symbols and documentation beside them, so two builds of the same source end with "No differences found, only other bytes."
* **`ref diff` and `ref api --since`:** a type that the newer assembly forwards to another one is `moved` (with `movedTo`) and
  not `removed`: `Azure.Identity` 1.21 seemed to have lost all its 55 types. `ref api --since` lists what can break a caller
  first and says how many members are gone.
* **`--type` also takes a type's own name,** without `*` or `?`: `Scaffold` for `Ward.Cli.Scaffold`, `List` for ``List`1``.
  `effects --method` also takes the name behind its full type. `ref assembly --type` shows the base class, the interfaces and
  the constraints.
* **`ref effects`** says which projects of the same build it did not read, because what they do is missing in the answer, a
  `PASS` included. Without a gate or `--since` it begins with how many methods are pure and what the others touch.
  `ref layers` begins with violations and cycles.
* **`ref help`** goes by questions: each command stands with the question it answers.
* **`ref aot publish`** names the reason of a failure. The lines of the Native AOT compiler were dropped, and "failed" with one
  `MSB3073` was left. Where no error has a code, as from the linker, the end of the log follows. `--rid` defaults to this
  machine, and `-r` and `-o` are short for `--rid` and `--output`.
* **`ref runtime`** puts each assembly under the directory it came from, because two `Newtonsoft.Json` looked the same.
  **`ref processes`** names the app behind `dotnet`, as in `dotnet Shop`. **`ref sdk`** says which `global.json` decided, and
  when dotnet can't use it: one comma too many, and dotnet ignores the file without a word.
* **`ref outdated`** looks a prerelease package up once more when `dotnet list package` answers with no version, such as "Not
  found at the sources". What stays without an answer is one line for each package, version and answer.
* **`ref warnings --files` and `ref cleanup`** take paths from the current directory first and then from the folder of the
  solution. The header of `warnings` and `suppressions` says when another SDK runs than `global.json` pins.
* **Output into a pipe or a file** was broken at 110 characters, in the middle of names and paths, so `grep` missed them. Now
  each name, path and table row stays on one line, without escape codes. A directory in place of a DLL is called one; it was
  "access-denied".
* **For scripts:** `ref runtime --plain` has another text, and `--modules` changes nothing any more. `ref aot publish` sums up
  the warnings of a package in one line (`IL2104`, `IL3053`), in `--json` too. `packages`, `assets` and `why` no longer end
  with `ambiguous-target` because of a runtime identifier, and `projectPath` of a referenced project is its full path.

## 0.28.0

* **`ref diff` (alias `dif`):** says what changed between two builds of a DLL or EXE, two `.nupkg` packages, two
  directories or two other files. For assemblies it compares the identity, the public API, what each method does, the
  attributes, the base types and constants that aren't public, the embedded files, the static effects, the shapes and
  the layers. A rebuild of the same source, a renamed local variable, another folder and another version make no
  difference. Of a package it compares the newest framework folder that both have, every DLL and EXE outside `lib/` and
  `ref/` (analyzers, tools, build tasks), the dependencies, the `.nuspec` and the hash of each file. Of two directories,
  such as what runs on a server and what was built, it compares every managed DLL and EXE that both have, and runs
  `git diff --no-index` over both, as it does for two text files. Without paths it asks for them in a terminal: both fit into one
  paste, with quotes, `\ ` escapes, spaces and `~/`, and text behind them is ignored. The report is `kind: "diff"` with
  `schemaVersion: 2`. "Evidence and limits" in `docs/REFERENCE.md` says what the comparison leaves out.
* **`ref help <command>`** takes an alias as well, such as `ref help dif`.

## 0.27.0

* **Clock and `TimeProvider` deadlines:**
  * `AotPublishInspector.RunAsync` computes remaining timeout time monotonically via
    `TimeProvider.GetTimestamp()` / `GetElapsedTime()` instead of wall-clock `UtcNow` (avoiding NTP/clock-jump drift),
    accepts an optional `TimeProvider? timeProvider = null` (wired to `machine?.Time` from `CliApplication`), uses
    `new CancellationTokenSource(timeout, clock)` linked with the caller token, forwards `clock` to
    `ProcessCapture.RunAsync` for SDK version and evaluation calls, and bounds pipe capture with
    `clock.CreateTimer(...)` disposed asynchronously (#141, #142).
  * `ProcessCapture.RunAsync` accepts an optional `TimeProvider? timeProvider = null` and uses
    `new CancellationTokenSource(timeout, clock)` linked with the caller token (#142).
  * `RuleInputs.AcquireCacheLock` and `AcquireCacheLockAsync` accept an optional `TimeProvider? timeProvider = null` and
    replace `Environment.TickCount64` with `TimeProvider.GetTimestamp()` / `GetElapsedTime()` (with
    `AcquireCacheLockAsync` scheduling its 25 ms retry delay via `Task.Delay(TimeSpan.FromMilliseconds(25), clock, cancellationToken)`);
    `RuleInputs.AcquireCacheFolder` and `AcquireCacheFolderAsync` accept an optional `TimeProvider? timeProvider = null`,
    wired from `WarningsInspector` (#141, #142).
* **`ref effects` local time-zone parity with `ANcpLua.Ward`:**
  * Classifies `DateTime.{ToUniversalTime,ToFileTime,ToFileTimeUtc,FromFileTime,ToBinary,FromBinary,IsDaylightSavingTime}`,
    `DateTimeOffset.{FromFileTime,.ctor(DateTime),.ctor(DateTime, TimeSpan),op_Implicit(DateTime)}`,
    `TimeProvider.get_LocalTimeZone`, and `TimeZoneInfo.{FindSystemTimeZoneById,TryFindSystemTimeZoneById,GetSystemTimeZones,ConvertTimeBySystemTimeZoneId,ConvertTimeToUtc(DateTime),ConvertTime(DateTime, TimeZoneInfo),IsDaylightSavingTime(DateTime),IsAmbiguousTime(DateTime),GetAmbiguousTimeOffsets(DateTime),GetUtcOffset(DateTime),IsInvalidTime(DateTime)}`
    as `environment`, keeping `ConvertTimeToUtc(DateTime, TimeZoneInfo)` and `GetUtcOffset(DateTimeOffset)` pure
    (#141, #142).
  * Reports `DateTime.Now`, `DateTime.Today`, `DateTimeOffset.Now`, and `TimeProvider.GetLocalNow` as `environment`
    in addition to `non-determinism`, while `UtcNow` and `GetUtcNow` remain `non-determinism` only (#146).
  * Narrows `TimeProvider.GetElapsedTime` to the 1-argument overload so `GetElapsedTime(start, end)` is no longer
    flagged as `non-determinism` (#141).
* **Tests, docs, and dependencies:**
  * Updates `docs/REFERENCE.md` to add `host/app context or the local time zone` and separate read-only environment
    variables under `environment` from `process` (`Environment.SetEnvironmentVariable`, `Exit`, `FailFast`,
    `set_ExitCode`), and fixes the `NoWarn` test reading the random folder name (#140, #141).
  * Updates `ANcpLua.NET.Sdk` `7.0.5` to `7.0.11`, `Meziantou.Analyzer` `3.0.363` to `3.0.367`, `Spectre.Console`
    `0.57.3-alpha.0.29` to `0.58.0`, and the `.github/workflows/publish.yml` `doorbell.yml` pin from `0191c7f` to
    `af1b2ce` (#122, #131-#139, #144, #145).

## 0.26.4

* **Build:** moves from `ANcpLua.Fprog.Analyzers`, which `ANcpLua.Ward` absorbed, to Ward 1.0.3 through
  `ANcpLua.NET.Sdk` 7.0.5 (#123). The types compiled into `RefTrace.Model` and the marker attributes are now in the
  namespace `Ward` instead of `Fprog`. No command, option, output or `schemaVersion` changes.

## 0.26.3

* **`ref effects` soundness and metadata pipeline performance:**
  * Fixes soundness and edge-case bugs: treats `[Out]` as replacing only on `ByReference` parameters, merges
    `Literal` and `Function` in `MethodEffects.Flow` so conditional format strings (`iso ? "O" : "G"`) do not stay
    frozen as pure, flags `null`, nullable, or unknown `IFormatProvider`/`CultureInfo` arguments on `string`
    (`ToUpper`, `ToLower`, `Compare`, `StartsWith`, `EndsWith`) and `MemoryExtensions` (`ToLower`, `ToUpper`), flags
    `Guid.CreateVersion7(DateTimeOffset)` as `non-determinism`, forbids `NewSlot` shadowing matches for class virtual
    dispatch while preserving interface implementations, tracks `FunctionIsVirtual` to separate `ldftn` from
    `ldvirtftn` delegates, invalidates nullability in `StoreThrough`, requires `.All` exact settled handlers in
    `isInterpolated`, pushes `([], System.Int32)` for comparison opcodes (preserving `NullTest` on `Ceq`/`Cgt_un` and
    clearing it on `Cgt`/`Clt`/`Clt_un`), clears stale literals on `Neg`/`Not`, recognizes `System.IO.BinaryWriter` as
    a sink and propagates receiver elements on `Array.CopyTo`, evaluates `--since` old assemblies with their own
    `.runtimeconfig.json` and tolerates malformed `.runtimeconfig.json` files, caps `Supertypes()` breadth-first
    traversal at 256 collected supertypes, guards `EffectLocations` against stale PDBs and resolves `/_/` paths from the assembly directory first, and
    resolves readable field/property/event/parameter names in `MetadataNames.Owner` (also improving `AotInspector`
    annotation owners) (#116).
  * Speeds up `IlReader`, `MetadataNames`, `TypeCollector`, `EffectProgram`, `EffectSolver`, and `MethodEffects` with
    opcode lookup tables, decoded-name caching, single-pass signature loading, cached `MethodCfg`, indexed frame arrays,
    and zero-allocation write sites (#116).
* **`ref shapes`, `ref layers`, `ref reflection`, `ref aot`, `ref api`, `ref assembly`, and `ref sdk`:**
  * Preserves cross-assembly same-name edges and isolates multi-assembly type collisions across `LayersInspector` and
    `ShapesInspector`, detects 1-node self-referential DI constructor cycles while excluding `private`/`protected`/
    `private protected` constructors, separates `op_Implicit`/`op_Explicit` overloads by return type in
    `CallGraphBuilder`, skips non-IL methods with non-zero RVAs across inspectors, replaces `ShapesInspector` heuristic
    `recentTypes`/`recentStrings` windows with single-pass abstract IL stack tracking (exact DI/keyed/factory/instance
    parsing, gate-call tracking, and non-`this` decorator receiver checks), records generic attribute type arguments,
    parameter/return/generic-param attributes, intra-assembly signature types, and `catch` types in `LayersInspector`,
    fixes multi-dimensional array and nested generic override matching, replaces DOS wildcard globbing with exact
    `*`/`?` matching, and handles generic base conditional attributes and malformed streams in `AssemblyUsageInspector`
    (#118).
  * Walks `ExportedType.Implementation` chains in `AssemblyInspector` so nested type forwarders are no longer dropped,
    trims trailing separators in `SdkInspector`, guards `AotInspector` against malformed `ManagedNativeHeaderDirectory`
    sections and reports `mixed-mode` images without `CorFlags.ILOnly`, attributes all helper methods on async/iterator
    state-machine types (including `<>m__Finally*` and explicit interface `MoveNext`) to `DeclaredMethod` and expands
    `ReflectionInspector.Classify` (adding assembly scopes `System.Reflection.Emit.ILGeneration`,
    `System.Reflection.TypeExtensions` — also matched as a declaring type alongside `System.Type` — and
    `System.Runtime.Serialization.Formatters`, plus `Delegate.CreateDelegate`/`DynamicInvoke`, `Assembly.CreateInstance`/`GetForwardedTypes`/`get_DefinedTypes`/
    `get_ExportedTypes`/`ReflectionOnlyLoad*`, `Type.GetEvent*`/`GetNestedType*`/`GetInterface*`/`MakeArrayType`/
    `MakeByRefType`/`MakePointerType`/`GetTypeFromProgID`/`GetTypeFromCLSID`/`GetDefaultMembers`,
    `RuntimeHelpers.GetUninitializedObject`, `FormatterServices.GetUninitializedObject`/`GetSafeUninitializedObject`,
    `FieldInfo.GetValueDirect`/`SetValueDirect`, `EventInfo.AddEventHandler`/`RemoveEventHandler`, and
    `LambdaExpression.CompileToMethod`), and consolidates `ApiSurface` attribute scanning while fixing
    `ByReferencePassing` (`[In] ref` / `[In, Out] ref`), `ref` vs `ref readonly` return formatting, `[Union]` ctor
    fallback, `ExtendedLayout` (`TypedReference`/`IsByRefLikeAttribute`/local generic fields/reference-constrained type
    parameters), `DecimalConstantAttribute`, `unmanaged`/`allows ref struct` constraints, exact
    `modreq(IsExternalInit)` matching, and crashes on duplicate parameters, duplicate extension markers, `null`
    `DerivedTypes`, and orphan `NestedPublic` types (#117).
* **`ref suppressions`, `ref warnings`, `ref cleanup`, `ref unused`, `ref outdated`, `ref runtime`, `ref assets`, CLI, and audit tooling:**
  * Hardens `ProjectSuppressions` (cached non-backtracking globs, safe `[...]` escapes, BOM stripping, accurate
    `accepted-warnings.json` line tracking), `SourceSuppressions` (`==`/`!=`/`<=`/`>=` and generic attribute skipping),
    `CSharpText` (BOM, unclosed char literals, interpolation format specifiers, trailing quotes in raw strings, empty
    multiline raw strings), `SuppressionBaseline` (`.fsproj`/`.vbproj`, UTF-8 BOM stripping), `SuppressionAttribution`
    (assembly-level SARIF diagnostics, multi-entry `suppressions[]`, case-aware path comparisons), `SuppressionScope`,
    `ConditionalAttributeScanner`, `DiagnosticRows` (merging duplicate build/Rider rows without clobbering),
    `JudgedProjects`, `CleanupInspector`, `PathSpelling` (symlink depth guard & `ELOOP` handling), `ProcessCapture`
    (UTF-8 encoding, `Win32Exception`/cancel-drain handling), `DiagnosticLogger` (synchronized shutdown & unpaired
    surrogate replacement), `IssueTrackers`/`SuppressionAnnotation` (YouTrack digits/underscores, GitHub traversal
    rejection, timeout handling), `OutdatedInspector`, `AotPublishInspector`, `ProjectInputs`, `InspectCodeNotes`,
    `ReleaseCatalog`, `DotNetReleases`, `PackageFeed` (bounded downloads, NuGet ID validation) and `PackageArchive`
    (`DtdProcessing.Prohibit`), `RuntimeInspector`/`RuntimeObservationBuilder`, `RefTrace.Model` (`ApiComparison`,
    `GraphQueries`), `RefTrace.Cli` (`ApiVersionAsOption`, `ref api <nupkg> --since <version>`, `ref help <unknown> --json`,
    `ref suppressions --gate` unmeasured+problem output, shared `CliText`), and `UnusedInspector`/`AssetsInspector`
    performance (#115, #119).
  * Hardens `tooling/reftrace_audit` and `smoke_update.py` (bounded gzip decompression, JSONC `global.json`, case-only
    directory dedupe, failed-row filtering, UTF-8 I/O), ensures `plugins/*` triggers `SkillTests` in CI, updates build
    pins (`ANcpLua.NET.Sdk` `6.2.28` to `6.2.30`, `ANcpLua.Fprog.Analyzers` `0.21.0` to `0.22.0`, `Meziantou.Analyzer`
    `3.0.362` to `3.0.363`), and syncs documentation accuracy across `README.md`, `ARCHITECTURE.md`, `CLAUDE.md`,
    `GEMINI.md`, and `docs/` (#106, #113, #114, #115, #119).

## 0.26.2

* **`ref effects` and `ref reflection` soundness:**
  * Reports explicit blocking waits (`Task.Wait`/`WaitAll`/`WaitAny`, `Task<T>.Result`, `ValueTask<T>.Result`) as
    `sync-over-async` even inside `async` state-machine `MoveNext` bodies while continuing to skip compiler-emitted
    awaiter `GetResult()` calls (#111).
  * Checks return types on `System.Convert.ToDouble`/`ToSingle`/`ToDecimal`/`ToDateTime(..., null)` and checks
    `MayBeNull` on `IFormatProvider` arguments in interpolated string handler constructors (#111).
  * Preserves `string[]` array covariance with `object[]` and interface arrays in `TypeRelations.ExcludesElement`,
    reports receiver mutation on `Stream.CopyTo`/`CopyToAsync`, reports `Span<T>` destination mutations across
    `MemoryExtensions` (`ToLower`/`ToUpper`/`Invariant`, 4/5-arg `Replace`, 2-span `Sort`, `TryWrite`, `Split`/`SplitAny`)
    and `MemoryMarshal.Write`/`TryWrite`, and tracks `ldloca`/`ldarga` `out`/`ref` variables in `finally` `ResumeAfter` (#111).
  * Fixes `ReflectionInspector.Classify` for `AssemblyLoadContext.LoadFromNativeImagePath` (previously misspelled
    `LoadFromNativeImage`) and adds `LoadFromAssemblyName` (#111).
* **`ref suppressions`, `ref warnings`, `ref cleanup`, and `ref unused`:**
  * Handles named constructor arguments (`category:`, `checkId:`) and 0-arg `[SuppressMessage()]` without
    `IndexOutOfRangeException`, decodes `\u`/`\U`/`\x` string escapes in `CSharpText`, and tracks preprocessor branch
    paths so a conditional `#pragma warning restore` does not terminate an outer disable (#111).
  * Fixes `.editorconfig` globs (`**/` matching zero directories, nested `{...}`, backslash escapes, leading `]` in
    `[...]`), tab-delimited inline comments, `is_global = false` overrides, single-line item trailing comments, and
    case-insensitive MSBuild `NoWarn` tags (#111).
  * Opens `.slnx` via `File.OpenRead` stream so `#` and `%` in paths work, includes `.fsproj`/`.vbproj` in inventory,
    XML-escapes `MeasuringTargets` paths, preserves mirrored ancestor global rule files in `--measure` `lostSet`, skips
    still-suppressed copy results in `FromCopy`, matches `// ReSharper disable all` case-insensitively, and normalizes
    rooted external project paths in `FromBuild` (#111).
  * Detects custom-named/case-insensitive `.globalconfig`/`.editorconfig` in `SuppressionBaseline`, uses a `diff --git`
    header state machine so `++ count;` cannot corrupt diff hunks, scopes basename move heuristics to untracked files,
    includes `Package` in `accepted-warnings.json` identity, validates `IssueTrackers` `state`/`resolved` strictly with
    trimmed tokens and `FormatException` wrapping, and reuses the open `PEReader` in `AssemblyUsageInspector` (#110).
  * Detects stray deletions of clean tracked files in `CleanupInspector`, preserves distinct same-line build findings in
    `DiagnosticRows.Join`, upgrades `warning` to `error` on duplicate `BuildEvents` keys, and matches enclosing
    namespaces and `<alias>::` qualifiers in `ConditionalAttributeScanner` (#111).
* **`ref api`, CLI, and package audit tooling:**
  * Computes repeated type names across `before ∪ after` with multiset signature differencing in `ApiComparison.Compare`,
    discloses `>40` truncation across `TerminalRenderer` tables (`Aot`, `ForwardedTypes`, `Layers.Cycles`, `Shapes`),
    skips preceding option values in `ApiVersionAsOption`, and requires `.nupkg` or a path separator in
    `PackageApiReader.IsFile` (#110, #111).
  * Prevents infinite loops on non-normalized unlisted NuGet versions in `reftrace_audit`, decompiles `lib/`
    implementations instead of `ref/` stubs, includes `[Obsolete]`/`[Experimental]` in `.api-diff.json`, falls back to
    `sourceRelease` on non-canonical GitHub nuspec URLs, and ignores orphaned cache entries missing `.json` receipts (#111).

## 0.26.1

* **`ref shapes`:**
  * Seeds applied custom-attribute constructors from `reader.CustomAttributes` so internal applied attributes such as
    `[Fprog.FunctionalCore]` are reachable while unapplied internal attributes are still reported (#107).
  * Honors `[GeneratedCode]` and `[CompilerGenerated]` across declaring/enclosing types and owning properties/events
    so source-generated helpers (such as STJ `JsonSerializerContext` types) are not flagged as unreachable (#107).
  * Preserves closed generic type arguments in DI service registrations (both generic `Add*<IHandler<Order>, ...>()`
    and non-generic `Add*(typeof(IHandler<Order>), ...)`) so distinct closed instantiations do not cross-contaminate
    captive-dependency or cycle detection, while preserving open-generic fallback and decorator matching (#108).
  * Preserves multi-dimensional array rank (`[,]`) in call-graph signatures so `int[,]` and `int[]` overloads stay
    distinct (#108).
* **`ref effects`:**
  * Resolves multiple closed generic interface implementations independently (`Dual : IHandler<int>, IHandler<string>`),
    checks declaring assembly in `IsOwnInitializer`, matches generic arity on explicit interface overrides, and keys the
    implementation cache by assembly (#108).
  * Exempts culture-invariant round-trip `ToString("O"/"R"/"s"/"u", null)` formats from `ReadsCulture` and stops
    recording `NullCheck` for reversed `cgt.un(ldnull, var)` comparisons (#108).
* **`ref layers`, `ref api`, and metadata:**
  * Exempts hand-written C# `file` types from `MetadataOwners.IsCompilerGenerated` so `layers`, `shapes`, and `unused`
    inspect file-local classes instead of dropping them (#108).
  * Records `"il-field"` edges for `ldtoken` instructions referencing field `MemberReference` handles, sign-extends
    `ldc.i4.s` and decodes low 32 bits for 8-byte constants in `IlReader`, and rejects local `AutoLayout` generic
    value-type fields in `[ExtendedLayout]` checks (#108).
* **`ref unused`, `ref outdated`, `ref assets`, `ref api`, and `ref aot publish`:**
  * Fixes `UnusedInspector.IsSamePackageFamily` direction so unused satellite packages do not borrow usage from their
    base package, honors `ExcludeAssets="build"` separately from `buildTransitive`, and stops
    `ReleaseCatalog.RangeMinimum` from treating upper bounds (`< 2.0.0`, `<= 2.0.0`) as minimum versions (#108).
  * Preserves partial NuGet source failures in `OutdatedInspector` (pins and Rider `jb` comparison) so failed feeds
    return `incomplete` instead of `pass`, and splits `+` build metadata in `SdkStep` (#108).
  * Stops `AssetsInspector.SelectTarget` from silently selecting a different RID when an explicit RID was requested,
    defers `PackageArchive.BuildReferences` deduplication until the referenced DLL exists beside the build file (with
    empty `<HintPath>` fallback to `Include`), normalizes trailing separators/case in `AotPublishInspector` output-dir
    guards, and requires diagnostic colons in `AotPublishInspector.DiagnosticPattern` (#108).

## 0.26.0

* **`RefTrace.Model` functional core purity:**
  * Marks all 29 domain and report types in `RefTrace.Model` with `[Fprog.FunctionalCore]`, verified at build time by
    `ANcpLua.Fprog.Analyzers` 0.21.0 (`PrivateAssets="all"`), and adds a self-hosted `make purity` gate
    (`ref effects RefTrace.Model.dll --pure` plus zero `"FP0901` suppressions in tracked `*.cs` files).
  * Uses `Fprog.EquatableArray<T>` across model records (`DependencyNode`, `DependencyGraph`, `DependencyTrace`,
    `PolicyViolation`, `PolicyReport`, `PublishAgeSetting`, `ApiGenericParameter`, `ApiMember`, `ApiType`,
    `PackageIdentity`, `PackageAssembly`, `PackageApiReport`, `ApiTypeChange`, `PackageApiChangeReport`,
    `PackageAssetInfo`) for structural value equality with byte-identical CLI JSON output.
  * `GraphQueries.Check` returns `Fprog.Result<PolicyReport, PolicyFailure>` instead of throwing on invalid or
    inconclusive policy inputs, and computes violation shortest paths in a single BFS pass.
* **`AssetsInspector`:** rejects `project.assets.json` targets that record the same dependency ID more than once as
  `invalid-artifact` instead of silently overwriting earlier entries.

## 0.25.1

* **`ref effects`:**
  * Tracks `MayBeNull` across variables and stack values with branch-sensitive null refinement (`brtrue`/`brfalse`,
    `dup; brtrue`, `beq`/`bne.un`, `ceq`/`cgt.un`, plus invalidation on reassignment/`ldloca` and propagation into
    `catch`/`finally` handlers). Conditional null format providers (`flag ? null : CultureInfo.InvariantCulture`) now
    report `environment`, while null-coalesced and null-guarded patterns (`??=`, `??`, early return, fallback loop)
    stay pure.
  * Detects `calli` and function-pointer signatures/locals independently as `unsafe`.
  * Prints a `stderr` note (without changing the exit code) under `--pure` or `--forbid` whenever a scanned assembly
    carries `DebuggableAttribute` with `DisableOptimizations`, advising to run against a Release build.
* **`ref warnings`:**
  * Serializes concurrent runs sharing a `jb` cache folder via a `.lock` file lease (matching `jb`'s 1-hour timeout),
    writes a wait notice to `stderr`, fails with `cache-lock-timeout` on expiry, propagates non-lock I/O errors
    immediately, and cancels the lock wait immediately when the parallel rebuild fails.
  * Preserves literal `%`-encoded path segments when parsing SARIF URIs while still unescaping `file:` URIs.
* **`ref unused`:** `fan-out-bloat` now stops reverse reachability at sole-user assemblies so upstream test projects
  no longer suppress bloat findings on a single consumer, while bypassing paths still suppress them (#101).
* **`ref shapes`:** follows generic base-class and interface overrides (`IHandler<T>` -> closed concrete handlers)
  by matching `!n` generic parameter shapes instead of dropping concrete overrides as unreachable (#101).
* **`ref suppressions`:** scans `#pragma warning` comments left-to-right matching the C# compiler (`//` comments,
  URLs inside `/* ... */`, and stopping ID parsing at `/*` rather than treating `disable /* a */` as `*`).
* **`ref aot publish` / `ref api` / `ref review`:** enforces bounded streaming decompression on `.nupkg` entries,
  reports the configured timeout on pre-publish `aot publish` timeouts, handles case-colliding zip entries, and falls
  back to `sourceRelease` for non-GitHub `.nuspec` commits.
* Updated `ANcpLua.NET.Sdk` to 6.2.28 and `Meziantou.Analyzer` to 3.0.362.

## 0.25.0

* `ref effects` says what a method touches precisely enough to enforce a pure core from the compiled DLL. 0.24.0 called a
  method pure that added to a list it was handed, read a static field that changes, hashed a string, formatted a
  `double` in the current culture or read the clock through an interface.
  * It follows each value back to its owner. New categories: `mutates-argument` and `mutates-state`, and `database`
    for ADO.NET. `mutable-static` now covers writing to the object in a `static readonly` field and reading a static
    field that can change. Writing to an object the method made is no effect, also through a helper that fills it.
  * No longer reported: static fields that only their type's initializer writes, `readonly` fields of another assembly
    or of a generic type, a `stackalloc` held by a span, and the helpers and caches the compiler and the
    System.Text.Json source generator write.
  * Interface and virtual calls are followed to the scanned implementations, and the path marks the step as possible.
  * `--pure` forbids every category. Violations are printed as `file(line,column): error effects-<category>: …`, which
    MSBuild takes as errors from an `Exec` task. A `--type` or `--method` that selects nothing now fails a gate with
    exit code 2, and `--type` can be repeated.
  * `--since <old.dll>`, repeatable or a folder, lists the methods that gained or lost effects, with the path for each
    gained one.
  * Each report ends with methods, pure methods and their share per assembly. The command prints the same text in a
    terminal and in a pipe; with `--pure` or `--forbid` it lists the violations and no other findings.
  * JSON gains `purity`, `changes`, and on findings `isPossible` and `location`; `catalogVersion` is `2`.
  * Methods of `file` types are reported; they counted as generated code. A source generator's own still do.
  * Measured 2026-12-22 on nami's five Release assemblies (8,580 methods): 1.2 s of CPU time.
* `ref unused` finds dead, over-scoped, leaking and bloated NuGet dependencies of a solution, and `--gate` fails on
  them (#70, #72). When only the source could show that a package is used and a source file can't be read, it exits
  with code 2 (`unreadable-source`) and names the file (#90).
* `ref api` prints `this` before the first parameter of an extension method (#90).
* `ref warnings` names jb 2026.3.2 as the version that reads C# 15 `with(...)` in collection expressions correctly.

## 0.24.0

* `ref warnings --rider-only` runs Rider's inspections without the rebuild that lists the build's warnings and
  errors. It is for a caller whose own build treats warnings as errors and has just succeeded on the same files:
  after such a build the rebuild can only report `0 errors, 0 warnings` again. Measured on 2026-12-15 on nami,
  whose gate builds Release that way (`TreatWarningsAsErrors=true` and `EnforceCodeStyleInBuild=true`, evaluated)
  before it runs `ref warnings --gate -c Release`: that run took 148.9 s with the rebuild at 57.8 s and Rider at
  105.5 s beside it, and `jb inspectcode` alone with the same arguments took 79 s directly after (71, 80 and 79 s
  in three runs). In four gates that night Rider took 158.8, 174.7, 218.3 and 284.2 s beside the rebuild.
  * The solution is still restored and built in place, which finds nothing to do after the caller's build, and
    the projects that one engine judges are read from that build as before. No rebuild starts.
  * A restore or a build in place that fails is exit code 2 (`restore-failed`, `build-failed`): the build the
    option relies on has not succeeded. Neither is tried again with warnings left as warnings, so nothing stays
    that the repository's next build could find up to date, and the message names running without the option to
    list the build's findings.
  * The report holds no result of the build. Its header reads `dotnet build       not run (--rider-only): …`
    with no counts, no result and no time of a rebuild, each finding is `Rider only`, and the last line ends
    `from Rider; the build was not run (--rider-only)`. In JSON `build.notRun` is `--rider-only`, and
    `build.succeeded`, `build.errors`, `build.warnings` and `seconds.build` are absent.
  * It combines with `--gate`, `--all`, `--files` and `-c` as they combine without it. Without the option the
    command prints what 0.23.2 printed, in text and in JSON.

## 0.23.2

* `ref suppressions` reads a third annotation, `fixture: <what the tests read>`, for test input that has to keep the
  construct a suppression silences. It takes a reason and no trigger, and its class `fixture` is kept and does not
  fail; one that silences nothing is still `dead`. Until now such a suppression could not be annotated, so it always
  failed: RefTrace's own run after 0.23.1 listed the `#pragma` around the fixture's message-less `[Obsolete]`, which
  the tests read on purpose, as `fixable`. `--gate` prints it as `kept fixture`, and JSON gives it `kind` `fixture`,
  an empty `triggers` and a `fixture` count.
* RefTrace's own suppressions: that `#pragma` is annotated `fixture:`, and the three `// ReSharper disable once`
  comments of the language fixture (`UnusedAutoPropertyAccessor.Global` twice, `CheckNamespace`) are gone. They
  silenced nothing, because ANcpLua.NET.Sdk 6.2.2's rule set turns both inspections off; `ref suppressions --measure`
  on RefTrace now passes with one kept `fixture`.

## 0.23.1

* The build takes the shared rule set from ANcpLua.NET.Sdk 6.2.2: `Directory.Build.props` names it once and
  `global.json` pins it under `msbuild-sdks`. It brings ANcpLua.Ward 0.1.3 and the banned-API list (RS0030) and the
  defaults `Directory.Build.props` and `RefTrace.BuildLogger.csproj` set themselves until now (Nullable,
  ImplicitUsings, LangVersion, CI detection, `RestoreEnableAnalyzerAssets`). The commands behave as in 0.23.0, and
  the package holds the same files: the XML documentation files the SDK's `GenerateDocumentationFile` writes stay
  out of it (`PublishDocumentationFiles` in `RefTrace.Cli.csproj`).
  The 52 findings of the first build were fixed where they were reported:
  * CA1305 (13): token hex text, process IDs and PID files are formatted and parsed with the invariant culture.
  * CA1822 (13): `ApiSurface.Member` and fixture members that read no instance data are static; the metadata tests
    read `public static` in their signatures now.
  * CA2000 (12): the HTTP handlers of `ref api`, `ref outdated` and `ref suppressions` are disposed by whoever
    creates them, as before, now in a form the analyzer can follow; the tests dispose their in-memory package
    sources.
  * IDE0370 (6): `!` where the value cannot be null is gone.
  * WD3001 (4): `ref aot publish` and `ref runtime` read their start and end times from `TimeProvider.System`.
  * CA1001, CA1041, IDE0062, IDE0250 (1 each): the build logger is `IDisposable`; the fixture's message-less
    `[Obsolete]`, which the tests read on purpose, keeps a `#pragma` with that reason; a local function is static;
    the fixture's union declaration is `readonly union`.

## 0.23.0

* `ref shapes` inspects four provable structural and wiring facts across one or more managed DLL/EXE files
  without loading them:
  * **Unreachable methods:** private/internal methods with IL bodies not reachable from entry points,
    externally accessible APIs, DI-registered constructors, test/initializer attributes, or `--entry` globs.
  * **DI wiring & lifetime traps:** extracts `Add*`/`TryAdd*` singleton/scoped/transient registrations
    (generic and `typeof`), detects singleton-to-scoped/transient captive dependencies with shortest
    constructor chains, and finds circular constructor dependencies via Tarjan SCCs.
  * **Decorator & composite shapes:** concrete types implementing a service interface/base, holding it (or a
    collection of it) in an instance field, accepting it in a constructor, and delegating to it in IL.
  * **String-keyed gates:** extracts `ldstr` literals loaded into built-in feature-flag, configuration,
    `AppContext.TryGetSwitch`, and `Environment.GetEnvironmentVariable` calls or custom `--gate-call` globs.
* Repeatable `--fail-on` (`captive-dependency`, `ctor-cycle`, `unreachable`) turns matching hazards into exit `1`.
* Updated the `debug-trace` skill with `ref layers`, `ref effects`, and `ref shapes`.

## 0.22.0

* `ref effects` traces direct and transitive side effects across one or more managed DLL/EXE files from a
  shared static IL call graph (`CallGraphBuilder`) without loading target assemblies. Its versioned catalog
  classifies `async-void`, `environment`, `filesystem`, `locking`, `mutable-static`, `network`,
  `non-determinism`, `process`, `reflection`, `sync-over-async` (excluding Roslyn's compiler-emitted
  `MoveNext` awaiter glue), and `unsafe` (unmanaged opcodes, pointer signatures/locals, `Unsafe`/`Marshal`,
  and P/Invoke).
* Reverse-BFS propagation reports the shortest witness call path from each method down to the exact leaf IL
  instruction (`--direct-only` limits output to direct sites). `--type` and `--method` filter reported
  methods; repeatable `--forbid <category>` enforces purity policies with exit code `1` on violations.

## 0.21.0

* `ref layers` inspects namespace and type dependencies across one or more managed DLL/EXE files from metadata
  and IL without loading them. Every edge records its declaring type, member, target type, target assembly, and
  evidence kind (`inheritance`, `interface`, `field`, `signature`, `attribute`, `local`, `il-call`, `il-field`,
  `il-type`), including generic arguments in `TypeSpecification` and `MethodSpecification` signatures.
  Compiler-generated state machines and closure display classes are attributed to their enclosing declared types.
* `--forbid 'From=>To'` checks repeatable case-sensitive layer boundary globs against both namespace and full
  metadata type name and exits `1` on violations. Iterative Tarjan strongly connected components detect namespace
  cycles by default (and type cycles with `--types`), failing with exit `1` when `--cycles` is set.
* Shared IL and metadata decoding in `RefTrace.Metadata` (`IlReader`, `MetadataNames`, `MetadataOwners`,
  `TypeCollector`) now handles method, field, type, `ldtoken`, `ldstr`, and unsafe opcodes plus signature type
  collection and shared state-machine owner mapping.

## 0.20.0

* `ref suppressions` lists every suppression of a solution, what it silences by ID and place, and whether it
  can go: `#pragma warning disable`, `[SuppressMessage]` and `[UnconditionalSuppressMessage]` (also as assembly
  attributes), `// ReSharper disable` comments, `NoWarn` entries, keys of the repository's `.editorconfig` and
  `.globalconfig` that set a rule lower than the shared rule set, and the entries of an `accepted-warnings.json`.
  Each is `dead` (it silences no warning or error), `fixable` (it silences some and gives no reason to stay),
  `unannotated` (not measured, no reason), `ready` (annotated, and a trigger is met), `refactor` or
  `unavoidable`; the first four fail `--gate`. The output explains each class it prints in one line, with what to
  do next.
* The gate fails closed. Every suppression counts, in generated code and in files no build compiles too; what a
  run did not execute (a file, a `Condition`, an analyzer, a later step, an `#if` branch) is "not measured", never
  "dead", and fails unless annotated; and a warning that the compiler names as suppressed by something RefTrace did
  not read fails as `unmatched`. Besides the forms above it reads `MSBuildWarningsAsMessages`, an item's `NoWarn`,
  `using` aliases of the attributes, rule keys the shared rule set does not decide, bulk and code-style severities
  and `generated_code`.
* `--measure` changes no other byte of a file in its copy: it comments out the comment the lexer found, and leaves
  a file whose encoding does not read back exactly as it is, with its suppressions not measured.
* One build measures the `#pragma`, attribute and `NoWarn` suppressions. With an ErrorLog, the C# compiler of
  SDK 11.0.101 writes each diagnostic that a `#pragma` or an attribute silences into its SARIF log with a
  `suppressions` entry, and the same build, with each project's `NoWarn` emptied down to the SDK's own IDs,
  reports what `NoWarn` silenced. `--measure` also measures ReSharper comments and lowered rule keys, which leave
  no trace in a build, by commenting them out in a copy of the solution's folder and running the build and
  `jb inspectcode` there: on dotcov it found that 35 of 36 `// ReSharper disable once` comments silence nothing,
  as a hand measurement had.
* An annotation next to a suppression says why it stays and when it can go, in one grammar for comments,
  `Justification` strings and XML comments: `unavoidable until <trigger> [or <trigger>]: <reason>` or
  `refactor until <issue or pull request URL>: <change>`. A trigger is a package, local tool or SDK version,
  checked against what the suppression's own projects restored, the tool manifest and the selected SDK; `no
  <target framework>`; or a GitHub or YouTrack issue or pull request. A `refactor` without its tracked item is
  no annotation. `--online` asks about every issue and pull request: a closed one meets its trigger, and one the
  tracker does not know makes the annotation none.
* Each kept or fixable suppression that reaches further than what it silences, such as a `NoWarn` for one line
  of one file, gets a line `narrower:` with the form to write instead: the narrowest of one place (`#pragma` or
  attribute), one file (an `.editorconfig` section), a project (`NoWarn`, for IDs no line of code carries) and
  the shared rule set.
* In a Git repository, the suppressions that the branch adds since its merge base with the default branch, and
  the ones whose annotation it adds or changes, are marked `new` and listed first, for review.

## 0.19.2

* `ref api <id> --version <v>` names the form that works: "The version is the second argument, not an option:
  ref api <id> <v>". `--version` is ref's own option, so up to 0.19.1 the version became a stray argument and the
  error said only "Unrecognized command or argument '<v>'" (an agent wrote it that way on 2026-12-12).

## 0.19.1

* `ref packages` and the other commands that read a project's `project.assets.json` compare project paths by
  their real path, with links resolved and, where the file system ignores letter case, in the spelling on disk.
  Up to 0.19.0 they compared them character by character on macOS, so a project path typed in another letter
  case or reached through a symlink did not match the `projectPath` that restore recorded: the command reported
  `mismatched-assets`, and restoring again did not clear it. A solution that lists one project under two
  spellings yields it once.
* An argument that starts with `-` and is no option of the command is refused with `invalid-argument` and exit
  code 2 before anything runs, in every command. Up to 0.19.0 System.CommandLine took it as the command's input
  when that was left out, or as a further value of `warnings --files`: `ref packages --nope` looked for a file
  named `--nope`, `ref api --nope` asked nuget.org for a package of that name, and `ref why --nope <project>`
  answered with exit code 1 that no path leads to `--nope`. A value right after an option's name may still start
  with `-` (`--forbid-package -foo`), and so may a path or name after `--` (`ref packages -- -odd.csproj`).
* The repository's own projects set `RestoreEnableAnalyzerAssets`, so `ref packages --assets` on a checkout of
  RefTrace lists the analyzer files of its packages instead of reporting them as not recorded. RefTrace builds on
  Microsoft.NET.Sdk, whose restore does not record them by default. The package itself is unchanged by this.

## 0.19.0

* `ref warnings` names the projects that only one engine judges, or neither. A project that the solution lists
  but does not build (`<Build Project="false" />`) is left out of jb as well, so a demo that fails on purpose no
  longer reports Rider-only errors that no build ever sees (9 in one repository on 2026-12-10); a note names it.
  A project that the build compiles but the solution does not list, such as a tool that a test project
  references, is never inspected by Rider; a note names it, too, and for a project run alone the same note
  names the projects it references. The logger writes the projects that the build in place starts, which is
  where both come from. Neither note is a finding or changes the exit code.
* A compiler error that only Rider reports after a build without an error is named as what it most likely is:
  jb misreading code the compiler accepts, as jb 2026.3.1 does with `condition ? dictionary :
  [with(comparer)]`. It still counts as an error and fails the run, as before. The note replaces the one on
  names Rider cannot resolve where the build succeeded; the note after a failed build stays.
* `ref warnings` on a project file with `-c Release` reads the outputs of the projects it references in
  Release. jb read them in their default configuration, Debug, also with `Configuration=Release` among its
  `--properties`: with only Release outputs on disk, 0.17.1 listed 7 names Rider could not resolve on a docs
  generator run alone (2026-12-10). jb's environment now carries `Configuration`. For a solution with a
  configuration it is the other way round: jb reads a project that the solution builds but does not list in
  the selected configuration, and MSBuild compiles it in the project's default one, so it is also built in
  place in the selected one. Where that build fails, a note says that jb lacks its outputs.
* No `DOTNET_ROLL_FORWARD` reaches the processes that `warnings`, `outdated` and `cleanup` start. Fallout's
  command line starts a build with it set to `Major`, every process below inherits it, and on a GitHub runner
  that also had the .NET 8 and 9 runtimes jb 2026.3.1 then failed at startup with exit 134, unable to load
  `System.Runtime` 10.0.0.0 (2026-12-11). An inherited value is removed; every other variable is inherited as
  before.
* A project that the solution does not build and that jb cannot leave out by its folder, because that folder
  holds or lies in the folder of a project jb inspects, is named as judged by Rider alone, and the note on
  compiler errors only Rider reports says that such code can explain them.
* The package ships System.CommandLine 3.0.1, NuGet 8.0.1 (NuGet.ProjectModel and the NuGet packages it brings)
  and TraceEvent 4.0.2, the newest stable releases on 2026-12-11; their license texts are unchanged.
* The repository's gate runs `ref warnings --gate -c Release` of the working tree in place of its own InspectCode
  step, and a test run that hangs names the tests still running after five minutes and ends. MSTest.Sdk 4.5.3 and
  Meziantou.Analyzer 3.0.350 build and test it.

## 0.18.0

* `ref warnings` lists a message of several lines as one finding. MSBuild's console text prints every line
  of a message as a diagnostic of its own, with the same file, code and project, so 0.17.1 listed NETSDK1212,
  whose message has two lines, as two findings, and would have listed NuGet's NU1605 once per line. The
  build's findings now come from a logger that `ref warnings` hands to MSBuild
  (`-logger:RefTrace.BuildLogger.DiagnosticLogger`), which gets each warning and error as one event with its
  whole message. The assembly ships beside the tool's own and targets `netstandard2.0`, so the SDK that the
  judged solution pins can load it. A build that ran without it is exit 2 (`build-failed`).
* A warning that a task or a tool of the build raises without an ID is a finding, with an empty `code`. The
  console reader left it out. A tool's name that MSBuild takes for the file of such a line (`ld : warning :
  text`) stays in the message and is no longer read as a path below the project.
* What MSBuild raises for a project from a `.targets` or `.props` file of an SDK or a package is listed at the
  project file, and a note names the file it came from. 0.17.1 listed it at the SDK's file, whose path
  differs between machines (`/usr/local/share/dotnet/sdk/…` on macOS), so `--gate` printed another line for
  the same commit on another machine. A `Directory.Build.targets` above the solution's folder keeps its place
  and is named from that folder.
* `ref warnings` works with a cache folder whose path has a comma or a semicolon. MSBuild splits `-p:` and
  `-logger:` there, so every version since 0.16.0 exited 2 (`build-failed`, MSB1006) with such a folder
  (measured with SDK 11.0.101).
* A Rider finding whose ID lists several compiler codes shares its row with the build's finding of one of
  them at the same file and line. jb 2026.3.1 has six such IDs, among them `CS1574,CS1584,CS1581,CS1580` for a
  reference in an XML comment that does not resolve; 0.17.1 listed each such finding twice, as `build only`
  under the compiler's code and as a `Rider only` inspection under the list. Where the build reports none of
  the codes, the row keeps the list as its ID.
* `ref warnings` names the IDs that `NoWarn` hides. An ID in a project's `NoWarn` reaches neither the build's
  output nor Rider's report, so no run could list what it hides: in one repository two entries had hidden four
  broken references in XML comments and an ignored property (2026-12-10). The header now names each ID that a
  project's evaluated `NoWarn` holds beyond the .NET SDK's own (CS1701, CS1702, IL2121 and Visual Basic's
  ten), with the projects that hide it and the files of the solution's folder that name it; an ID that no
  such file names comes from an SDK or a package, and the line says so. A project that hides an ID only for
  some of its target frameworks is named with them. These lines are no findings: they
  have no level, are not counted and change neither the verdict nor the exit code. In JSON they are `noWarn`,
  with `projects` for the number of projects read.
* `ref warnings` prints how long it took: the wall time of the rebuild and of Rider at the end of their
  header lines, and a `time` line with the whole run, the restore and the build in place. In JSON they are
  `seconds`, with `total`, `restore`, `buildInPlace`, `build` and `rider`.
* `ref help warnings`, the README and the technical reference say which mode prints Rider's suggestions:
  `--all` lists them, and without it, as with `--gate`, none is printed.

## 0.17.1

* `ref warnings` lists every finding of a solution that treats warnings as errors, on the first run. Such a
  build stops at the first project with a warning and never compiles the projects that reference it: on a
  solution of twelve projects 0.17.0 listed 24 of 32 findings (2026-12-10). The rebuild and jb now run with
  `TreatWarningsAsErrors=false`, `CodeAnalysisTreatWarningsAsErrors=false`, `MSBuildTreatWarningsAsErrors=false`
  and an empty `WarningsAsErrors` and `MSBuildWarningsAsErrors`. SDK 11.0.101 needs each of the five for one
  way of asking for errors (the technical reference has the measurements). A finding is listed by its code
  and as a warning, by the build and by Rider alike, and a warning fails the run as before. 0.17.0 listed
  such a finding as an error.
* A rule that `.editorconfig` or another rule file sets to `error` stays an error. The projects that
  reference the failing project are not compiled then, and the note on a failed build says so.
* The restore and the build in place run first as the repository runs them, and once more with warnings left
  as warnings when they fail. 0.17.0 exited 2 (`restore-failed`) on a restore warning that the solution
  treats as an error; it is now a listed warning. A project that compiles only in such a second build in
  place would be up to date for the repository's next build, which would skip it and pass where it has to
  fail. So `ref warnings` then removes those outputs with `dotnet clean` when it ends, also after an engine
  failed, and a note says so; a clean that fails is exit 2 (`build-failed`). A solution whose own build
  succeeds keeps its outputs, and so does one that only fails to compile.
* `ref help warnings`, the README and the technical reference name jb's cache folder for a solution:
  `<cache>/inspectcode/<jb version>/<solution name>-<hash>`, where `<cache>` is the folder that
  `REFTRACE_CACHE` names or the user's cache folder, and `<hash>` the first 16 hex digits of the SHA-256 of
  the solution file's full path. `ref help` keeps one line per command.

## 0.17.0

* Add `ref outdated [solution]`. It lists newer versions of everything a repository pins: the packages that
  `dotnet list package --outdated` reports, and what that command leaves out: the local tools of the tool
  manifest, the `msbuild-sdks` and the .NET SDK of `global.json`, and a tool manifest whose tools dotnet never
  reads because the manifest before it sets `isRoot`. A version outdated in several projects, or pinned in
  several files, is one row; the pins come first; the packages that MSTest.Sdk adds fold into one line. It
  exits 1 when something is listed and 2 when a check could not run, with what the other checks found; a
  restore that fails inside `dotnet list package` is such a check, with its error quoted. Without the network
  it says that it needs it. `--json` gives the report as kind `outdated`.
* `ref outdated` compares jb with Rider. On a Mac with Rider installed it names Rider's version, the jb the
  repository pins and the jb installed globally, and prints the exact `dotnet tool update` that raises an
  older jb to Rider's version; in JSON the command is a list of arguments. Without Rider it says so.
* Add `ref cleanup <file>...`. It runs `jb cleanupcode` on the named files and no others, with the jb the
  repository pins and the repository's settings. The default profile, `Built-in: Reformat & Apply Syntax Style`,
  keeps member order and usings; `--profile "Built-in: Full Cleanup"` is there on request. Another file that
  changed while jb ran is named, with exit 1; build output in `bin` and `obj` does not count. A file outside
  the solution's folder, or a project in place of the solution, is refused. `--json` gives kind `cleanup`.
* One rule decides what "newer" means, in `ref versions`, `ref review` and `ref outdated`: a stable version is
  compared with stable releases, a prerelease with prereleases too, as `dotnet list package --outdated` does.
  `ref versions` and `ref review` selected a newer prerelease for a stable version until now; `--prerelease`
  on each of the three commands compares every version with prereleases.
* `ref warnings` restores the solution and builds it in place before either engine starts, as
  `dotnet build` does; with `--files` it builds the projects of the named files. Rider reads packages, source
  generators and generated code from the solution's own `bin` and `obj`, and so can a build: on a fresh clone,
  0.16.0 reported every name from a package as one Rider cannot resolve. The first run on a fresh clone now
  gives the result of every later one. A restore that fails is exit 2 (`restore-failed`), and so is a build in
  place that fails while the rebuild succeeds (`build-failed`).
* `ref warnings` gives jb a cache folder per solution and empties it when a rule input changed: an
  `.editorconfig`, `.globalconfig` or `.DotSettings` file, a project file, `global.json`, a rule file that a
  package or an SDK brings in from its own folder, or the restore. jb 2026.3.1 kept reporting a CA rule from
  its cache after the rule was set to `none` (measured on 2026-12-10). The first run with this version starts
  with an empty cache. The environment variable `REFTRACE_CACHE` names the cache folder, for a CI job that
  keeps it between runs.
* `ref warnings` runs jb without solution-wide analysis (`--no-swea`). On a solution of twelve projects with a
  rule set that leaves Rider's `.Global` inspections off, it found the same 20 warnings as with it, and a
  first run with an empty cache took 62 s in place of 248 s (measured on 2026-12-10). The inspections whose
  name ends in `.Global` are no longer in the report; a file gets the same findings alone and in a run on the
  whole solution.
* New error code: `cleanup-failed`.

## 0.16.0

* Add `ref warnings [solution]`. It lists every warning and error of a .NET solution from both engines that
  judge it: the build (`dotnet build`: the compiler and the analyzers the build loads) and Rider
  (`jb inspectcode`, ReSharper's inspections without Rider). Each finding is marked `build only`, `Rider only`
  or `build + Rider`, the same rule at the same file and line, and carries the source of its ID: compiler, SDK
  analyzer, analyzer package or Rider inspection. The build is a full rebuild into a folder of its own that
  the run deletes; the solution's `bin` and `obj` stay as they are.
* `ref warnings --files <file>...` limits both engines and the report to the named files, `--gate` prints one
  line per failing finding in a fixed order, `--all` adds Rider's suggestions, `-c` selects the configuration,
  and `--json` gives the report as kind `warnings`. It exits 2 when an engine could not run, else 1 when a
  warning or an error is listed, else 0; suggestions never fail.
* `ref warnings` runs the SDK that `global.json` selects and the jb that the repository's tool manifest pins;
  `--gate` exits 2 without that pin, other modes use the global `jb` and say so. Rider's team-shared settings
  layers count, its personal and global layers are off, and neither engine asks the network: jb skips its
  update check and the build runs without NuGetAudit. The report names the versions and settings it used,
  known false findings of the jb version in use, a jb that differs from the installed Rider, and names Rider
  cannot resolve because the solution's own `bin` and `obj` are stale.
* New error codes: `build-failed`, `inspection-failed` and `tool-not-pinned`.

## 0.15.0

* Build with .NET SDK 11.0.101 and raise .NET 11 runtime packages (`System.Security.Cryptography.Pkcs`,
  `Microsoft.Extensions.DependencyModel`, `System.Security.Cryptography.ProtectedData`) from `11.0.0` to `11.0.1`.
* `ref review` reads a probe's source files at a release tag when the package's nuspec names no repository
  commit. A probe gives the tag as `"sourceRelease": { "url": "https://github.com/…", "tag": "v{version}" }`;
  review resolves it to its commit through the GitHub API for each reviewed version, so a new version needs no
  new entry. Such a file has the status `retrieved-at-release-tag`. `evidence.json` records the tag, its commit
  and whether it matches the commit in the main assembly's informational version. The bundled TraceEvent probe
  uses it, so TraceEvent 4.0.2 no longer ends the review as `incomplete-source`. `sourceFallback`, which named
  one version and commit, is gone.

## 0.14.0

* `ref api`, `ref api --since` and `ref assembly --type` mark experimental and obsolete APIs. A declaration
  carries `[experimental <diagnostic ID>]` or `[obsolete: <message>]` (`[obsolete error: ...]` when its use is an
  error) in front, and a member also carries what its type says. `--since` reports a type or member that stops
  being experimental. JSON has the new fields `experimental`, `obsolete` and `obsoleteIsError` on types and
  members. The `[Obsolete]` the compiler adds for ref structs and required members is not reported.
* `ref api` also reads an assembly that the package's build files reference for the selected framework: a
  `<Reference>` item with a `HintPath` beside the `.targets` or `.props` file under `build/` or
  `buildTransitive/`. MSTest.TestFramework delivers `MSTest.TestFramework.Extensions.dll` to .NET 8 and 9 this
  way, so 0.13.0 missed its types. The listing names the build file that references the assembly.

## 0.13.0

* Add `ref api <package> [version]`. It downloads a package version from nuget.org, or reads a `.nupkg` file,
  and lists the declared public and protected API of its assemblies from metadata: one declaration per line,
  in ordinal order, as Markdown that is the same on every run. Without a version it takes the newest listed
  stable release.
* `ref api <package> [version] --since <older>` reports the added, removed and changed types between two
  versions. `--json` gives both reports as kinds `api` and `api-changes`.

## 0.12.1

* Reuse the dependency graph index and shortest-path search across matches in one `ref check` run.
  Overlapping policies retain each matching rule and its deterministic evidence path.

## 0.12.0

* Add `ref update` and `ref --update` to update the running .NET tool installation. See
  `ref help update` for the feed option and the technical reference for Windows completion receipts.
* Preserve the outer parameter's by-reference kind, including `ref readonly`, custom modifiers and
  function-pointer parameters whose own return type is by reference. Escape an apostrophe in character
  defaults and constants.
* Filter union case reports by the signatures of the provider's eligible factory methods.

## 0.11.1

* Fractional durations accept a decimal point in every locale and the local decimal separator.
  Under `de_AT`, both `0.25` and `0,25` work for `ref runtime --seconds`, `ref runtime --timeout`
  and `ref aot publish --timeout`.
* `make check` restores and builds the solution before running InspectCode. The report includes
  suggestions, and warnings or errors fail the gate.

## 0.11.0

* Add `ref version`. It prints the same line as `ref --version`, the package version and the commit it was built
  from, by running that System.CommandLine option.

## 0.10.0

* The version carries no preview suffix any more. The suffix dated from the time on .NET 11 release candidates;
  RefTrace now builds and runs on the released .NET 11 SDK. `dotnet tool install --global RefTrace` finds it
  without `--prerelease`.
* Target NuGet 8.0: NuGet.ProjectModel 8.0.0 replaces 7.9.0, and all nine NuGet packages resolve to 8.0.0.
* List the analyzer assets that restore records with `RestoreEnableAnalyzerAssets` in `packages --assets` and
  graph JSON, and say when a restore did not record them.
* Report review candidates younger than the minimum publish age configured for nuget.org, with the matching
  exception pattern, through NuGet.Configuration 8.0.
* Describe C# 15 and .NET 11 types in `assembly`: closed classes and their direct subtypes, union cases,
  extension members with their receiver instead of compiler scaffolding, extended layout with a note for
  reference fields the runtime rejects, memory-safety rules and members that require an unsafe context.
* Report type modifiers and layout, and stop printing final methods, such as interface implementations, as
  `virtual`. `signature` text therefore changes for existing assemblies, as it does for extension members
  (`extension(...)` prefix) and members that require an unsafe context (`unsafe`); compare API reports made
  by the same RefTrace version.
* Name the declared method for reflection calls inside async and iterator state machines.
* Save review evidence under `artifacts/.package-audit/` instead of `artifacts/package-audit/`. The decompiled and
  upstream `.cs` files of the old folder became part of a project in the same directory and broke its next build;
  the .NET SDK leaves folders whose name starts with a dot out of a project's default items. Delete an old
  `artifacts/package-audit/` folder that lies below a project.
* Return `restore-required` for a multi-targeted project that was never restored; it was `evaluation-failed`.
* Compile RefTrace with C# 15 runtime async.
* Stop `global.json` from selecting prerelease SDKs.
* Run the AOT publish tree-kill test in parallel again; .NET 11.0.0 fixes the RC3 macOS reaping stall.
* Recheck the transitive pins and the async guide on SDK 11.0.100, the 11.0.0 runtime and NuGet 8.0.

## 0.9.0-preview.1

* Accept explicit .slnx solutions for package reviews and project input resolution.
* Review only the listed .NET projects, excluding unrelated prototypes and local examples.
* Report malformed solutions and missing project paths with actionable diagnostics.
* Target the .NET 11 release: SDK 11.0.100, System.CommandLine and Microsoft.DiaSymReader 3.0.0, and the 11.0.0
  releases of Pkcs, ProtectedData and DependencyModel replace their RC3 builds.

## 0.8.1-preview.1

* Remove optional MSTest usage telemetry and its Application Insights dependency at restore time.
* Check the test dependency graph with the packaged `ref` command in CI to prevent telemetry returning unnoticed.
* Keep native test execution, TRX reporting and code coverage enabled.

## 0.8.0-preview.1

* Upgrade five reviewed transitive dependencies through central package pinning.
* Retain Application Insights 2.23.0 after reproducing the test runner's missing-method failure with 3.2.0.
* Exercise NuGet JSON writers and Windows credential encryption in compatibility tests.
* Collect coverage in all three CI environments to exercise the upgraded coverage dependencies.
* Use C# 15 collection arguments while preserving case-insensitive directory exclusions.
* Run process-tree cleanup tests separately to avoid the observed RC3 macOS reaping stall.

## 0.7.0-preview.1

* Review RefTrace with its own installed command and record all 44 async/API decisions.
* Upgrade MSTest.Sdk to 4.5.2, including its MSTest analyzers and MTP 2.5.2 dependencies.
* Remove the Core type-forwarding assembly; reference the owning modules directly.
* Remove the synchronous CLI entry point and await commands throughout the CLI tests.
* Consolidate assembly-attribute name decoding in the existing metadata reader.
* Observe EventPipe reader failures throughout bounded cancellation cleanup.
* Cancel and join AOT output reads when inherited pipes remain open after process exit.

## 0.6.0-preview.1

* Accept project or directory inputs and resolve custom restore paths with MSBuild.
* Use `ref why <dependency> [input]`; select the current directory's SDK with `ref sdk`.
* Ship `ref review` with project/repository inventory, release filtering and saved evidence.
* Default to compact package summaries; add `--direct`, `--package` and `--assets`.
* Decode declared API signatures including overloads, generics, parameters and accessors.
* Adopt JSON schema 2 with specific error codes, input details and candidate choices.
* Include added/removed assemblies and same-name signature changes in package comparisons.

## 0.5.0-preview.1

* Target .NET 11 RC3 and use newer System.CommandLine, Pkcs and Spectre.Console previews.
* Add NuGet-native version comparisons and an explicit C# 15 release-decision union.
* Add repeatable uv/Make/mise package audits with hashes, pinned source probes and ILSpy comparisons.
* Use the library help renderer for command details while retaining the short overview.

## 0.4.0

* Shorten the command to `ref`, add `ref help`, and make the help overview concise.
* Clarify installation and update the SDK to .NET 10.0.403.
* Address InspectCode findings while preserving metadata fixtures and public C# names.
* Remove the premature public API freeze during initial development.

## 0.3.0

* Separate Model, Metadata, Assets and Build modules; retain Core type forwarders.
* Add reflection/dynamic-code method-reference inspection with IL offsets and a versioned catalog.
* Add static AOT declaration/annotation inspection without claiming compatibility.
* Add explicit Native AOT publish audits with SDK, command, outcome, log and compiler diagnostics.
* Report forwarded types and document architecture/evidence boundaries.
* Include assembly-level metadata and debug directory kinds, with scope/namespace checks.
* Record pre-publish MSBuild properties and a unique binary log in isolated per-run audit folders.
* Add publishing gates for the accepted commit and cross-platform CI.

## 0.2.0

* Add package inventory with direct/transitive origin, SDK file inspection and diagnostic process discovery.
* Add live EventPipe loader/rundown observations with explicit completion and event-loss status.
* Add Spectre.Console tables, trees and panels, with independent plain-text and JSON output modes.
* Use source-generated JSON while retaining schema version 1 and existing report shapes.
* Document Native AOT audit limits and distinctions from GitHub dependency graphs/code scanning.

## 0.1.0

* Read NuGet restore graphs for one target, including compile/runtime asset selection.
* Explain dependency paths and check forbidden package/project dependencies.
* Inspect static assembly identities, version attributes, references and public type/member names.
* Add schema-versioned JSON output and documented exit codes.
* Package the `reftrace` command as a .NET tool.
