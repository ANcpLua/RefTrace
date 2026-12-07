# RefTrace

The .NET tool `RefTrace` (command `ref`). `README.md` describes its commands, `docs/REFERENCE.md` the
technical reference and the source layout.

- Try your changes with the working tree: `dotnet run --project src/RefTrace.Cli -- <command> …`, or
  `make audit` to run `review` on this repository's packages. An installed `ref` is a published release,
  not your changes, so the debug-trace skill's advice to use the installed or pinned `ref` doesn't apply here.
- `dotnet-tools.json` pins only InspectCode (`jb`). Don't add RefTrace to it: every release would need a
  manual commit to raise the pin, and `dotnet tool run ref` would start that release instead of your changes.
- Gate: `make check` runs the Release build, the .NET tests, the Python tooling tests and InspectCode.
- `main` takes changes only through a pull request; a GitHub ruleset refuses a direct push. This
  repository is the claude.ai marketplace of the debug-trace plugin, and claude.ai syncs it when a pull
  request merges (3 s on 2026-12-01), not on a push (`e212ccf` was not synced 15 minutes later).
- Whoever merges tells Alexander at once, because open sessions keep the old plugin until they
  restart; new sessions load the new version. `/reload-plugins` did not switch a running session to
  a new synced version on 2026-11-28 nor on 2026-12-07 (Claude Code 2.1.337). Then run `git pull --ff-only` in `~/RiderProjects/RefTrace`:
  agy reads the debug-trace skill from that clone's files through `~/.gemini/config/skills.json`
  (read 2026-12-05). For the same reason, work on a branch in a worktree and leave that clone on a
  clean `main`.
- Gemini Web has no marketplace sync (2026-12-06). A merge that changes `plugins/debug-trace/skills` runs
  `.github/workflows/gemini-web-export.yml`; its `gemini-web-skills` artifact holds `debug-trace.zip` for
  Gemini Web's More > Replace skill. It uses the exporter of `ANcpLua/claude-skills` at the commit in
  `EXPORTER_SHA`; raise that pin when that exporter changes.
  Measured 2026-12-06: Replace skill took that `debug-trace.zip` (run 47664134129) although the upload
  dialog lists only PDF, CSV, PY, TXT and MD files and folders, kept one copy and showed `SKILL.md` as on
  `main`.
- Releases follow `docs/PUBLISHING.md`.
