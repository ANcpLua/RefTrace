namespace RefTrace.Diff;

// The same instructions in the same order; only a jump goes somewhere else. Shift has a jump table, in which one of five
// targets differs.
public static class Jumps
{
    public static int SumOfPositive(int[] items)
    {
        var sum = 0;
        foreach (var item in items)
        {
#if NEW
            if (item < 0) continue;
#else
            if (item < 0) break;
#endif
            sum += item;
        }
        return sum;
    }

    public static string Shift(int weekday)
    {
        switch (weekday)
        {
            case 1:
            case 3:
#if !NEW
            case 5:
#endif
                return "early";
            case 2:
            case 4:
#if NEW
            case 5:
#endif
                return "late";
            default:
                return "free";
        }
    }

    public static int FirstNegative(int[] items)
    {
        foreach (var item in items)
        {
            if (item < 0) return item;
        }
        return 0;
    }
}
