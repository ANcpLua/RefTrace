namespace RefTrace.Diff;

// Only names differ that nobody outside the method can use, and a comment. A local variable that a lambda, an iterator or
// an async method keeps is a field of a generated type, and the field has the variable's name.
public static class RenamedLocals
{
#if NEW
    public static int Sum(int[] items)
    {
        // The total of all items.
        var sum = 0;
        foreach (var number in items) sum += number;
        return sum;
    }

    public static int InLambda(int[] items)
    {
        var limit = items.Length;
        return items.Count(number => number > limit);
    }

    public static int InLocalFunction(int[] items)
    {
        var offset = items.Length;
        return Shifted(1) + Shifted(2);
        int Shifted(int number) => number + offset;
    }

    public static IEnumerable<int> InIterator(int[] items)
    {
        var sum = 0;
        foreach (var number in items)
        {
            sum += number;
            yield return sum;
        }
    }

    public static async Task<int> InAsync(Task<int> left, Task<int> right)
    {
        var first = await left;
        var second = await right;
        return first - second;
    }

    public static TItem[] InTypeParameter<TItem>(TItem item) => [item];
#else
    public static int Sum(int[] items)
    {
        var total = 0;
        foreach (var item in items) total += item;
        return total;
    }

    public static int InLambda(int[] items)
    {
        var count = items.Length;
        return items.Count(item => item > count);
    }

    public static int InLocalFunction(int[] items)
    {
        var added = items.Length;
        return Shifted(1) + Shifted(2);
        int Shifted(int value) => value + added;
    }

    public static IEnumerable<int> InIterator(int[] items)
    {
        var total = 0;
        foreach (var item in items)
        {
            total += item;
            yield return total;
        }
    }

    public static async Task<int> InAsync(Task<int> left, Task<int> right)
    {
        var begin = await left;
        var end = await right;
        return begin - end;
    }

    public static T[] InTypeParameter<T>(T item) => [item];
#endif
}
