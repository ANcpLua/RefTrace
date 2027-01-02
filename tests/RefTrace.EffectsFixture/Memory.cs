using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;

namespace RefTrace.EffectsFixture;

public sealed class Box
{
    public int Value { get; set; }
    public List<int> Items { get; set; } = [];
    public Box? Inner { get; set; }
}

public static class Statics
{
    private static int s_count;
#pragma warning disable IDE0044 // fixture: a static field that only its type's initializer writes, without readonly
    private static int s_setOnce;
#pragma warning restore IDE0044
    private static readonly int s_readonly = Environment.ProcessorCount;
    private static readonly List<int> s_list = [];
    private static readonly ConcurrentDictionary<string, int> s_cache = new(StringComparer.Ordinal);
    [ThreadStatic] private static byte[]? t_buffer;

    static Statics()
    {
        s_setOnce = 3;
        s_list.Add(1);
    }

    [Effects("mutable-static")] public static int Read() => s_count;
    [Effects("mutable-static")] public static int Write(int value) => s_count = value;
    [Effects("locking", "mutable-static")] public static int Increment() => Interlocked.Increment(ref s_count);
    [Effects("mutable-static")] public static void AddToList(int item) => s_list.Add(item);
    [Effects("mutable-static")] public static void PassList(int item) => Arguments.AddTo(s_list, item);
    [Effects("mutable-static")] public static int Cached(string key) => s_cache.GetOrAdd(key, static k => k.Length);
    [Effects("mutable-static")] public static byte[] Buffer() => t_buffer ??= new byte[16];
    [Effects("mutable-static")] public static List<int> ViaLocal(int item)
    {
        var list = s_list;
        list.Add(item);
        return list;
    }

    [Effects] public static int ReadReadonly() => s_readonly;
    [Effects] public static int ReadSetOnce() => s_setOnce;
    [Effects] public static int CountOfList() => s_list.Count;
    [Effects] public static DateTimeOffset ReadonlyOfAnotherAssembly() => DateTimeOffset.UnixEpoch.AddDays(1);
    [Effects] public static bool IsMaximum(TimeSpan span) => TimeSpan.MaxValue.Equals(span);
}

public static class GenericStatics<T>
{
    private static readonly List<T> s_items = [];
    private static readonly int s_size = 4;

    [Effects] public static int Size() => s_size;
    [Effects("mutable-static")] public static void Add(T item) => s_items.Add(item);
    [Effects] public static int Count() => s_items.Count;
}

public static class Arguments
{
    [Effects("mutates-argument")] public static void AddTo(List<int> list, int item) => list.Add(item);
    [Effects("mutates-argument")] public static void AddToInterface(ICollection<int> items, int item) => items.Add(item);
    [Effects("mutates-argument")] public static void WriteArray(int[] numbers) => numbers[0] = 1;
    [Effects("mutates-argument")] public static void SortArray(int[] numbers) => Array.Sort(numbers);
    [Effects("mutates-argument")] public static void FillSpan(Span<int> numbers) => numbers.Fill(1);
    [Effects("mutates-argument")] public static void WriteSpan(Span<int> numbers) => numbers[0] = 1;
    [Effects("mutates-argument")] public static int WriteSegment(int[] numbers)
    {
        var segment = new ArraySegment<int>(numbers, 1, 2);
        segment[0] = 1;
        return segment[1];
    }

    [Effects] public static int ReadSegment(ArraySegment<int> numbers) => numbers[0] + numbers.Count;
    [Effects("mutates-argument")] public static void WriteByAlternateKey(Dictionary<string, int> counts, ReadOnlySpan<char> word)
    {
        var lookup = counts.GetAlternateLookup<ReadOnlySpan<char>>();
        lookup[word] = 1;
    }

    [Effects("mutates-argument")] public static void TryWriteByAlternateKey(Dictionary<string, int> counts, ReadOnlySpan<char> word)
    {
        if (counts.TryGetAlternateLookup<ReadOnlySpan<char>>(out var lookup)) lookup[word] = 1;
    }

    [Effects("mutates-argument")] public static bool AddByAlternateKey(HashSet<string> words, ReadOnlySpan<char> word)
        => words.GetAlternateLookup<ReadOnlySpan<char>>().Add(word);
    [Effects] public static bool ReadByAlternateKey(Dictionary<string, int> counts, ReadOnlySpan<char> word)
        => counts.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(word, out _);
    [Effects("mutates-argument")] public static void SetProperty(Box box) => box.Value = 1;
    [Effects("mutates-argument")] public static void SetDeep(Box box) => box.Inner!.Items.Add(1);
    [Effects("mutates-argument")] public static void Append(StringBuilder text) => text.Append('a').Append('b');
    [Effects("mutates-argument")] public static void ByReference(ref int number) => number++;
    [Effects("mutates-argument")] public static void ThroughAlias(List<int> list)
    {
        var alias = list.Count > 3 ? list : new List<int>();
        alias.Add(1);
    }

