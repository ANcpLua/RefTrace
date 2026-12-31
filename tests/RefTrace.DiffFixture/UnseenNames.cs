namespace RefTrace.Diff;

// Another name for a range variable of a query, and for a property of an anonymous object that never leaves its method.
// The compiler keeps range variables as properties of an anonymous type as well. Nobody outside can see these names, but in
// the compiled method they look like the ones in AnonymousTypes and HandedOut, so the report names both methods here.
public static class UnseenNames
{
#if NEW
    public static int[] Rest(int[] items, int limit)
        => [.. from item in items let result = item * item where result > limit select result - item];

    public static int Product(int value)
    {
        var pair = new { First = value, Other = value + 1 };
        return pair.First * pair.Other;
    }
#else
    public static int[] Rest(int[] items, int limit)
        => [.. from item in items let square = item * item where square > limit select square - item];

    public static int Product(int value)
    {
        var pair = new { Lower = value, Upper = value + 1 };
        return pair.Lower * pair.Upper;
    }
#endif
}
