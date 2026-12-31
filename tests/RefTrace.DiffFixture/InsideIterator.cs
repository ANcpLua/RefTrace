using System.Collections;

namespace RefTrace.Diff;

// The change stands in the body of an iterator, which the compiler moves to <Body>d__1.MoveNext. A finally block goes to a
// method of its own beside MoveNext. What comes out is the iterator. Factor is compiled in, and Newcomer moves the numbers
// in the compiler's names. The state machine of Bag has the interface with its angle brackets in its name.
public static class InsideIterator
{
#if NEW
    public const int Newcomer = 1;
    private const int Factor = 3;
#else
    private const int Factor = 2;
#endif

    public static IEnumerable<int> Body(int last)
    {
        for (var i = 1; i <= last; i++) yield return i * Factor;
    }

    public static IEnumerable<int> Finally(int[] items)
    {
        try
        {
            foreach (var item in items) yield return item;
        }
        finally
        {
            Console.WriteLine(Factor);
        }
    }

    public static IEnumerable<T> Generic<T>(T[] items)
    {
        for (var i = 0; i < items.Length; i += Factor) yield return items[i];
    }

    public static async IAsyncEnumerable<int> Async(Task<int>[] pending)
    {
        foreach (var task in pending) yield return await task * Factor;
    }

    public static IEnumerable<int> Kept(int[] items)
    {
        try
        {
            foreach (var item in items) yield return item;
        }
        finally
        {
            Console.WriteLine();
        }
    }

    public sealed class Bag<T>(T[] items) : IEnumerable<T>
    {
        IEnumerator<T> IEnumerable<T>.GetEnumerator()
        {
            for (var i = 0; i < items.Length; i += Factor) yield return items[i];
        }

        IEnumerator IEnumerable.GetEnumerator() => ((IEnumerable<T>)this).GetEnumerator();
    }
}
