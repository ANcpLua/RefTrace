namespace RefTrace.Diff;

// Only Price changed. The methods that call it do the same as before: they call Price.
public static class Callers
{
#if NEW
    public static int Price(int count) => count * 12;
#else
    public static int Price(int count) => count * 10;
#endif

    public static int Total(int[] counts) => counts.Sum(Price);

    public static int Doubled(int count) => Price(count) * 2;
}
