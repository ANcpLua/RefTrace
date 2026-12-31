namespace RefTrace.Diff;

// An overload was added on top. The lambda of the first old overload was <Twice>b__0_0 and that of the second <Twice>b__1_0;
// now <Twice>b__0_0 belongs to the added one and <Twice>b__1_0 to the first. Only the lambda of the string overload changed.
public static class ShiftedOverloads
{
#if NEW
    public static long[] Twice(long[] items) => [.. items.Select(item => item * 2)];
#endif

    public static int[] Twice(int[] items) => [.. items.Select(item => item * 2)];

#if NEW
    public static string[] Twice(string[] items) => [.. items.Select(item => item + " " + item)];
#else
    public static string[] Twice(string[] items) => [.. items.Select(item => item + item)];
#endif
}
