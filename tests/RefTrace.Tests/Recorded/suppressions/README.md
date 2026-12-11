# Recorded report of jb for `ref suppressions --measure`

`copy.jb.sarif` is what `jb inspectcode` (JetBrains.ReSharper.GlobalTools 2026.3.1, SDK 11.0.101) reported for the
copy that `ref suppressions --measure` makes of the solution in `SuppressionsBuildTests`, recorded on 2026-12-11:
the solution's files with both `// ReSharper disable once RedundantCast` comments of `Lib/Worker.cs` (lines 34
and 36) replaced by `//` and both keys of `.editorconfig` (lines 4 and 6) commented out with `# `. Only the
copy's folder was renamed to `/repo`; the test puts the folder of its own copy there. `SuppressionsBuildTests`
runs the real build and hands this report back in place of jb, so a change in jb's format shows up as a failing
test once it is recorded again.

jb reported four warnings: `RedundantCast` at `Lib/Worker.cs:35`, which the first comment silenced, and at
`Lib/Lowered.cs:5`, which the Rider key silenced; `CA1822` at `Lib/Lowered.cs:5`, its copy of the analyzer's finding,
which counts for no ReSharper comment; and `PartialTypeWithSinglePart` at `Lib/Worker.cs:5`, which nothing silenced.

To record again, write the files of `SuppressionsBuildTests.Sample` to a folder outside any repository, with
the shared rule set at the absolute path that its `Directory.Build.props` names, add a tool manifest that pins
jb, make the replacements above, and run in that folder:

```sh
dotnet build Sample.slnx
dotnet tool run jb -- inspectcode Sample.slnx --no-build --no-updates --no-swea --severity=WARNING \
  --format=Sarif --output="$PWD/../copy.jb.sarif" --dotnetcoresdk=11.0.101 \
  "--disable-settings-layers=GlobalAll;GlobalPerProduct;SolutionPersonal;ProjectPersonal" \
  "--properties=TreatWarningsAsErrors=false;WarningsAsErrors=;CodeAnalysisTreatWarningsAsErrors=false;MSBuildTreatWarningsAsErrors=false;MSBuildWarningsAsErrors="
```

Then replace the folder's `file://` URI in `originalUriBaseIds` with `file:///repo/`.
