namespace RefTrace.Diff;

// The same operations on the same values, the other way round: the parameters, two local variables, two fields, two calls.
public static class Operands
{
    public static int Parameters(int left, int right)
#if NEW
        => right - left;
#else
        => left - right;
#endif

    public static int Locals(int[] items)
    {
        var low = items.Min();
        var high = items.Max();
        Console.WriteLine($"{low} to {high}");
#if NEW
        return low - high;
#else
        return high - low;
#endif
    }

    public static int Fields(Range range)
#if NEW
        => range.First - range.Last;
#else
        => range.Last - range.First;
#endif

    public static void Calls()
    {
#if NEW
        Console.Beep();
        Console.WriteLine();
#else
        Console.WriteLine();
        Console.Beep();
#endif
    }

    public static int Same(int left, int right) => left - right;

    public readonly struct Range(int first, int last)
    {
        public readonly int First = first;
        public readonly int Last = last;
    }
}
