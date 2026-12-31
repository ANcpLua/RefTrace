namespace RefTrace.Diff;

// Two lambdas of one method changed places. The method itself calls <Chain>b__0_0 and then <Chain>b__0_1 in both versions,
// and both versions have the same two bodies.
public static class SwappedLambdas
{
#if NEW
    public static int[] Chain(int[] items) => [.. items.Select(item => item * 2).Select(item => item + 1)];
#else
    public static int[] Chain(int[] items) => [.. items.Select(item => item + 1).Select(item => item * 2)];
#endif
}
