# Recorded output of the two engines

`sample.build.txt` and `sample.sarif` are what `dotnet build` (SDK 11.0.101, on 2026-12-09) and
`jb inspectcode` (JetBrains.ReSharper.GlobalTools 2026.3.1, on 2026-12-10, since `ref warnings` runs it
without solution-wide analysis) printed for the small solution below.
`WarningsParityTests` reads them, so a change in either format shows up as a failing test once the files
are recorded again. Only the solution's folder was renamed to `/repo`.

To record again, create the four files in an empty folder outside any repository (a `global.json` and an
`.editorconfig` further up would change the result), pin jb in a tool manifest there, and run in that folder:

```sh
dotnet build Sample.slnx --no-incremental -nologo -v:q -clp:NoSummary -tl:off \
  -p:EnforceCodeStyleInBuild=true -p:NuGetAudit=false -p:ArtifactsPath="$PWD/../recorded-build/" > sample.build.txt 2>&1
dotnet restore Sample.slnx -p:NuGetAudit=false
dotnet tool run jb -- inspectcode Sample.slnx --no-build --no-updates --no-swea --severity=SUGGESTION \
  --format=Sarif --output=sample.sarif --dotnetcoresdk=11.0.101 \
  "--disable-settings-layers=GlobalAll;GlobalPerProduct;SolutionPersonal;ProjectPersonal"
```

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
