using System.Globalization;

namespace RefTrace.Diff;

// What is caught, and over which instructions, stands in a table behind the instructions and not in them. In a Release build
// CaughtType, Traded and Covered have the same instructions in both versions.
public static class CatchBlocks
{
    private static int Parse(string text) => int.Parse(text, CultureInfo.InvariantCulture);

#if NEW
    public static int CaughtType(string text)
    {
        try { return Parse(text); }
        catch (OverflowException) { return -1; }
    }

    // A text that is no number was -1 and is -2 now.
    public static int Traded(string text)
    {
        try { return Parse(text); }
        catch (OverflowException) { return -1; }
        catch (FormatException) { return -2; }
    }

    // The first call was outside of the try block.
    public static void Covered(string first, string second)
    {
        try
        {
            Console.WriteLine(first);
            Console.WriteLine(second);
        }
        catch (IOException) { Console.Beep(); }
    }

    public static int Filter(string text)
    {
        try { return Parse(text); }
        catch (FormatException) when (text.Length > 20) { return -1; }
    }

    public static int AddedFilter(string text)
    {
        try { return Parse(text); }
        catch (FormatException) when (text.Length > 10) { return -1; }
    }

    // Both blocks fit a short text that is no number, so the first one takes it: it was -1 and is -2 now.
    public static int Order(string text)
    {
        try { return Parse(text); }
        catch (FormatException) { return -2; }
        catch (Exception) when (text.Length < 10) { return -1; }
    }
#else
    public static int CaughtType(string text)
    {
        try { return Parse(text); }
        catch (FormatException) { return -1; }
    }

    public static int Traded(string text)
    {
        try { return Parse(text); }
        catch (FormatException) { return -1; }
        catch (OverflowException) { return -2; }
    }

    public static void Covered(string first, string second)
    {
        Console.WriteLine(first);
        try
        {
            Console.WriteLine(second);
        }
        catch (IOException) { Console.Beep(); }
    }

    public static int Filter(string text)
    {
        try { return Parse(text); }
        catch (FormatException) when (text.Length > 10) { return -1; }
    }

    public static int AddedFilter(string text)
    {
        try { return Parse(text); }
        catch (FormatException) { return -1; }
    }

    public static int Order(string text)
    {
        try { return Parse(text); }
        catch (Exception) when (text.Length < 10) { return -1; }
        catch (FormatException) { return -2; }
    }
#endif

    public static int Same(string text)
    {
        try { return Parse(text); }
        catch (FormatException) when (text.Length > 10) { return -1; }
        catch (OverflowException) { return -2; }
    }
}
