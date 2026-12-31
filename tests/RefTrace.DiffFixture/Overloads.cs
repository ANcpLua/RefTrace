namespace RefTrace.Diff;

// One of two overloads changed. The report spells the two of Count alike, and the two of Make as well, because it leaves
// out what a list holds and how many type parameters a method has. Each of them stands in it once.
public static class Overloads
{
    public static int Half(int value) => value / 2;

    public static int Count(List<int> items) => items.Count;

    public static string Make<T>() => typeof(T).Name;

#if NEW
    public static long Half(long value) => value >> 1;
    public static int Count(List<string> names) => names.Capacity;
    public static string Make() => "all";
#else
    public static long Half(long value) => value / 2;
    public static int Count(List<string> names) => names.Count;
    public static string Make() => "none";
#endif
}
