using System.Runtime.CompilerServices;

namespace RefTrace.Diff;

// The call asks for its line or its file, and another number or text in it is the caller's own. That one changed.
public static class BesideTheLine
{
#if NEW
    // One line more.
    public static void Limit(int count) => Check(count > 2);

    public static string Text() => Where("ended");
#else
    public static void Limit(int count) => Check(count > 1);

    public static string Text() => Where("begun");
#endif

    public static void Kept(int count) => Check(count > 3);

    private static void Check(bool condition, [CallerLineNumber] int line = 0) => Console.WriteLine($"line {line}: {condition}");

    private static string Where(string text, [CallerFilePath] string path = "") => text + path;
}
