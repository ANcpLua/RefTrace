---
type: prd
status: agreed
date: "2026-12-10"
owner: "Alexander (ancplua)"
---

# Diagnostics coding agents can see and trust

For the agents that build these commands into RefTrace and the agents that use them: what `ref`
gains, why, what depends on what, and what counts as done. Details only an implementer needs (the
`--json` schema, every option) go into a feature spec, `docs/specs/ref-warnings.md`, if the
implementer wants one.

## Problem

Two engines judge a .NET solution. The build reports the compiler's diagnostics and those of the
analyzers it loads (the SDK's CA and IDE rules, analyzer packages); Rider reports its own inspections,
which `jb inspectcode` runs without Rider. A coding agent sees what `dotnet build` prints. Rider's
findings stay in an IDE no agent runs, so they pile up unseen:

- nami at `4ad5853`, 2026-12-09: the build reports 0 warnings, while `./eng/inspect.sh` (jb 2026.3.1)
  reports 156 warnings and 593 notes. nami's gate (`./eng/build.sh Check`) and its CI do not run that
  inspection. Before that run, nami's stored inspection record (`./eng/diagnostics.sh`) showed
  0 warnings, because the run it recorded had ended with exit status 2.
- The owner reports (2026-12-09) that agents on an earlier product ignored analyzer warnings for
  months because they never saw them, and that fixes applied by hand afterwards rewrote history and
  confused every agent working on it. Fixes also ping-pong: a fix for one engine's rule makes the other
  engine warn, between Rider's rules and Microsoft's analyzers. Many default rules serve enterprise
  conformance rather than code an agent should write, and several fixes exist only as IDE
  refactorings that an agent cannot apply.

Pinned versions drift the same way. Until 2026-12-09 nami, RefTrace and ancplua-fprog pinned jb
2026.3.0.2, although 2026.3.1 had shipped on nuget.org on 2026-12-07; nami pinned MSTest.Sdk 4.5.2
after 4.5.3 (2026-11-11); and nami's root `dotnet-tools.json`, added 2026-11-28 with RefTrace in it,
was never read, because dotnet stops at `.config/dotnet-tools.json`, which sets `isRoot`. A check by
hand found all three on 2026-12-09, and they were raised the same day; `dotnet list package
--outdated` reports none of them.

The standalone `why` command (private repository `ANcpLua/why`, Python, written 2026-11-27) answers
these questions today: which engine reports each warning, which pins and packages are outdated, and a
Rider cleanup limited to named files. It runs only where it was installed by hand, uses whatever
global jb that machine has, reads every Rider settings layer, and asks the network, so the same commit
can get a different answer on another machine or another day. Its version check overlaps `ref review`,
and its name collides with `ref why`.

## Goals

The owner set these on 2026-12-09.

- **G1** Agents see every finding of the build and of Rider before they push, each labelled with the
  engine that reports it, without Rider running. Reached when `ref warnings --files` reports the
  findings of one changed file of nami within 30 s with a warm cache (13 s measured on 2026-12-09,
  38 s with a cold one; the threshold is the implementing agent's, from that measurement).
- **G2** One answer per commit. No warnings means nothing to do; reported warnings get fixed, and a
  fix never starts a cycle between Rider's rules and Microsoft's analyzers. Reached when, on the
  shared rule set, a run, a fix of everything it reported and a second run report nothing new, and
  when the Mac and CI report the same findings for one commit: the same rule, file (relative to the
  solution), line and message.
- **G3** Only rules worth an agent's fix are on: rules that catch defects or push toward unions and a
  functional style; rules kept for enterprise conformance or taste are off, and every enabled warning
  can be fixed by editing text. Reached when each enabled rule of the shared rule set names its text
  fix.
- **G4** One tool, installable anywhere through `dotnet tool`: macOS, CI runners and cloud sessions.
  Reached when `dotnet tool restore` with RefTrace in a repository's manifest gives all of it on an
  Ubuntu CI runner.
- **G5** Keeping the engines current takes no hand edits. Reached when `ref outdated` names every
  outdated pin of the .NET SDK, jb and RefTrace, and the jb update it prints, applied by a scheduled
  job, keeps jb at Rider's version (the job itself lives in the developer machine's setup).

- **G6** A gate's "zero warnings" means zero: every suppression that stays says why, and when it can go
  (owner, 2026-12-11). Some suppressions are unavoidable while an upstream issue exists, others go with a
  refactor, and planning predicts when each can go. Reached when `ref suppressions --gate` passes on a
  repository only when each suppression it measures silences a warning or an error and each one carries an
  annotation that the tool checked, and fails on one whose trigger is met.

## Non-goals

- A human interface. The users are coding agents; a human interface comes once agents use it without
  trouble (owner, 2026-12-09).
- `why`'s fixer loop, which alternated `dotnet format` and `jb cleanupcode` to catch fixes that undo
  each other. Neither fixer renames symbols, and its one run on real code found no loop (the
  transcripts of the sessions that wrote `why`, 2026-11-27). G2's check on the rule set takes over
  that guard.
- Pruning test suites, a scheduled sweep of version checks across repositories, and an audit of the
  agents' own instructions: separate work after this port (owner, 2026-12-09).
- Rider settings saved on one machine deciding what counts as a warning: the rules travel with the
  repository (G2).
- Rider's built-in MCP server (`get_file_problems` in Rider 2026.3.1's `mcpserver-plugin`): it needs
  Rider running, so it cannot serve cloud sessions or CI (owner, 2026-12-09).

