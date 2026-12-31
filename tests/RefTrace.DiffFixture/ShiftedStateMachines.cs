namespace RefTrace.Diff;

// An async method and an iterator were added on top, so the state machines below have other numbers: <LoadAsync>d__0 is now
// <LoadAsync>d__2. The body of WaitAsync really changed.
public static class ShiftedStateMachines
{
#if NEW
    public static async Task<int> AddedAsync(Task<int> pending) => await pending - 1;

    public static IEnumerable<int> AddedItems(int first)
    {
        for (var i = first; i > 0; i--) yield return i;
    }
#endif

    public static async Task<int> LoadAsync(Task<int> pending)
    {
        var loaded = await pending;
        return loaded + await pending;
    }

    public static IEnumerable<int> CountTo(int last)
    {
        for (var i = 1; i <= last; i++) yield return i;
    }

    public static async IAsyncEnumerable<int> EachAsync(Task<int>[] pending)
    {
        foreach (var task in pending) yield return await task;
    }

#if NEW
    public static async Task<int> WaitAsync(Task<int> pending) => await pending * 2;
#else
    public static async Task<int> WaitAsync(Task<int> pending) => await pending;
#endif
}
