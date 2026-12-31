using System.Runtime.CompilerServices;

namespace RefTrace.Diff;

// The same in all three projects. The path of this file is a constant in the methods that call Where, and it differs
// between them.
public static class CallerPath
{
    public static string Plain() => Where("started");

    public static string InLambda(string[] names) => string.Concat(names.Select(name => Where(name)));

    private static string Where(string text, [CallerFilePath] string path = "") => text + path;
}
