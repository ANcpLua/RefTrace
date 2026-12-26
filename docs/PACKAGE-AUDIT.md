# Package reviews

Use the installed `ref` command from the project or repository you want to inspect:

```sh
ref review . --catalog-only --refresh
ref review MyApp.csproj --package 'NuGet.*' --refresh
ref review MyApp.csproj --offline --json
```

A project input reviews its restored package graph. A directory reviews all discovered
projects, across every recorded target. RefTrace evaluates each project's assets path
through MSBuild and verifies the recorded project identity. Restore missing or stale
inputs yourself; review does not run restore/build targets or change package pins.
A failed project evaluation stops before package collection and returns a structured error.

The Python collector and default probes ship in the tool package. It requires **uv and
Python 3.14** already installed; review does not download a Python interpreter or install
Python packages. Only configured decompilation probes need **ilspycmd** on PATH. There
are no third-party Python dependencies. The source checkout uses `uv.lock` for its test
environment. `make audit` and `make audit-catalog` build the working tree and run the same command
with that build.

Each run writes a new directory under the input's `artifacts/.package-audit/`, or the new
folder supplied with `--output`. The evidence contains unpacked packages, decompiled types and
upstream source files. The .NET SDK leaves folders whose name starts with a dot out of a
project's default items; anywhere else below a project directory, it would compile these `.cs`
files into that project on its next build. Keep an `--output` folder outside project
directories, or give it a name that starts with a dot. Downloads are cached in
`artifacts/package-audit-cache/`. `inputs.json` records project paths, evaluated assets
paths and SDK versions. `report.json` (saved-report schema 2) records origins, current and
candidate versions, listing status, tools, timestamps, checksums and evidence paths.
The command's JSON summary uses the CLI schema-2 envelope and links to this report.
Per-package failures remain in the report and cause exit 1. Missing tools, invalid input,
or failure to produce a report cause exit 2. Existing output directories are rejected.

`--catalog-only` checks versions without downloading package/source/DLL evidence.
`--package` is a case-insensitive ID glob. `--offline` uses only cached inputs and fails
on a cache miss. It still evaluates local projects and invokes local tools. `--refresh`
fetches remote inputs again; it cannot be combined with `--offline`. Otherwise mutable
metadata is cached for one hour and versioned package/source bytes are reused. Original
retrieval times are retained so a cache hit is not presented as a new fetch.

## What is compared

| Evidence | Meaning |
| --- | --- |
| Each restored assets target | Actual direct/transitive package coordinates, including custom output layouts |
| The nearest global.json for each project | Explicit MSBuild SDK package pins |
| NuGet service index, flat container and registration | Available versions, whether a candidate is listed and when it was published |
| `ref versions` | NuGet's version ordering, including numeric prerelease identifiers, and the rule for what counts as newer |
| Catalog SHA-512 and downloaded archive | Package bytes match the feed's recorded digest |
| `ref assembly --type '*'` | Static references and declared public/protected API signatures |
| Signature diffs | Added/removed types, members and assemblies, including same-name overload changes |
| Optional ILSpy output and diffs | Decompiled implementations of configured types |
| Configured source files at the nuspec commit, or at a configured release tag | Exact upstream files requested in the probe configuration |

Full reviews collect package evidence for direct dependencies and changed transitive
candidates. Unchanged transitives retain catalog evidence. For API signature inspection
(`ref assembly --type '*'`), reference assemblies (`ref/`) are preferred, then the newest
supported library target (`lib/`). For ILSpy decompilation of configured `types` on the package's
main DLL (`<package>.dll` only, `tooling/reftrace_audit/inspect.py`), the newest
supported `lib/` implementation DLL is preferred (`implementation_assembly` in
`tooling/reftrace_audit/nuget.py`), falling back to the selected `ref/` DLL only when no
matching `lib/` DLL exists. Each selected asset and framework
is recorded. A signature difference is evidence to review, not a binary/source compatibility
verdict. Inherited members, nullable/custom-attribute semantics and all target frameworks
are not expanded by the signature comparison.

