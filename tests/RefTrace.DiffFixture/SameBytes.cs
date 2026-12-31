using System.Globalization;

namespace RefTrace.Diff;

// A token is only the number of a row. In the new version another string, method, field or type stands in that row, so
// these bodies have the same bytes in both versions and still do something else. Set and Both are the other way round: their
// bytes differ, and they do the same.
//
// That holds only while both versions have as many rows before these. So the projects compile this file before the other
// cases, the anonymous types of all files have as many properties and letters in both versions, and signatures, local
// variables and attributes name as many types. DiffTruthTableTests.SameBytes_HasTheSameBytesInBothBuilds is red when they
// don't.
public static class SameBytes
{
#if NEW
    private static int s_second;
    private static int s_first;

    public static string Text() => "new";
    public static int OwnMethod(int value) => Halve(value);
    public static int OtherMethod(int left, int right) => Math.Min(left, right);
    public static int Field() => s_second;
    public static bool Type(object value) => value is StringWriter;
    public static int TypeArgument() => new List<long>().Count;

    public static int CaughtType(string text)
    {
        try { return int.Parse(text, CultureInfo.InvariantCulture); }
        catch (OverflowException) { return -1; }
    }

    public static int Halve(int value) => value / 2;
    public static int Double(int value) => value * 2;
#else
    private static int s_first;
    private static int s_second;

    public static string Text() => "old";
    public static int OwnMethod(int value) => Double(value);
    public static int OtherMethod(int left, int right) => Math.Max(left, right);
    public static int Field() => s_first;
    public static bool Type(object value) => value is StringReader;
    public static int TypeArgument() => new List<int>().Count;

    public static int CaughtType(string text)
    {
        try { return int.Parse(text, CultureInfo.InvariantCulture); }
        catch (FormatException) { return -1; }
    }

    public static int Double(int value) => value * 2;
    public static int Halve(int value) => value / 2;
#endif

    public static void Set(int value)
    {
        s_first = value;
        s_second = value + 1;
    }

    public static int Both() => s_first - s_second;
}
