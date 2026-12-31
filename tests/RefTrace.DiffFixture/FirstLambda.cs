namespace RefTrace.Diff;

// The old version of this type has no lambda. With the first one the compiler adds the class <>c with two constructors.
public static class FirstLambda
{
#if NEW
    public static int CountPositive(int[] items) => items.Count(item => item > 0);
#else
    public static int CountPositive(int[] items) => items.Length;
#endif
}
