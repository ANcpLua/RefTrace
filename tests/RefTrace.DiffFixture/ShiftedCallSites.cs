namespace RefTrace.Diff;

// A dynamic call keeps its call site in a class that the compiler numbers by the place of the method: <>o__0 is now <>o__1.
public static class ShiftedCallSites
{
#if NEW
    public static object LengthOf(dynamic text) => text.Length;
#endif

    public static object CountOf(dynamic items) => items.Count;
}