## Users

- Coding agents in a terminal: Claude Code sessions, local and in the cloud, and Gemini through the
  agy CLI. They run `ref` from a shell and read its text or `--json` output.
- Repository gates and CI runners: `make check`, `./eng/build.sh Check` and GitHub Actions on Ubuntu.

## Requirements

| ID  | The product must | Serves | Spec |
| --- | --- | --- | --- |
| R1  | `ref warnings [SOLUTION]` lists every warning and error of the build and of Rider (`jb inspectcode`), each marked build only, Rider only, or both (the same rule at the same file and line from both engines), and each id with its source: compiler, SDK analyzer, analyzer package or Rider inspection. | G1 | optional: `docs/specs/ref-warnings.md` |
| R2  | `ref warnings --files FILE...` limits the report to the named files, given relative to the current folder or absolute. | G1 | same |
| R3  | `ref warnings --gate` prints only what fails the gate, in a stable order: the same findings for the same commit on every machine. Every mode exits 2 when a check could not run, else 1 on any warning or error, else 0; notes and suggestions do not fail. | G2 | same |
| R4  | `ref warnings` runs the jb the repository pins in its tool manifest (`--gate` exits 2 without one; other modes use the global jb and say so) and the SDK its `global.json` pins. Rider's team-shared settings layers count, its personal and global layers are off. It uses no network, so a run with the network off gives the same result. It prints the versions and settings it used. | G2 | same |
| R5  | `ref warnings` keeps the behaviour listed under "Parity: warnings". | G1, G2 | same |
| R6  | `ref outdated [SOLUTION]` lists newer versions of packages, local tools, `global.json` MSBuild SDKs and the `global.json` .NET SDK, and tool manifests dotnet never reads together with their tools, with the behaviour under "Parity: outdated". It is the one version check, so `ref review` reuses it instead of keeping its own. | G4, G5 | none |
| R7  | `ref cleanup FILE...` runs `jb cleanupcode` on the named files and no others, with the behaviour under "Parity: cleanup". It applies the text fixes that G2 asks for without touching another agent's files. | G1, G2 | none |
| R8  | One shared rule set, kept in ANcpLua.NET.Sdk's `.editorconfig` files, configures the compiler, the analyzers and Rider; it follows G3, one engine owns each concern, and a repository can use it without the rest of the SDK. Where a rule exists both as an analyzer and as a Rider inspection, the analyzer owns it and the inspection is off, because analyzers also reach language servers and every build. | G2, G3 | to write in ANcpLua.NET.Sdk; it settles how a repository includes the files |
| R9  | `ref outdated` reads Rider's version (from `Rider.app` on macOS when present) and the jb versions installed and pinned, and prints the exact `dotnet tool update` that brings jb to Rider's version, precise enough for a scheduled job to apply. Without Rider it says so and skips the comparison. | G5 | none |
| R10 | After R8, compiler and analyzer findings appear while an agent edits: through `ref warnings --files`, or through a language server that works with the shared rule set. csharp-ls (a .NET global tool) is a candidate; built on the compiler, it shows compiler and analyzer findings, never Rider's, which come from R2. Language servers wait for R8 because the C# ones available were stale (owner, 2026-12-09). | G1 | none: evaluation first |
| R11 | Each repository's gate runs `ref warnings --gate`: in RefTrace and ancplua-fprog in place of their own InspectCode step, in nami, whose gate has none (its lane `./eng/inspect.sh` runs by hand), as a new step. It is switched on in the same change that fixes the repository's last finding, so the gate is never red on `main`, and after the gate time with it has been measured. | G1, G2 | none |
| R12 | Once R1 to R7 pass the parity lists, the standalone `why` is removed: its install, its agent skill and the links to it. | G4 | none |
| R13 | Every `ref` command passes or fails with the exit codes of R3, with no pass that carries diagnostics; each finding or stale result it mentions is printed in its own output, a stale result with its age. On 2026-12-09 nami's gate printed `PASS WITH DIAGNOSTICS ... (7 diagnostic lines)`, and the agent reading it reported a pass. The seven lines were the gate's own build output, which it counts in its log: IL2104 and IL3053 for DuckDB.NET.Data, and five lines of Apple's toolchain at the NativeAOT link (found on 2026-12-10; CI on Linux counts 2). They were not the records of its inspection lanes, as this requirement first said. Lines from outside a repository's code count like any other. A toolchain line is fixed at its cause, in the build's configuration. A dependency's line that no change to the repository removes is accepted by assembly and version in one place the gate reads, is printed as accepted, and counts again when the version changes. Every other line fails the gate. | G1, G2 | none |
| R14 | `ref suppressions [SOLUTION]` lists every suppression of the solution (`#pragma warning disable`, `[SuppressMessage]` and `[UnconditionalSuppressMessage]` also as assembly attributes, `// ReSharper disable` comments, `NoWarn` entries, keys of the repository's rule files that set a rule lower than the shared rule set, and the entries of an `accepted-warnings.json`) with what each silences, by ID and place: the compiler's suppressed diagnostics and what `NoWarn` silenced in one build, ReSharper comments and lowered keys by removal in a copy with `--measure`. Each is dead, fixable, unannotated, ready, refactor or unavoidable, and the output says in a line what each class means and what to do next; refactor and unavoidable come from an annotation next to it in one grammar for every form. An unavoidable one names triggers checked offline (package, tool and SDK versions against the suppression's own projects, target frameworks) or with `--online` (issues), and a refactor names the issue or pull request that tracks its change. It names the narrowest scope that holds what a suppression silences, and the narrower form when it reaches further, and it lists first what the branch added since the default branch. `--gate` fails on the first four, with the exit codes of R3, and fails closed: no suppression of these forms passes unexamined with exit 0, generated code and files no build compiles included; a warning that the compiler names as suppressed by something it did not read fails; and what the run did not execute (an engine, a step, an `#if` branch) is "not measured", never "dead". `--measure` changes no byte of the copy beyond the suppressions it comments out. | G6 | none: `docs/REFERENCE.md` has the details |

### Parity

The behaviour `why` has at its commit `02e5e9c`, pinned there by 51 tests in `tests/test_why.py`.
`ANcpLua/why` is private, so this list is the contract; step 1 copies the inputs it needs (build logs,
SARIF, `dotnet list package` JSON) into RefTrace's tests.

**Warnings (R5)**

- It writes nothing into the solution: its diagnostic build goes to a folder of its own, deleted when
  the run ends.
- It parses the build's diagnostics, located, project-level and tool-level, and a diagnostic repeated
  for each target framework counts once. It parses InspectCode's SARIF, and names the source of each
  id prefix (CS, CA, IDE, IL, SYSLIB, NETSDK, NU, MSB; anything else is an analyzer package).
- IDE1006 and Rider's `InconsistentNaming` at the same file and line share one row; Rider's built-in
  naming rules seen in its findings are named once.
- Notes for known false findings of jb versions, with their YouTrack ids: below 2026.3.0.1,
  RSRP-505432 (C# 15 `closed` types); below 2026.3.1, RSRP-505479 and RSRP-505485 (CS8655 on switch
  expressions over unions, reproduced with SDK 11.0.101 on 2026-12-09).
- A note when jb and Rider are different versions, and when Rider cannot resolve names that the build
  compiles because the solution's own `bin` and `obj` are stale.

**Outdated (R6)**

- Pins come first; a version outdated in several projects is one row, and one pinned in several files
  names the files.
- A prerelease pin is compared with prereleases too; versions order by NuGet's rules.
- The `MSTest.*` and `Microsoft.Testing.*` packages that MSTest.Sdk adds fold into one line that says
  to raise MSTest.Sdk.
- A restore that fails inside `dotnet list package` exits 2 with its error quoted. An evaluation
  agent found on 2026-12-09 that `why` hid it; fixed in `02e5e9c`.

**Cleanup (R7)**

- `--include` paths relative to the solution folder; default profile
  `Built-in: Reformat & Apply Syntax Style`, which keeps member order and usings;
  `Built-in: Full Cleanup` on request.
- Another file changed while jb ran is named, exit 1; build output in `bin` and `obj` does not count.
- A file outside the solution folder, or a project given instead of a solution, is refused.

## Constraints

- Global tools come from three owners, brew, mise and `dotnet tool`, each with a declarative
  manifest: no new wrapper, tool manager or Python dependency (owner, 2026-12-09). RefTrace is a
  `dotnet tool` (package `reftrace`, 0.15.0 on nuget.org on 2026-12-09); csharp-ls 0.29.0 is one too.
- jb runs on Linux CI: ancplua-fprog's `check.yml` runs `make tools` and `make inspect` on
  `ubuntu-latest`, and its run at `fbcbecb` passed (read 2026-12-09).
- jb 2026.3.1 has the same command-line options as 2026.3.0.2 and the same 3,232 inspections with the
  same default severities (both `--help` outputs and `--dumpIssuesTypes` compared on 2026-12-09), so
  `--include` and `--disable-settings-layers` are available for R2 and R4.
- `main` of this repository takes pull requests only, and releases follow `docs/PUBLISHING.md`.
- Rider itself is updated through JetBrains Toolbox on the developer's machine; RefTrace can only
  report its version.

## Order of work

Only these dependencies hold; anything else can run in parallel.

- R12 (removing `why`) needs R1 to R7 released and passing the parity lists, because agents use `why`
  until then.
- Fixing a repository's warnings needs R8, so no agent fixes a warning that the curated rule set then
  turns off.
- R11 in a repository needs its gate time measured and its warnings fixed; it is switched on with the
  last fix, so the gate is never red on `main`.
- R10 needs R8 (owner, 2026-12-09).

A useful first slice is R1 to R5 and R13, released, with `--files` measured on nami and
ancplua-fprog against G1's threshold: from then on every agent can run `ref warnings`, anywhere. R8
can start at the same time. nami comes first among the repositories, because its 156 warnings are
measured; the others follow one at a time.

## State of the work

What has shipped, with the release that carries it and the date. `status` above stays `agreed` until all of it has.

- **R1 to R5 and R13**, `ref warnings`: RefTrace 0.16.0 (2026-12-09, pull request 23). G1's threshold holds: one
  file of nami took 17 s and 21 s with jb's cache filled, and 286 s on the first run (measured 2026-12-09).
- **R6 and R9**, `ref outdated`: RefTrace 0.17.0 (2026-12-10, pull request 24). The "Parity: outdated" list
  is pinned by `OutdatedCommandTests`, with output of the real commands under
  `tests/RefTrace.Tests/Recorded/outdated`. R6's
  one version check is one rule in one place, `ReleaseCatalog`: a stable version is compared with stable
  releases, a prerelease with prereleases too. `ref versions`, which `ref review` calls for every package, and
  `ref outdated` both ask there; `--prerelease` on each compares every version with prereleases, which is what
  `ref review` did for all versions before. Beyond the list: a package that MSTest.Sdk adds does not fail the
  run when MSTest.Sdk itself has no newer release, because nothing can be raised then.
- **R7**, `ref cleanup`: RefTrace 0.17.0 (2026-12-10, pull request 24). The "Parity: cleanup" list is pinned by
  `CleanupCommandTests`. It runs the jb the repository pins, with the settings layers of `ref warnings`.
- **R4**, since 0.17.0: `ref warnings` restores the solution and builds it in place before either engine
  starts, so a fresh clone's first run gives the result of every later one. jb's cache belongs to one state
  of the rule files: jb 2026.3.1 kept reporting a CA rule from its cache after the rule was set to `none`
  (measured 2026-12-10), so the cache is emptied when a rule file, a project file or the restore changes.
- **G2 on a solution that treats warnings as errors**, since 0.17.1 (2026-12-10): such a build stops at the
  first project with a warning and never compiles the projects that reference it, so a run, a fix of
  everything it reported and a second run reported new findings. On nami's Release configuration with the
  shared rule set taken in, 0.17.0 listed 24 of 32 findings; the build stopped at the first failing projects,
  and jb does not report IDE0060, IDE0062 and IDE0066. `ref warnings` now runs both engines with warnings left
  as warnings (`TreatWarningsAsErrors=false`, `CodeAnalysisTreatWarningsAsErrors=false`,
  `MSBuildTreatWarningsAsErrors=false`, and an empty `WarningsAsErrors` and `MSBuildWarningsAsErrors`), so the
  first run lists each finding, by its code and as a warning, and it fails the gate as before (R3, R13). A rule
  that a rule file sets to `error` stays an error, and the projects behind it are listed after it is fixed.
  The restore and the build in place run first as the repository runs them and a second time, with these
  properties, only when they fail; what compiles only in that second build is removed with `dotnet clean`,
  because the repository's next build would find it up to date and pass. `WarningsBuildTests` runs the real
  build on a solution that asks for errors in all five ways; `docs/REFERENCE.md` has the measurements.
- **One finding is one row, and what `NoWarn` hides is named**, since 0.18.0 (2026-12-10). Bringing
  ANcpLua.Roslyn.Utilities onto the shared rule set showed four gaps on that day. Rider reports a reference
  in an XML comment that does not resolve under an ID that lists four compiler codes
  (`CS1574,CS1584,CS1581,CS1580`), which was not joined with the build's CS1574, so four findings were listed
  as eight; such a finding now shares the build's row (R1). NETSDK1212 was listed twice, at the SDK's own
  file, because its message has two lines and MSBuild's console prints each line as a diagnostic of its own;
  the build's findings now come from a logger that gets each message in one piece, and a finding that an SDK
  file raises for a project is listed at the project, so the gate prints the same line on every machine (R3).
  Two `NoWarn` entries had hidden four broken references and an ignored property from both engines; the
  header now names the IDs that each project's `NoWarn` holds beyond the SDK's own, as lines that are no
  findings and do not change the verdict, so that R13 holds: a pass still carries no diagnostics, and what
  the run could not judge is said in its own output. And the step's share of a gate had to be measured by
  hand; the header and `--json` now give the wall time of the rebuild, of Rider and of the whole run.
  `WarningsParityTests` reads the engines' output for such a library, recorded under
  `tests/RefTrace.Tests/Recorded/warnings`; `docs/REFERENCE.md` has the measurements.
- **Projects that one engine judges, and compiler errors only Rider reports**, since 0.19.0 (2026-12-11). WP8's
  repositories showed three gaps on 2026-12-10. In ErrorOrX a demo that fails on purpose, listed in the solution
  with its build turned off, gave 9 errors that only Rider reported. jb now leaves out what the solution's build
  skips, and a note names it: `build only` and `Rider only` mean something only for projects that both engines
  judge, and an error that no build of the solution sees is nothing a fix can answer (G2). ANcpLua.Analyzers'
  docs generator, which the build compiles through a test project's reference and the solution does not list,
  was never inspected by Rider; a note names such a project. Both are notes and no findings: what a run did not
  judge is said in its own output (R13), as for `NoWarn`. A compiler error that only Rider reports after a build
  without an error is named as most likely a jb defect (jb 2026.3.1 read `c ? dictionary : [with(comparer)]`,
  valid C# 15, as 9 errors) and keeps failing: Rider shows it, the code has a form both engines read, and the
  same kind of finding was the only sign of the third gap. A project file run with `-c Release` read its
  references' Debug outputs: jb read them in their default configuration despite its `--properties`. jb's
  environment now carries the configuration for a project run alone; for a solution, where jb reads an unlisted
  project in the selected configuration and MSBuild compiles it in its default one, such a project is also
  built in place in the selected configuration (measured on 2026-12-11).
- **Solution-wide analysis**, since 0.17.0: `ref warnings` runs jb with `--no-swea`. Measured on 2026-12-10 on
  nami at `8f3e442` with the shared rule set of R8 taken in (ANcpLua.NET.Sdk 5.0.0), jb 2026.3.1, Debug, each
  run with an empty jb cache: the whole solution gave the same 20 warnings with `--swea` and with `--no-swea`
  (the same rule, file, line and message), in 248 s and 62 s; one file (`src/nami/Tools/ReadTools.cs`) gave
  none either way, in 288 s and 21 s. Rider's `.Global` inspections, which need solution-wide analysis, are
  therefore out of `ref warnings` everywhere. The rule set had already decided that for a file run alone: it
  turns them off, because a run limited to some files cannot reproduce them. A repository on Rider's default
  rules loses what they would report as a warning; on nami's own rules that was 6 of 156
  (`NotAccessedPositionalProperty.Global`, 2026-12-09). With a filled cache the order turns around for the
  whole solution: jb took 62 s without solution-wide analysis and 20 s with it (2026-12-10), since the cache
  holds the solution-wide results. One file with `--files` and a filled cache took 26 s and 27 s on nami
  with 0.17.0, inside G1's 30 s; 0.16.0 took 17 s and 21 s.
- **R11 in RefTrace** (2026-12-11): `make check` runs `ref warnings --gate -c Release` of the working tree
  (`make warnings`, from a copy of the tool) in place of its InspectCode step, on CI on Linux as before. Both
  reported no warning or error, InspectCode at `4cb88c1` and `ref warnings` on the change that switched; the
  gate took 3 min 55 s with InspectCode and 61 s with `ref warnings` on a MacBook Air, jb's cache empty each
  time. InspectCode ran with solution-wide analysis; the `.Global` inspections leave this gate as they left
  `ref warnings` everywhere.
- **R12** (2026-12-10): agents find the three commands through this repository's plugin. The routing that
  the `why` skill gave is a section of the `debug-trace` skill, "Warnings, code style and versions of a .NET
  solution", and its description carries the words that ask for it (pull request 25). It is a section and no
  skill of its own, because that one skill already reaches every place agents load skills from, and a second
  one would need a first upload where no sync exists. After that merge, on the same day, `why`'s install, its
  skill and the links to it were removed from the developer machine's setup, and `ANcpLua/why` was archived;
  its history stays readable there.
- **R14**, `ref suppressions`: shipped in RefTrace 0.20.0 (2026-12-13, pull request 32), with G6 and R14 added to this document on 2026-12-11. Follow-up releases added `fixture:` annotations for test input kept for good (0.23.2, 2026-12-13, pull request 46) and `ref warnings --rider-only` (0.24.0, 2026-12-15, pull request 63; RefTrace's own `make warnings` runs `--rider-only` after its Release build since 2026-12-20). `ref suppressions` is not yet wired into RefTrace's `Makefile` or `ci.yml`. The
  owner tries a new command before its pull request is merged, and that merge is the gate: it then reaches the
  `debug-trace` skill and the developer machine's tools like any other command, with no "experimental" mark,
  which would steer agents away from improving it (owner, 2026-12-11). Pull request 31 was the first version;
  the owner's review of it on 2026-12-11 asked for what each suppression silences by ID and place, where each
  belongs, annotations that the tool checks rather than only finds, the suppressions a branch adds listed first,
  and one line per class in the output, and its successor carries all of it. The measurement rests on the
  compiler: with an ErrorLog, SDK 11.0.101 writes each diagnostic that a `#pragma` or an attribute silences into
  its SARIF log with a `suppressions` entry, so one build measures those and, with each project's `NoWarn`
  emptied, what `NoWarn` silenced. jb 2026.3.1 reports nothing of what a ReSharper comment silences, so
  `--measure` removes the comments in a copy. Pull request 31's version measured with `--measure` on 2026-12-11
  (dead / fixable / unannotated / not judged, a group its successor no longer has): Paperless 3 / 6 / 0 / 4, among them its four CA2000 attributes silencing five
  findings and two `NoWarn` IDs silencing one each; ANcpLua.Analyzers 7 / 0 / 0 / 2, its `// ReSharper disable
  All` among the dead (the RS1041 `NoWarn` was gone by then); ANcpLua.NET.Sdk 0 / 2 / 0 / 0;
  ANcpLua.Roslyn.Utilities 9 / 5 / 4 / 9, the four unannotated ones two IL2057 attributes in a project whose
  build runs no trim analyzer and two CA1849 pragmas in `#if` regions, the nine not judged in polyfills marked
  `<auto-generated />`; dotcov 35 / 1 / 0 / 0, as a hand measurement had found. None of these repositories has an
  annotation yet; bringing them onto `--gate` is the next step, one at a time, as for R11. RefTrace's own gate,
  CI and the `debug-trace` skill take the command in a pull request of their own after the owner's merge: agents
  copy what RefTrace's own gate does, and they would copy a command the owner has not tried (owner, 2026-12-11).

## Risks and open questions

- jb loads the whole solution even with `--include`. One nami file took 38 s cold and 13 s warm
  (2026-12-09); step 1 measures larger solutions and cold caches before G1 counts as reached.
- jb can change its SARIF or command line in a release. `ref warnings` exits 2 when it cannot read
  the result, and the parity tests read recorded SARIF.
- csharp-ls 0.28.0 showed false CS0122 errors after a project-file change until the session restarted
  (2026-11-10), and the Claude Code plugin stayed off since then; 0.29.0 handled a union and a closed
  class on 2026-11-29 but was never tried on a C# 15 repository. R10 tries it only after R8.
- `ref suppressions` does not count Rider severities that a team-shared `.DotSettings` file lowers, nor MSBuild
  properties that switch analysis off or down (`WarningLevel`, `RunAnalyzers`, `AnalysisMode`), which the shared
  rule set's owner decides; it reads keys for many rules at once, code-style severities and `generated_code`, but
  does not measure what they silence (2026-12-11). A global rule file of the repository (`is_global = true`) is a
  rule set of its own, such as the `Default.editorconfig` that ANcpLua.Analyzers generates and ships for its rules:
  its keys count only where the shared rule set decides them higher and the file wins by `global_level`, so a rule
  it turns off that the set leaves to its default does not count. ANcpLua.Analyzers' file (level 50) turns off 46 AL
  rules that the set's (level 13) turns on; a check in its build of the generated file against its source fails
  the copy of `--measure`, so they are not measured (2026-12-11).
- **Q1** Does the agy CLI have a language-server client, so that R10 can serve Gemini as well?
  Unverified; the agent doing R10 settles it by trying.