    [Effects("mutates-argument")] public static void ThroughHolder(List<int> list)
    {
        var holder = new Box { Items = list };
        holder.Items.Add(1);
    }

    [Effects("mutates-argument")] public static void ThroughTuple(List<int> list)
    {
        var pair = (list, 1);
        pair.list.Add(pair.Item2);
    }

    [Effects("mutates-argument")] public static void ThroughHelper(List<int> list) => AddTo(list, 1);
    [Effects("mutates-argument")] public static void ThroughIdentity(List<int> list) => Same(list).Add(1);
    [Effects("mutates-argument")] public static void ThroughClosure(List<int> list, IEnumerable<int> items)
    {
        foreach (var add in items.Select(i => (Action)(() => list.Add(i)))) add();
    }

    [Effects("mutates-argument")] public static void ThroughMethodGroup(List<int> list, List<int> items) => items.ForEach(list.Add);
    [Effects("mutates-argument")] public static void EachElement(IReadOnlyList<Box> boxes)
    {
        foreach (var box in boxes) box.Value = 0;
    }

    [Effects("mutates-argument")] public static void EachValue(Dictionary<string, List<int>> lists)
    {
        foreach (var (_, list) in lists) list.Clear();
    }

    [Effects("mutates-argument")] public static void EachInLambda(List<Box> boxes) => boxes.ForEach(b => b.Value++);
    [Effects("mutates-argument")] public static void OfFiltered(IEnumerable<Box> boxes) => boxes.First(b => b.Value > 0).Value = 0;
    [Effects("mutates-argument")] public static void OfFound(Dictionary<string, Box> boxes)
    {
        if (boxes.TryGetValue("a", out var box)) box.Value = 0;
    }

    [Effects("mutates-argument")] public static void OfCopy(BoxRecord record)
    {
        var copy = record with { Name = "copy" };
        copy.Box.Value = 1;
    }

    [Effects("mutates-argument")] public static async Task InAsync(List<int> list)
    {
        await Task.Yield();
        list.Add(1);
    }

    [RuntimeAsyncMethodGeneration(false), Effects("mutates-argument")] public static async Task InStateMachine(List<int> list)
    {
        await Task.Yield();
        list.Add(1);
    }

    [Effects("mutates-argument")] public static IEnumerable<int> InIterator(List<int> list)
    {
        list.Add(1);
        yield return list.Count;
    }

    [Effects("mutates-argument")] public static int NextOf(IEnumerator<int> numbers) => numbers.MoveNext() ? numbers.Current : 0;
    [Effects] public static List<int> Same(List<int> list) => list;
    [Effects] public static bool TryFirst(int[] numbers, out int first)
    {
        first = numbers.Length > 0 ? numbers[0] : 0;
        return numbers.Length > 0;
    }

    [Effects] public static int CopyOfStruct(Position position)
    {
        position.X = 4;
        return position.X;
    }
}

public sealed record BoxRecord(string Name, Box Box);

public struct Position
{
    public int X;
    [Effects("mutates-state")] public void MoveRight() => X++;
    [Effects] public readonly int Double() => X * 2;
}

public class Counter
{
    private readonly List<int> _seen = [];
    private int _count;
    private static readonly Counter s_shared = new();

    [Effects] public Counter() => Reset();

    [Effects("mutates-state")] private void Reset() => _count = 0;
    [Effects("mutates-state")] public void Add(int item)
    {
        _seen.Add(item);
        _count++;
    }

    [Effects("mutates-state")] public Counter Added(int item)
    {
        Add(item);
        return this;
    }

    [Effects("mutates-state")] public void AddAll(IEnumerable<int> items)
    {
        foreach (var item in items) Add(item);
    }

    [Effects("mutates-state")] public void AddInLambda(List<int> items) => items.ForEach(i => _count += i);
    [Effects("mutates-state")] public async Task AddLater(int item)
    {
        await Task.Yield();
        _count += item;
    }

    [RuntimeAsyncMethodGeneration(false), Effects("mutates-state")] public async Task AddLaterInStateMachine(int item)
    {
        await Task.Yield();
        _count += item;
    }

    [Effects("mutates-argument")] public static void AddToOther(Counter other) => other.Add(1);
    [Effects("mutable-static")] public static void AddToShared() => s_shared.Add(1);
    [Effects] public int Count() => _count;
    [Effects] public int Total() => _seen.Sum(i => i * _count);
    [Effects] public static int CountOf(int[] items)
    {
        var counter = new Counter();
        counter.AddAll(items);
        return counter.Added(1).Count();
    }
}

public sealed class Initialized
{
    public int Value { get; [Effects] init; }
    [Effects] public static Initialized Of(int value) => new() { Value = value };
}

// Everything here fills memory that the method made itself.
public static class Own
{
    [Effects] public static List<int> Filled(int count)
    {
        var list = new List<int>();
        for (var i = 0; i < count; i++) list.Add(i);
        return list;
    }

    [Effects] public static List<int> FilledByHelper(int item)
    {
        var list = new List<int>();
        Arguments.AddTo(list, item);
        Arguments.ThroughHolder(list);
        return list;
    }

