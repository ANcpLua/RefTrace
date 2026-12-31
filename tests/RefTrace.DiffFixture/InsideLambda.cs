namespace RefTrace.Diff;

// The change stands in a lambda. What comes out is the method around it, not <Plain>b__1_0. Factor is compiled into the
// lambdas, and Newcomer, a constant and no method, moves the numbers in the compiler's names.
public static class InsideLambda
{
#if NEW
    public const int Newcomer = 1;
    private const int Factor = 3;
#else
    private const int Factor = 2;
#endif

    public static int[] Plain(int[] items) => [.. items.Select(item => item * Factor)];

    public static int[] Capturing(int[] items, int offset) => [.. items.Select(item => item * Factor + offset)];

    public static T[] Generic<T>(T[] items) => [.. items.Where((_, index) => index % Factor == 0)];

    public static int Nested(int[][] rows) => rows.Sum(row => row.Sum(item => item * Factor));

    public static Func<Task<int>, Task<int>> Async() => async pending => await pending * Factor;

    public static int[] Kept(int[] items, int offset) => [.. items.Select(item => item + offset)];

    public sealed class Box<T>(T[] items)
    {
        public int Count() => items.Count(item => item is not null && item.GetHashCode() % Factor == 0);

        public int CountKept() => items.Count(item => item is not null);
    }
}
