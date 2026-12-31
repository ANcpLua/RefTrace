namespace RefTrace.Diff;

// The same members in the opposite order. The compiler numbers lambdas, their caches and state machines by the place of
// their method. So <>9__0_0 and <Pick>b__0_0 exist in both versions and belong to the other overload in each.
public static class MovedMembers
{
#if NEW
    public static string[] Pick(string[] names) => [.. names.Where(name => name.Length > 3)];
    public static int[] Pick(int[] items) => [.. items.Where(item => item > 3)];

    public static IEnumerable<int> CountDown(int first)
    {
        for (var i = first; i > 0; i--) yield return i;
    }

    public static IEnumerable<int> CountUp(int last)
    {
        for (var i = 1; i <= last; i++) yield return i;
    }
#else
    public static int[] Pick(int[] items) => [.. items.Where(item => item > 3)];
    public static string[] Pick(string[] names) => [.. names.Where(name => name.Length > 3)];

    public static IEnumerable<int> CountUp(int last)
    {
        for (var i = 1; i <= last; i++) yield return i;
    }

    public static IEnumerable<int> CountDown(int first)
    {
        for (var i = first; i > 0; i--) yield return i;
    }
#endif
}
