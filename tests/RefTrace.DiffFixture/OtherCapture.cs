namespace RefTrace.Diff;

// Both versions keep the same two variables for later, and one place reads the other of the two. That is no new name for
// a variable, as in RenamedLocals.
public static class OtherCapture
{
    public static int InLambda(int[] items)
    {
        var low = items.Min();
        var high = items.Max();
        var between = items.Count(item => item > low && item < high);
#if NEW
        return between + items.Count(item => item == high);
#else
        return between + items.Count(item => item == low);
#endif
    }

    public static IEnumerable<int> InIterator(int[] items)
    {
        var low = items.Min();
        var high = items.Max();
        yield return low + high;
#if NEW
        yield return high;
        yield return high - low;
#else
        yield return low;
        yield return high - low;
#endif
    }
}
