---
name: ref
description: "Use for .NET questions that a tool can answer with proof, before you guess or read everything by hand, also in the middle of other work: wrong results, a crash, a hang, a flaky or failing test; what a method touches (clock, files, statics, its arguments) and whether it is pure, also when a change is reviewed; which API a NuGet package really has in a version, what changed between two versions or two builds of a DLL, a build that says CS1061, CS0117 or CS0246 for a member the docs or your memory name; why a package or DLL is there, which one was loaded, what is unused or outdated (packages, tools, SDKs); which warnings the build and Rider report, which suppressions can go, Rider's cleanup of changed files; whether Native AOT works. Names the `ref` (RefTrace) command for each question and what its answer proves. For C# language features use csharp-15, for MSTest use mstest."
---

# ref: ask the program, not your memory

`ref help` lists the commands and `ref help <command>` says exactly what one does, with every option and its limits.
Read that before the first use of a command. This page says which command answers which question, and what the help
leaves out.

`ref` is the .NET tool RefTrace on the .NET 11 runtime (`dotnet tool install --global RefTrace`). In a repository whose
tool manifest pins it, run `dotnet tool run ref -- <command>` instead. `ref version` shows what you have, `ref update`
raises it.

**Without a shell** (a web chat such as Gemini or claude.ai) you can't run any of this. Pick the command for the
question, give it to the person or to a session on their Mac, say what its answer will show, and wait for the output.
What you say before that is a guess, so call it one.

| Question | Command |
| --- | --- |
| Does this method touch the clock, files, statics or its arguments? Is this core pure? | `ref effects <dll>... --type 'App.Core.*' --pure` |
| Which side effects does this change add? | `ref effects <new.dll> --since <old.dll>` |
| Which API does this package have? | `ref api <package> <version> --type '*Client*'` |
| What changed between two versions? | `ref api <package> <new> --since <old>` |
| What changed between two builds: DLLs, packages, or folders such as what runs on a server and what was built? | `ref diff <old> <new>` (alias `dif`) |
| What does an update of a package really change? | `ref diff <package> <old version> <new version>` |
| Which version does this project resolve? | `ref packages <project> --package '<package>'` |
| Why is this package here, and in which projects? | `ref why <package>` in the folder of the repository, or with `<project>` behind it |
| Which packages and version pins are unused, or set for too many projects? | `ref unused` |
| Which packages, tools and SDKs are outdated? | `ref outdated` |
| Which warnings are there, and who reports each: the build or Rider? | `ref warnings`, for changed files `ref warnings --files <file>...` |
| Which `#pragma`, `NoWarn` and other suppressions can go? | `ref suppressions` |
| Bring the files I changed into the repository's style | `ref cleanup <file>...` |
| Which methods are dead, which DI registrations are traps? | `ref shapes <dll>...` |
| Do layers or namespaces reach where they must not? | `ref layers <dll>... --forbid 'From=>To' --cycles`; for packages and projects `ref check --forbid-package '<glob>'`, which reads every project of the solution or folder |
| How do the namespaces depend on each other, as a picture? | `ref layers <dll>... --mermaid`, and with `--depth 2` when it is too much to read |
| What is in this DLL, and does it use reflection? | `ref assembly <dll>`, `ref reflection <dll>` |
| Which DLL did the running process load, and from where? | `ref processes`, then `ref runtime --pid <pid>` |
| Does it work as Native AOT? | `ref aot publish <project> --output <dir>` tries it; `ref aot inspect <dll>` only finds hints |
| Which SDK does this folder select, and why? | `ref sdk` |

## Reading an answer

- **Exit status:** 0 is a clean answer, 1 means that something you asked to forbid or find was found, 2 means that the
  check could not run. Treat 2 as no answer, also when the output lists something. Two commands read the other way:
  `ref why` ends with 0 when it found a path and with 1 when there is none (2 when none has it and one
  project could not be read), and `ref aot publish` with 1 when the publish failed. `ref diff` ends with 0 also when it found differences: then
  `data.isEmpty` is `false` in the `--json` report.
