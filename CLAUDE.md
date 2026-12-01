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
- Releases follow `docs/PUBLISHING.md`.
