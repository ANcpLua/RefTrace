namespace RefTrace.Diff;

// The new version has a second Describe, which fits the call in Run better. The source of Run is the same, and it calls
// another method now.
public static class NewOverload
{
#if NEW
    public static string Describe(string value) => $"text {value}";
#endif

    public static string Describe(object value) => $"object {value}";

    public static string Run() => Describe("one");

    public static string Kept() => Describe(new Version(1, 0));
}
