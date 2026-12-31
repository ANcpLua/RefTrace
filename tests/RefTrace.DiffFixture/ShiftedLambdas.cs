using System.Linq.Expressions;

namespace RefTrace.Diff;

// Two methods with a lambda and a method group were added on top. The compiler numbers lambdas, closures and their caches
// by the place of the method, so all of these below have other names: <>c.<Doubled>b__0_0, <>c__DisplayClass1_0,
// <>c__2`1 and <>O.<0>__Half. IsLonger is an expression, which names the field of its closure and get_Length with ldtoken.
// Filtered really changed: it has a new lambda before its old one.
public static class ShiftedLambdas
{
#if NEW
    public static int CountEven(int[] items) => items.Count(item => item % 2 == 0);
    public static int[] Negatives(int[] items) => [.. items.Select(Negative)];
    private static int Negative(int value) => -value;
#endif

    public static int[] Doubled(int[] items) => [.. items.Select(item => item * 2)];
    public static int CountAbove(int[] items, int limit) => items.Count(item => item > limit);
    public static string[] Names<T>(T[] items) => [.. items.Select(item => $"{item}")];
    public static int[] Halves(int[] items) => [.. items.Select(Half)];
    private static int Half(int value) => value / 2;
    public static Expression<Func<string, bool>> IsLonger(int limit) => text => text.Length > limit;

#if NEW
    public static int[] Filtered(int[] items) => [.. items.Where(item => item != 0).Where(item => item < 10)];
#else
    public static int[] Filtered(int[] items) => [.. items.Where(item => item < 10)];
#endif
}
