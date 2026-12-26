# RefTrace, for agy

RefTrace is the .NET tool `ref`. `README.md` lists its commands, `docs/REFERENCE.md` holds the technical
reference and the source layout, and `docs/prd/agent-diagnostics.md` plans `ref warnings`, `ref outdated`,
`ref cleanup` and `ref suppressions`; its "State of the work" says what is done.

agy (Neon, Helium) reads this file; Claude Code reads `CLAUDE.md`, which carries the same facts for Claude.
When a fact here changes, change it in both files.

## Where to work

- Leave the clone `~/RiderProjects/RefTrace` on a clean `main` and work in a worktree
  (`git worktree add ../RefTrace-wt-<topic> -b <branch> origin/main`). agy reads the `ref` skill from
  that clone's files: `~/.gemini/config/skills.json` points at `~/.claude/skills`, where `ref` links
  into the clone (read 2026-12-21), and Claude Code reads it the same way, so an edit or a branch there
  changes the skill every open session sees.
- Try a change on the working tree: `dotnet run --project src/RefTrace.Cli -- <command> ...`, or `make audit`
  to run `review` on this repository's packages. The installed `ref` is a published release, not your
  change, so the `ref` skill's advice to run the installed `ref` does not hold here.
- `dotnet-tools.json` pins only InspectCode (`jb`). With RefTrace pinned there, `dotnet tool run ref` would
  start a release instead of your change, and every release would need a commit raising the pin.

## Gate

- `make check`: the Release build, the .NET tests, the Python tooling tests (`uv`), `make warnings`, which
  restores the tools (`dotnet tool restore`) and runs `ref warnings RefTrace.slnx --gate -c Release
  --rider-only` on the working tree from a copy in `artifacts/warnings-tool`, and `make purity`, which runs
  the tool it just built, `effects RefTrace.Model.dll --pure`, over the whole assembly and fails when a tracked
  `*.cs` file holds `"FP0901`. `ANcpLua.Fprog.Analyzers` checks the `[Fprog.FunctionalCore]` types already in the
  build. On this Mac run it as `heavy make check`: heavy steps take turns in two slots,
  and exit 75 means try again. A test run that makes no progress for five minutes names the tests still
  running and ends (`tests/RefTrace.Tests/testconfig.json`).
- Warnings are errors in every configuration. `Directory.Build.props` names `ANcpLua.NET.Sdk`, `global.json`
  pins its version under `msbuild-sdks`, and `.editorconfig` holds RefTrace's own Meziantou rules (`docs/ASYNC-THREADING.md`).
  Fix a finding where it is reported. A fixture shape the tests read on purpose keeps a `#pragma` around its
  line, annotated `fixture: <reason>`; `ref suppressions` reports it as `fixture` since 0.23.2.

## Landing

- `main` takes changes through a pull request; a GitHub ruleset refuses a direct push. claude.ai syncs this
  repository's marketplace when a pull request merges, not on a push (2026-12-01).
- After the merge, run `git pull --ff-only` in `~/RiderProjects/RefTrace` at once, then remove the worktree
  and the branch. A merge that adds commands, agents, hooks or MCP servers takes effect in Claude Code only
  after a restart; name it in your report.
- A merge that changes `plugins/debug-trace/skills` runs `.github/workflows/gemini-web-export.yml`, whose
  artifact `gemini-web-skills` holds `ref.zip`; the workflow builds it with the exporter of
  `ANcpLua/claude-skills` at the commit in `EXPORTER_SHA`, so raise that pin when the exporter changes.
  Replacing the skill in Gemini Web needs a browser, and agy's `/browser` does not run on this Mac: it starts
  `chrome-devtools-mcp` with `npx` and there is no Node.js here, Chrome's remote debugging is off, and only
  Alexander can start it (`docs/mac/agy.md` in the dotfiles, agy 1.5.31, 2026-12-15). Send that step to a
  Claude Code session with `agent-mail send --request-reply`, a `Report to: @<your-address>` line and the
  merged commit; it runs the `gemini-web-skill-sync` skill.
- Releases follow `docs/PUBLISHING.md`.
