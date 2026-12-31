namespace RefTrace.Diff;

// The change stands in a local function. What comes out is the method around it, not <Plain>g__Scale|1_0. Factor is
// compiled into the local functions, and Newcomer moves the numbers in the compiler's names.
public static class InsideLocalFunction
{
#if NEW
    public const int Newcomer = 1;
    private const int Factor = 3;
#else
    private const int Factor = 2;
#endif

    public static int Plain(int value)
    {
        return Scale(value);
        static int Scale(int number) => number * Factor;
    }

    public static int Capturing(int value)
    {
        return Scale() + Scale();
        int Scale() => value * Factor;
    }

    public static int Recursive(int value)
    {
        return Step(value);
        static int Step(int number) => number <= 0 ? 0 : Step(number - 1) + Factor;
    }

    public static int Generic<T>(T[] items)
    {
        return Count(items);
        static int Count<TItem>(TItem[] all) => all.Length * Factor;
    }

    public static IEnumerable<int> Iterator(int last)
    {
        return Each(last);
        static IEnumerable<int> Each(int end)
        {
            for (var i = 1; i <= end; i++) yield return i * Factor;
        }
    }

    public static Func<int, int> AsDelegate()
    {
        return Scale;
        static int Scale(int number) => number * Factor;
    }

    public static int Kept(int value)
    {
        return Next() + Next();
        int Next() => value + 1;
    }
}
