namespace RefTrace.Core;

[Fprog.FunctionalCore]
public sealed record KeepRelease(string Version);

[Fprog.FunctionalCore]
public sealed record UpgradeRelease(string Version, bool IsPrerelease);

[Fprog.FunctionalCore]
public readonly union ReleaseDecision(KeepRelease, UpgradeRelease)
{
    public string Version => this switch
    {
        KeepRelease current => current.Version,
        UpgradeRelease upgrade => upgrade.Version,
    };

    public string Reason => this switch
    {
        KeepRelease => "current",
        UpgradeRelease { IsPrerelease: true } => "newer-prerelease",
        UpgradeRelease => "newer-stable",
    };
}
