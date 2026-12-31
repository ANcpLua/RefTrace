namespace RefTrace.Diff;

// A range variable of a query has another name. The compiler carries both range variables in an anonymous type, whose
// properties have their names. The report names Rest for that, although it does the same.
public static class RangeVariable
{
    public static int[] Rest(int[] items, int limit)
#if NEW
        => [.. from item in items let result = item * item where result > limit select result - item];
#else
        => [.. from item in items let square = item * item where square > limit select square - item];
#endif
}
