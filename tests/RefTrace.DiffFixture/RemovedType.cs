#if !NEW
namespace RefTrace.Diff;

// The new version has no such type.
public static class RemovedType
{
    public static string Run(Guid id) => id.ToString("N");
}
#endif
