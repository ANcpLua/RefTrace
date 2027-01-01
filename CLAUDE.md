# RefTrace

The .NET tool `RefTrace` (command `ref`). `README.md` describes its commands, `docs/REFERENCE.md` the
technical reference and the source layout. `docs/prd/agent-diagnostics.md` (agreed 2026-12-09; frontmatter date
2026-12-10) plans
`ref warnings`, `ref outdated`, `ref cleanup` and `ref suppressions`, which took over the standalone `why`
command: its parity lists are the behaviour they keep, and its "State of the work" says what is done.
`ref warnings` is in since 0.16.0 (requirements R1 to R5 and R13), `ref outdated` and `ref cleanup`
since 0.17.0 (R6, R7 and R9; 2026-12-10), and `ref suppressions` since 0.20.0 (R14; 2026-12-13).

Claude Code reads this file; agy (Neon, Helium) reads `GEMINI.md`, which carries the same facts for agy.
When a fact here changes, change it in both files.

- Leave the clone `~/RiderProjects/RefTrace` on a clean `main` and work in a worktree
  (`git worktree add ../RefTrace-wt-<topic> -b <branch> origin/main`).
- Try your changes with the working tree: `dotnet run --project src/RefTrace.Cli -- <command> …`, or
  `make audit` to run `review` on this repository's packages. An installed `ref` is a published release,
  not your changes, so the `ref` skill's advice to use the installed or pinned `ref` doesn't apply here.
- `dotnet-tools.json` pins only InspectCode (`jb`). Don't add RefTrace to it: every release would need a
  manual commit to raise the pin, and `dotnet tool run ref` would start that release instead of your changes.
- Gate: `make check` runs the Release build, the .NET tests, the Python tooling tests (`uv`), `make warnings`
  (`build`, `tools`, then `ref warnings RefTrace.slnx --gate -c Release --rider-only` of the working tree
  after `build` compiled Release with warnings-as-errors (`Directory.Build.props`) and `EnforceCodeStyleInBuild=true`
  (`ANcpLua.NET.Sdk`)), run from a copy in `artifacts/warnings-tool`, and `make purity` (the tool
  it just built runs `effects artifacts/bin/RefTrace.Model/release/RefTrace.Model.dll --pure` over the whole
  assembly, and `git grep` finds no `"WD8901` in a tracked `*.cs` file) and `make layers` (the same tool finds no
  two namespaces that need each other). `ANcpLua.Ward` (installed by
  `ANcpLua.NET.Sdk`) checks the `[Ward.FunctionalCore]` types already in the build. On this Mac run it as `heavy make check`: heavy steps
  take turns in two slots, and exit 75 means try again. A test run that makes no progress for five minutes
  names the tests still running and ends (`tests/RefTrace.Tests/testconfig.json`).
- Warnings: since 2026-12-13 (0.23.1) `Directory.Build.props` names `<Sdk Name="ANcpLua.NET.Sdk" />` once and
  `global.json` pins its version under `msbuild-sdks`. It brings the build defaults, the shared rule set, ANcpLua.Ward
  and the banned-API list (RS0030); `.editorconfig` holds RefTrace's own Meziantou.Analyzer rules
  (`docs/ASYNC-THREADING.md`), and warnings are errors in every configuration. Fix a finding where it is reported. A
  fixture shape that the tests read on purpose keeps a `#pragma` around its line, annotated `fixture: <that reason>`, as
  the message-less `[Obsolete]` in `tests/RefTrace.LanguageFixture/Stability.cs` does; since 0.23.2 `ref suppressions`
  keeps it as `fixture`.
- `main` takes changes only through a pull request; a GitHub ruleset refuses a direct push. This
  repository is the claude.ai marketplace of the debug-trace plugin, and claude.ai syncs it when a pull
  request merges (3 s on 2026-12-01), not on a push (`e212ccf` was not synced 15 minutes later).
- Whoever merges runs `git pull --ff-only` in `~/RiderProjects/RefTrace` at once, then removes the worktree and
  the branch: since 2026-12-13
  Claude Code on the Mac reads the plugin's one skill, `ref` (`debug-trace` until 2026-12-22), from that clone through a link in
  `~/.claude/skills`, with `debug-trace@synced` off, and open sessions pick up the edit live; the
  other Claude surfaces load the account copy. A skill change needs no word to Alexander; a merge
  that adds commands, agents, hooks or MCP servers, which load at start, is told to them with a
  restart (dotfiles `docs/mac/skills.md`, After a merge).
  agy reads the `ref` skill from that same `~/.claude/skills` directory via `~/.gemini/config/skills.json`
  (verified 2026-12-27). For the same reason, work on a branch in a worktree and leave that clone on a
  clean `main`.
- Gemini Web has no marketplace sync (2026-12-06). A merge that changes `plugins/debug-trace/skills` runs
  `.github/workflows/gemini-web-export.yml`; its `gemini-web-skills` artifact holds `ref.zip` for
  Gemini Web's More > Replace skill. On the Mac, a Claude Code session with Claude in Chrome runs
  Replace and Install via the Mac skill `gemini-web-skill-sync` (`agy` mails a Claude Code session with
  `Report to:`). The workflow uses the exporter of `ANcpLua/claude-skills` at the commit in
  `EXPORTER_SHA`; raise that pin when that exporter changes.
  How Gemini Web takes the zip, including the Install it needs after Replace and the `gemini-web-skill-sync`
  automation: `ANcpLua/claude-skills` README, section "Exporting skills for Gemini Web".
- Releases follow `docs/PUBLISHING.md`.
