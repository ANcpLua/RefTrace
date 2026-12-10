# Recorded output of the two engines

What `dotnet build` (SDK 11.0.101) and `jb inspectcode` (JetBrains.ReSharper.GlobalTools 2026.3.1) gave for
the two small solutions below, recorded on 2026-12-10. `WarningsParityTests` and `WarningsCommandTests` read
the files, so a change in a format shows up as a failing test once they are recorded again. In each file
only the solution's folder was renamed to `/repo`.

| File | What it is |
| --- | --- |
| `sample.build.jsonl` | The warnings of the first solution's build, as RefTrace's logger wrote them: one event per line |
| `sample.sarif` | jb's report for the first solution, without solution-wide analysis |
| `shapes.build.jsonl` | The warnings of the second solution's build: NETSDK1212, whose message has two lines, raised in the restore and in the build, and CS1574 twice |
| `shapes.sarif` | jb's report for the second solution: the two references under the ID `CSharpWarnings::CS1574,CS1584,CS1581,CS1580` |
| `shapes.nowarn.evaluation.json` | MSBuild's evaluation of the second solution's project with `<NoWarn>$(NoWarn);CS1574;NETSDK1212</NoWarn>` added to it |

To record again, create the files of a solution in an empty folder outside any repository (a `global.json`
and an `.editorconfig` further up would change the result), pin jb in a tool manifest there, build this
repository, and run in that folder, with `Sample` or `Shapes` for the name:

```sh
logger=<this repository>/artifacts/bin/RefTrace.BuildLogger/release/RefTrace.BuildLogger.dll
dotnet build Sample.slnx --no-incremental -nologo -v:q -clp:NoSummary -tl:off \
  -p:EnforceCodeStyleInBuild=true -p:NuGetAudit=false -p:ArtifactsPath="$PWD/../recorded-build/" \
  "-logger:RefTrace.BuildLogger.DiagnosticLogger,$logger;$PWD/../sample.build.jsonl"
dotnet restore Sample.slnx -p:NuGetAudit=false
dotnet build Sample.slnx --no-restore
dotnet tool run jb -- inspectcode Sample.slnx --no-build --no-updates --no-swea --severity=SUGGESTION \
  --format=Sarif --output="$PWD/../sample.sarif" --dotnetcoresdk=11.0.101 \
  "--disable-settings-layers=GlobalAll;GlobalPerProduct;SolutionPersonal;ProjectPersonal"
```

For `shapes.nowarn.evaluation.json`, add the `NoWarn` line to `Lib/Lib.csproj` and run the evaluation that
`ref warnings` runs for every project. From its answer the `.globalconfig` candidates of the folders above
the solution's were removed, because they name the recording machine's folders. With that `NoWarn` the build
raised no warning and jb reported no finding.

```sh
dotnet msbuild Lib/Lib.csproj -nologo -v:q -getItem:EditorConfigFiles -getItem:GlobalAnalyzerConfigFiles \
  -getProperty:ProjectAssetsFile -getProperty:TargetFramework -getProperty:TargetFrameworks -getProperty:NoWarn
```

## The first solution

`Sample.slnx`:

```xml
<Solution>
  <Project Path="App/App.csproj" />
</Solution>
```

`App/App.csproj`:

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <Nullable>enable</Nullable>
  </PropertyGroup>
</Project>
```

`.editorconfig`:

```ini
root = true

[*.cs]
dotnet_diagnostic.CA1822.severity = warning
dotnet_diagnostic.IDE1006.severity = warning

dotnet_naming_rule.static_fields_should_have_prefix.severity = warning
dotnet_naming_rule.static_fields_should_have_prefix.symbols = static_fields
dotnet_naming_rule.static_fields_should_have_prefix.style = static_prefix_style
dotnet_naming_symbols.static_fields.applicable_kinds = field
dotnet_naming_symbols.static_fields.required_modifiers = static
dotnet_naming_symbols.static_fields.applicable_accessibilities = private
dotnet_naming_style.static_prefix_style.required_prefix = s_
dotnet_naming_style.static_prefix_style.capitalization = camel_case
```

`App/Worker.cs`:

```csharp
using System;
using System.Text;

namespace App;

public class Worker
{
    private static readonly object Lock = new();

    public string Run()
    {
        int x;
        string s = null;
        const int Cap = 3;
        return (s ?? "") + Cap + Lock + Environment.NewLine;
    }

    public int Twice(int value) => value * 2;
}
```

## The second solution

A library that sets `IsTrimmable` for a target framework that has no trim analysis, and whose XML comments
refer to two names that do not exist.

`Shapes.slnx`:

```xml
<Solution>
  <Project Path="Lib/Lib.csproj" />
</Solution>
```

`global.json`:

```json
{ "sdk": { "version": "11.0.101", "rollForward": "disable" } }
```

`.editorconfig`:

```ini
root = true
```

`Lib/Lib.csproj`:

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>netstandard2.0</TargetFramework>
    <LangVersion>latest</LangVersion>
    <Nullable>enable</Nullable>
    <GenerateDocumentationFile>true</GenerateDocumentationFile>
    <IsTrimmable>true</IsTrimmable>
  </PropertyGroup>
</Project>
```

`Lib/Worker.cs`:

```csharp
namespace Lib;

/// <summary>Does the work. See <see cref="Missing"/> for the rest.</summary>
public class Worker
{
    /// <summary>Runs, like <see cref="Worker.Gone(int)"/>.</summary>
    /// <returns>Always 1.</returns>
    public int Run() => 1;
}
```
