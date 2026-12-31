namespace RefTrace.Diff;

// The change stands in the body of an async method, which the compiler moves to <BodyAsync>d__1.MoveNext, or in a function
// inside of it. What comes out is the method. Factor is compiled in, and Newcomer moves the numbers in the compiler's
// names. BecameAsync has no state machine in the old version.
public static class InsideAsync
{
#if NEW
    public const int Newcomer = 1;
    private const int Factor = 3;
#else
    private const int Factor = 2;
#endif

    public static async Task<int> BodyAsync(Task<int> pending) => await pending * Factor;

    public static async Task<T[]> GenericAsync<T>(Task<T[]> pending) => [.. (await pending).Take(Factor)];

    public static async Task<int> LambdaAsync(Task<int[]> pending)
    {
        var items = await pending;
        return items.Sum(item => item * Factor);
    }

    // A lambda in an async local function in an async method.
    public static async Task<int> DeepAsync(Task<int[]> pending, int offset)
    {
        return await SumAsync() + offset;
        async Task<int> SumAsync()
        {
            var items = await pending;
            return items.Sum(item => item * Factor + offset);
        }
    }

#if NEW
    public static async Task<int> BecameAsync(Task<int> pending) => await pending;
#else
    public static Task<int> BecameAsync(Task<int> pending) => pending;
#endif

    public static async Task<int> KeptAsync(Task<int[]> pending, int offset)
    {
        var items = await pending;
        return items.Sum(item => item + offset);
    }
}
