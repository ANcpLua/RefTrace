# RefTrace

The .NET tool `RefTrace` (command `ref`). `README.md` describes its commands, `docs/REFERENCE.md` the
technical reference and the source layout.

- Try your changes with the working tree: `dotnet run --project src/RefTrace.Cli -- <command> …`, or
  `make audit-source` to run `review` on this repository's packages.
- `dotnet tool run ref` and `make audit` start the release pinned in `dotnet-tools.json`, not your
  changes. The debug-trace skill tells agents to prefer a repository's pinned `ref`; that holds for
  other repositories, but here it would test the last release instead of your fix.
- Gate: `make check` runs the Release build, the .NET tests, the Python tooling tests and InspectCode.
- Releases follow `docs/PUBLISHING.md`. The version commit leaves the `reftrace` pin at the previous
  release, because CI restores the manifest before NuGet lists the new version; a separate commit
  raises it afterwards.
