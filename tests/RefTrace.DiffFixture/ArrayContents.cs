namespace RefTrace.Diff;

// The contents of these arrays lie in <PrivateImplementationDetails>, in a field that is named by a hash of the contents.
// That name is all that differs in the methods, so it counts, although the compiler made it.
public static class ArrayContents
{
#if NEW
    public static int[] Weights() => [1, 2, 4, 9];
    public static ReadOnlySpan<int> Steps() => [10, 20, 60];
    public static ReadOnlySpan<byte> Mark() => "REF2"u8;
#else
    public static int[] Weights() => [1, 2, 4, 8];
    public static ReadOnlySpan<int> Steps() => [10, 20, 50];
    public static ReadOnlySpan<byte> Mark() => "REF1"u8;
#endif

    public static int[] Primes() => [2, 3, 5, 7, 11, 13];
    public static ReadOnlySpan<int> Limits() => [100, 200, 300];
}
