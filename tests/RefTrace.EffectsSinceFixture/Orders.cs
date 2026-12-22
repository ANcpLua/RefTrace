namespace RefTrace.EffectsSince;

/// <summary>One source, built as the old and as the new version of the same assembly, for `ref effects --since`.</summary>
public static class Orders
{
    public static int Discounted(IReadOnlyList<int> prices) => Total(prices) / 2;

    public static int Total(IReadOnlyList<int> prices)
    {
        var total = prices.Sum();
#if NEW
        Console.WriteLine(total);
#endif
        return total;
    }

    // Two overloads that differ only in the rank of the array.
    public static int Count(int[] prices) => prices.Length;
    public static int Count(int[,] prices) => prices.Length;

    // The two overloads differ only in what the list holds.
    public static void Fill(List<int> prices) => prices.Add(1);

#if NEW
    public static void Fill(List<string> names) => names.Add("a");
    public static int Lines(string path) => File.ReadAllLines(path).Length;
    public static bool IsDue(DateTimeOffset due, DateTimeOffset now) => due <= now;
#else
    public static void Fill(List<string> names) => _ = names.Count;
    public static void Print(string text) => Console.WriteLine(text);
    public static bool IsDue(DateTimeOffset due, DateTimeOffset now) => due <= now && Environment.TickCount64 > 0;
#endif
}