- `diff` compares what the compiled methods do, without the source. Give it two Release builds or two Debug builds: of one
  each it lists no changed method bodies, and says so.
- `restore-required` or `Not restored: A`: run `dotnet restore` with the path of that project and ask again.
  `ambiguous-target`: pick one with `--framework`.
- `effects`, `shapes`, `layers` and `unused` read compiled output, so build first; an old DLL gives an old answer.
- `--json` gives a report to parse.
- Say what the answer covers: the DLL, project, version or time window it was about.

## A wrong result, a crash, a hang

Reproduce it first, with the smallest input that still fails, and change one thing at a time: the input, the setting,
the configuration (Release against Debug), the version. A guess counts once a run confirms it.

- **It hangs.** Look at what every thread waits for (both tried with a deadlock on macOS and .NET 11, 2026-12-22):

  ```sh
  dotnet tool exec dotnet-stack -y -- report -p <pid>   # a managed process
  sample <pid> 2                                        # a Native AOT process on macOS: thread names, file and line
  ```

  Threads that sit in `Monitor.Enter` wait for each other's lock; one in `Task.InternalWaitCore` blocks on async work
  (`Wait`, `.Result`, `GetResult`). `dotnet-stack` cannot connect to a Native AOT process.
- **It is flaky.** Ask `ref effects` which statics, files and clock the test and its subject touch.
- **The wrong version seems to run.** `ref runtime` shows the loaded DLL and its directory, `ref why` how it got into
  the graph.
- **A diagnostic is missing or misleading.** Run the checker on one input that must report and one that must not. For
  an analyzer from a package, `ref packages <project> --package '<package>' --assets --json` lists its DLLs. When
  `analyzerAssetsRecorded` is false, restore with `--force -p:RestoreEnableAnalyzerAssets=true` first.

## A package's API

The package decides, not the docs and not memory: on 2026-11-29 the Microsoft Learn pages for System.CommandLine were
181 to 465 days older than its newest version.

- Read the version the project resolves. When you choose one, take the newest stable version on nuget.org; a GitHub
  "latest release" can be years old.
- Names are metadata names: `+` joins nested types, and ``Option`1<T>`` is a generic type. `[experimental <ID>]` and
  `[obsolete: …]` in front of a member are what the compiler will report.
- The list says what exists, not how it behaves. When the docs disagree, name the page, its date and the version's.
- A Roslyn analyzer or generator pins `Microsoft.CodeAnalysis.*` to the compiler of the SDK that loads it, not to the
  newest version: with SDK 11.0.100 that is 5.12.0. The compiler skips a newer one with warning CS9057, so a build
  that passes doesn't show that the analyzer ran.
- [ANcpLua/dotnet-api-notes](https://github.com/ANcpLua/dotnet-api-notes) keeps the API of `System.CommandLine`
  and `MSTest.TestFramework` as text a web chat can read, under
  `https://raw.githubusercontent.com/ANcpLua/dotnet-api-notes/main/packages/<package>/`: `sourceapi.md` for the newest
  stable version only, `CHANGES.md` for what changed on the way there, and `microsoftlearnmcpdocumentation.md` for the
  Learn pages that are older than the package and the names in them that are gone. For another package compare the date
  on nuget.org with the documentation's. For it, or an older version, mark each API name you give as unverified until
  somebody ran `ref api <package> <version>`.

## Working on a solution

- `ref cleanup` takes only the files you name. `jb cleanupcode` on the solution rewrites every file, also the ones
  another agent is editing. Exit status 1 names files that changed besides yours.
- Before you call a `Rider only` finding real, read the header of `ref warnings`: it names known false reports of the jb
  version and what a project's `NoWarn` hides.
- `ref outdated` only lists. Raise a version where its row says it is pinned, then run the repository's gate.
- `ref warnings` and `ref suppressions` build the solution. On a Mac shared with other agents, run them as `heavy ref …`.
