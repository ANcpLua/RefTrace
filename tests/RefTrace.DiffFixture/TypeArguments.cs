namespace RefTrace.Diff;

// The same types and methods are named; only what stands in their angle or square brackets differs.
public static class TypeArguments
{
#if NEW
    public static int OfAType() => new List<long>().Capacity;
    public static string OfAMethod() => NameOf<long>();
    public static string OfAnArgument() => NameOf<List<long>>();
    public static object OfAnArray() => new List<long>[2];
    public static string OfAParameter<TFirst, TSecond>() => NameOf<TSecond>() + NameOf<TFirst>();
    public static Type OfARank() => typeof(int[,]);
#else
    public static int OfAType() => new List<int>().Capacity;
    public static string OfAMethod() => NameOf<int>();
    public static string OfAnArgument() => NameOf<List<int>>();
    public static object OfAnArray() => new List<int>[2];
    public static string OfAParameter<TFirst, TSecond>() => NameOf<TFirst>() + NameOf<TSecond>();
    public static Type OfARank() => typeof(int[]);
#endif

    public static string Same() => NameOf<List<string>>();

    private static string NameOf<T>() => typeof(T).ToString();
}