Default probes come from `tooling/audit-probes.json` in this source tree and are bundled
with the installed command. Supply your own file with `--probes /path/probes.json`:

```json
{
  "Example.Package": {
    "types": ["Example.PublicType"],
    "sourceFiles": ["src/Example/PublicType.cs"]
  }
}
```

Packages without probes still receive package and metadata evidence; that does not mean
source or implementations were reviewed. Missing configured source or decompilation tools
remain failures. Source files are read at a commit, which cannot change.

A package whose nuspec names no GitHub repository commit (missing commit, or a commit on a
non-GitHub host) can name a release tag instead. TraceEvent's nuspec names none, so its probe has:

```json
"sourceRelease": { "url": "https://github.com/microsoft/perfview", "tag": "v{version}" }
```

Review resolves the tag of each reviewed version, such as `v4.0.2`, to its commit through the
GitHub API, so a new version needs no new entry. The tag lookup is cached for one hour like
other release metadata; the files are then read at the commit. Such a file has the status
`retrieved-at-release-tag`, and `evidence.json` labels the source as not declared by the nupkg.
A tag names the released upstream revision, not the commit the package was built from, so
`sourceRelease` also records the commit in the main assembly's informational version and
whether it matches. As of 2026-11-30 they match for TraceEvent 4.0.0 (`10e5d271`). TraceEvent
4.0.2 names `953d16b7`, which is not in the public repository; its tag points to `ea4e78e0`.
A tag that does not exist, or a failed lookup, leaves the source incomplete. Do not replace
missing source with a branch, which moves.

## Minimum publish age

NuGet 8.0 (SDK 11.0.100) lets `nuget.config` give a package source a minimum publish age
(`minPublishAgeHours`) and exempt package ID patterns (`minPublishAgeExceptions`). Review
reads both with `NuGet.Configuration` 8.0 from the configuration that applies to the
input's directory, the same files restore reads, for the source it queries:
`https://api.nuget.org/v3/index.json`. For every newer candidate it compares the
registration's `published` date with `collectedAt` and reports one result:

| Result | Meaning |
| --- | --- |
| `younger-than-minimum` | Fewer hours have passed since publication than the source's minimum |
| `old-enough` | The minimum has passed |
| `excepted` | A `minPublishAgeExceptions` pattern matches the package ID; the pattern is shown |
| `no-minimum` | The source is configured without a minimum (or with `0`) |
| `source-not-configured` | No enabled source in the configuration has the nuget.org URL |
| `publish-date-missing` | The registration gave no usable publish date; nothing is assumed |

The summary names the source, its minimum, the exception patterns and the configuration
files. A young candidate is a finding, not a failure, and does not change the exit code.

`NuGet.Configuration` provides the configured hours and the exception matching. It does
not provide NuGet's eligibility decision, which lives in the package-selection code of
`dotnet package add` and `dotnet package update` and is not a RefTrace dependency. Review
therefore applies the documented rule (a version qualifies once the minimum has passed
since its publish date) to nuget.org only. It does not evaluate other configured sources,
one of which can make the same version eligible, and it does not apply Package Source
Mapping, which can remove nuget.org from consideration for a package.

## Choosing an upgrade

A stable version is compared with stable releases, a prerelease with prereleases too, as
`dotnet list package --outdated` and `ref outdated` do; `--prerelease` compares every version with
prereleases, so that a newer listed prerelease can be selected for a stable version. An old
preview does not replace a newer stable version. Transitive candidates are findings; update their owning direct dependency before
considering explicit overrides. After changing pins, run the repository's build/tests,
collect a new review and inspect the packaged application.

RefTrace owns NuGet comparison and metadata decoding; Python handles network/filesystem
collection. The command produces evidence. The reusable modernization task in
[async and threading](ASYNC-THREADING.md) tells an agent how to verify and apply changes.
