# RefTrace, for agy

RefTrace is the .NET tool `ref`. `README.md` lists its commands, `docs/REFERENCE.md` holds the technical
reference and the source layout, and `docs/prd/agent-diagnostics.md` (agreed 2026-12-09; frontmatter date
2026-12-10) plans `ref warnings`,
`ref outdated`, `ref cleanup` and `ref suppressions`, which took over the standalone `why` command: its parity
lists are the behaviour they keep, and its "State of the work" says what is done. `ref warnings` is in since
0.16.0 (requirements R1 to R5 and R13), `ref outdated` and `ref cleanup` since 0.17.0 (R6, R7 and R9;
2026-12-10), and `ref suppressions` since 0.20.0 (R14; 2026-12-13).

agy (Neon, Helium) reads this file; Claude Code reads `CLAUDE.md`, which carries the same facts for Claude.
When a fact here changes, change it in both files.

## Where to work

- Leave the clone `~/RiderProjects/RefTrace` on a clean `main` and work in a worktree
  (`git worktree add ../RefTrace-wt-<topic> -b <branch> origin/main`). agy reads the `ref` skill
  (`debug-trace` until 2026-12-22) from `~/.claude/skills` via `~/.gemini/config/skills.json` (verified
  2026-12-27), where `ref` links into the clone, and Claude Code reads it the same way (since 2026-12-13,
  with `debug-trace@synced` off), so an edit or a branch there changes the skill every open session sees;
  the other Claude surfaces load the account copy.
- Try a change on the working tree: `dotnet run --project src/RefTrace.Cli -- <command> ...`, or `make audit`
  to run `review` on this repository's packages. The installed `ref` is a published release, not your
  change, so the `ref` skill's advice to run the installed `ref` does not hold here.
- `dotnet-tools.json` pins only InspectCode (`jb`). With RefTrace pinned there, `dotnet tool run ref` would
  start a release instead of your change, and every release would need a commit raising the pin.

## Gate

- `make check`: the Release build, the .NET tests, the Python tooling tests (`uv`), `make warnings`, which
  restores the tools (`dotnet tool restore`) and runs `ref warnings RefTrace.slnx --gate -c Release
  --rider-only` on the working tree from a copy in `artifacts/warnings-tool` after `build` compiled Release
  with warnings-as-errors (`Directory.Build.props`) and `EnforceCodeStyleInBuild=true` (`ANcpLua.NET.Sdk`),
  and `make purity`,
  which runs the tool it just built, `effects artifacts/bin/RefTrace.Model/release/RefTrace.Model.dll --pure`,
  over the whole assembly and fails when a tracked `*.cs` file holds `"WD8901`. `ANcpLua.Ward` (installed by
  `ANcpLua.NET.Sdk`) checks the `[Ward.FunctionalCore]` types already in the build. On this Mac run it as `heavy make check`:
  heavy steps take turns in two slots, and exit 75 means try again. A test run that makes no progress for
  five minutes names the tests still running and ends (`tests/RefTrace.Tests/testconfig.json`).
- Warnings: since 2026-12-13 (0.23.1) `Directory.Build.props` names `<Sdk Name="ANcpLua.NET.Sdk" />` once and
  `global.json` pins its version under `msbuild-sdks`. It brings the build defaults, the shared rule set,
  ANcpLua.Ward and the banned-API list (RS0030); `.editorconfig` holds RefTrace's own Meziantou.Analyzer rules
  (`docs/ASYNC-THREADING.md`), and warnings are errors in every configuration. Fix a finding where it is
  reported. A fixture shape the tests read on purpose keeps a `#pragma` around its line, annotated
  `fixture: <reason>`, as the message-less `[Obsolete]` in `tests/RefTrace.LanguageFixture/Stability.cs` does;
  since 0.23.2 `ref suppressions` reports it as `fixture`.

## Landing

- `main` takes changes through a pull request; a GitHub ruleset refuses a direct push. This repository is the
  claude.ai marketplace of the debug-trace plugin, and claude.ai syncs it when a pull request merges
  (3 s on 2026-12-01), not on a push (`e212ccf` was not synced 15 minutes later).
- After the merge, run `git pull --ff-only` in `~/RiderProjects/RefTrace` at once, then remove the worktree
  and the branch. A skill change needs no word to Alexander; a merge that adds commands, agents, hooks or MCP
  servers takes effect in Claude Code only after a restart; name it in your report (dotfiles
  `docs/mac/skills.md`, After a merge).
- Gemini Web has no marketplace sync (2026-12-06). A merge that changes `plugins/debug-trace/skills` runs
  `.github/workflows/gemini-web-export.yml`, whose artifact `gemini-web-skills` holds `ref.zip` for Gemini
  Web's More > Replace skill; the workflow builds it with the exporter of `ANcpLua/claude-skills` at the
  commit in `EXPORTER_SHA`, so raise that pin when the exporter changes. Replacing the skill in Gemini Web
  needs a browser, and agy's `/browser` does not run on this Mac: it starts `chrome-devtools-mcp` with `npx`
  and there is no Node.js here, Chrome's remote debugging is off, and only Alexander can start it
  (`docs/mac/agy.md` in the dotfiles, agy 1.5.31, 2026-12-15). Send that step to a Claude Code session with
  `agent-mail send --request-reply`, a `Report to: @<your-address>` line and the merged commit; it runs the
  `gemini-web-skill-sync` skill. How Gemini Web takes the zip, including the Install it needs after Replace
  and the `gemini-web-skill-sync` automation: `ANcpLua/claude-skills` README, section "Exporting skills for
  Gemini Web".
- Releases follow `docs/PUBLISHING.md`.
