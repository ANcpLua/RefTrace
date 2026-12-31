namespace RefTrace.Diff;

// Only a comparison differs in each changed method. In SumTo and IsBefore that is one instruction, ble.s or blt.s and clt or
// cgt, and all others are the same.
public static class Comparison
{
#if NEW
    public static bool IsWithin(int count, int limit) => count < limit;

    public static int SumTo(int last)
    {
        var sum = 0;
        for (var i = 1; i < last; i++) sum += i;
        return sum;
    }

    public static bool IsBefore(int left, int right) => left > right;
#else
    public static bool IsWithin(int count, int limit) => count <= limit;

    public static int SumTo(int last)
    {
        var sum = 0;
        for (var i = 1; i <= last; i++) sum += i;
        return sum;
    }

    public static bool IsBefore(int left, int right) => left < right;
#endif

    public static bool IsBelow(int count, int limit) => count < limit;

    public static bool IsAtMost(int count, int limit) => count <= limit;
}