    [Effects] public static int[] FilledArray(int count)
    {
        var numbers = new int[count];
        for (var i = 0; i < count; i++) numbers[i] = i;
        Array.Sort(numbers);
        return numbers;
    }

    [Effects] public static Dictionary<string, int> Counted(ReadOnlySpan<char> text)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var lookup = counts.GetAlternateLookup<ReadOnlySpan<char>>();
        foreach (var word in text.Split(' ')) lookup[text[word]] = 1;
        return counts;
    }

    [Effects] public static List<int> Copied(IEnumerable<int> items)
    {
        var copy = items.ToList();
        copy.Sort();
        return copy;
    }

    [Effects] public static Dictionary<string, List<Box>> Grouped(IEnumerable<Box> boxes)
    {
        var groups = new Dictionary<string, List<Box>>(StringComparer.Ordinal);
        foreach (var box in boxes)
        {
            var key = box.Value > 0 ? "some" : "none";
            if (!groups.TryGetValue(key, out var group)) groups[key] = group = [];
            group.Add(box);
        }
        return groups;
    }

    [Effects] public static string Text(IEnumerable<string> lines)
    {
        var text = new StringBuilder();
        foreach (var line in lines) text.AppendLine(line);
        return text.ToString();
    }

    [Effects] public static Box Built(int value)
    {
        var box = new Box { Value = value };
        box.Items.Add(value);
        box.Inner = new() { Value = 1 };
        box.Inner.Items.Add(2);
        return box;
    }

    [Effects] public static Box FromFactory(int value)
    {
        var box = Built(value);
        box.Value++;
        box.Inner!.Value++;
        return box;
    }

    [Effects] public static BoxRecord Changed(BoxRecord record) => record with { Name = "new", Box = new() { Value = 3 } };
    [Effects] public static List<Box> Projected(IEnumerable<Box> boxes)
    {
        var copies = boxes.Select(b => new Box { Value = b.Value }).ToList();
        foreach (var copy in copies) copy.Value++;
        return copies;
    }

    [Effects] public static List<int> CollectedInLambda(List<int> items)
    {
        var result = new List<int>();
        items.ForEach(i => result.Add(i));
        items.ForEach(result.Add);
        return result;
    }

    [Effects] public static List<int> Aggregated(IEnumerable<Box> boxes)
        => boxes.Aggregate(new List<int>(), (all, box) =>
        {
            all.Add(box.Value);
            return all;
        });

    [Effects] public static int LocalFunction(int[] numbers)
    {
        var sum = 0;
        foreach (var number in numbers) Add(number);
        return sum;

        void Add(int number) => sum += number;
    }

    [Effects] public static int MovedStruct()
    {
        var position = new Position();
        position.MoveRight();
        return position.X;
    }

    [Effects] public static int Stacked(ReadOnlySpan<int> numbers)
    {
        Span<int> copy = stackalloc int[8];
        numbers[..8].CopyTo(copy);
        copy.Sort();
        return copy[0];
    }

    [Effects] public static int[] Spread(int[] left, int[] right) => [.. left, .. right, 1];
    [Effects] public static int OfInlineArray(int a, int b) => SumOf(a, b);
    [Effects] public static async Task<List<int>> InAsync(Task<int> number)
    {
        var list = new List<int>();
        list.Add(await number.ConfigureAwait(false));
        return list;
    }

    [RuntimeAsyncMethodGeneration(false), Effects] public static async Task<List<int>> InStateMachine(Task<int> number)
    {
        var list = new List<int>();
        list.Add(await number.ConfigureAwait(false));
        return list;
    }

    [Effects] public static async Task<int> AwaitedList(Task<int> number)
    {
        var list = await InStateMachine(number).ConfigureAwait(false);
        list.Add(1);
        var other = await InAsync(number).ConfigureAwait(false);
        other.Add(1);
        return list.Count + other.Count;
    }

    [Effects] public static IEnumerable<int> InIterator(int count)
    {
        var seen = new List<int>();
        for (var i = 0; i < count; i++)
        {
            seen.Add(i);
            yield return seen.Count;
        }
    }

    [Effects] public static int Enumerated(int count)
    {
        var sum = 0;
        foreach (var item in InIterator(count)) sum += item;
        return sum;
    }

    // Release builds put both lists into one variable.
    [Effects] public static int ReusedVariable(List<int> items)
    {
        var sum = 0;
        {
            var first = items;
            sum += first.Count;
        }
        {
            var second = new List<int>();
            second.Add(sum);
            sum += second.Count;
        }
        return sum;
    }

    [Effects] public static List<int> InTry(string text)
    {
        var list = new List<int>();
        try
        {
            list.Add(int.Parse(text, CultureInfo.InvariantCulture));
        }
        catch (FormatException)
        {
            list.Clear();
        }
        finally
        {
            list.Add(0);
        }
        return list;
    }

    private static int SumOf(params ReadOnlySpan<int> numbers)
    {
        var sum = 0;
        foreach (var number in numbers) sum += number;
        return sum;
    }
}
