# Recorded output of the version commands

What `dotnet` (SDK 11.0.101) printed on 2026-12-10 for the small solution below, and Microsoft's .NET
release index of that day. `OutdatedCommandTests` reads the files, so a change in a format shows up as a
failing test once they are recorded again. Only the solution's folder was renamed to `/repo`.

| File | Command, run in the solution's folder |
| --- | --- |
| `list-package.json` | `dotnet list Sample.slnx package --outdated --format json` |
| `tool-list.json` | `dotnet tool list --local --format json` |
| `search-mstest.sdk.json`, `search-jetbrains.resharper.globaltools.json`, `search-reftrace.json` | `dotnet package search <ID> --exact-match --format json` |
| `releases-index.json` | `curl https://builds.dotnet.microsoft.com/dotnet/release-metadata/releases-index.json` |
| `list-package.offline.txt` | the first command with the network off: exit status 1, and this text on standard output in place of JSON |
| `search.offline.json` | `dotnet package search MSTest.Sdk --exact-match --format json` with the network off: exit status 0 |

All of them ran with `DOTNET_CLI_UI_LANGUAGE=en`. For the two runs with the network off, the process could
neither resolve names nor open connections (on macOS `sandbox-exec` with a profile that denies
`network-outbound` to remote addresses and to `/private/var/run/mDNSResponder`), and `NUGET_HTTP_CACHE_PATH`
pointed at an empty folder: NuGet keeps answers of a package source for 30 minutes, and with them both
commands succeed without the network.

`Sample.slnx`:

```xml
<Solution>
  <Project Path="App/App.csproj" />
</Solution>
```

`App/App.csproj`, with one source file that uses Humanizer:

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <Nullable>enable</Nullable>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Humanizer.Core" Version="2.8.26" />
    <PackageReference Include="Newtonsoft.Json" Version="13.0.1" />
  </ItemGroup>
</Project>
```

`global.json`:

```json
{
  "sdk": { "version": "11.0.100", "rollForward": "latestFeature" },
  "msbuild-sdks": { "MSTest.Sdk": "4.5.2" }
}
```

`dotnet-tools.json`, written by `dotnet new tool-manifest`,
`dotnet tool install JetBrains.ReSharper.GlobalTools --version 2026.3.0.2` and
`dotnet tool install RefTrace --version 0.15.0`.
