using System.Buffers;
using System.Globalization;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;
using System.Xml.Linq;

namespace RefTrace.EffectsFixture;

#pragma warning disable CA1305, WD3001 // fixture: the clock and the culture that ref effects has to find
public sealed class Registry
{
    private readonly Dictionary<string, List<int>> _byName = new(StringComparer.Ordinal);
    private static readonly List<int> s_all = [];
    private readonly StringBuilder _text = new();
    private int[] _numbers = [];
    private Position _position;
    private HashCode _hash;

    [Effects("mutates-argument")] public Registry(List<int> seen) => seen.Add(1);
    [Effects("mutable-static")] public Registry(int item) => s_all.Add(item);
    [Effects] public Registry(string name, List<int> items) => _byName[name] = items;

    [Effects] public List<int> Of(string name) => _byName[name];
    [Effects] public static List<int> All() => s_all;
    [Effects("mutable-static")] public static void AddToAll(int item) => All().Add(item);
    [Effects("mutates-argument")] public static void AddToFound(Registry registry) => registry.Of("a").Add(1);
    [Effects("mutates-state")] public void AddToOwn() => Of("a").Add(1);
    [Effects("mutates-state")] public void Move() => _position.MoveRight();
    [Effects("mutates-state")] public void SetPart() => _position.X = 3;
    [Effects("mutates-state")] public void Hash(int item) => _hash.Add(item);
    [Effects("mutates-state")] public void Resize(int size) => Array.Resize(ref _numbers, size);
    [Effects("mutates-state")] public bool ParseInto(string text) => Arguments.TryFirst([text.Length], out _numbers[0]);
    [Effects("mutates-state")] public void Write(string text) => _text.Append(CultureInfo.InvariantCulture, $"{text}: {_numbers.Length}");
    [Effects("mutates-state")] public ref int First() => ref Grown()[0];
    [Effects] public ref int Existing() => ref _numbers[0];
    [Effects("mutates-argument")] public static void SetThroughReturnedReference(Registry registry) => registry.Existing() = 4;
    [Effects] public int[] CopyOfNumbers() => [.. _numbers];
    [Effects] public int Sum()
    {
        var sum = 0;
        foreach (var (_, items) in _byName)
            foreach (var item in items) sum += item;
        return sum;
    }

    private int[] Grown() => _numbers = new int[1];
}

public interface IStep
{
    int Run(int input) => input;
}

public sealed class PlainStep : IStep;

public sealed class LoggingStep : IStep
{
    [Effects("environment")] public int Run(int input)
    {
        Console.WriteLine(input);
        return input;
    }
}

public interface IFactory<out TSelf>
{
    static abstract TSelf Create();
}

public readonly struct Stamped(DateTime at) : IFactory<Stamped>
{
    public DateTime At { [Effects] get; } = at;
    [Effects("non-determinism")] public static Stamped Create() => new(DateTime.UtcNow);
}

public static class Generic
{
    [Effects("environment")] public static int RunAny(IStep step) => step.Run(1);
    [Effects] public static int RunPlain() => new PlainStep() is IStep step ? step.Run(1) : 0;
    [Effects("environment")] public static int RunConstrained<T>(T step) where T : IStep => step.Run(1);
    [Effects("non-determinism")] public static T Make<T>() where T : IFactory<T> => T.Create();
    [Effects("non-determinism")] public static Stamped MakeStamped() => Make<Stamped>();
    [Effects] public static List<T> Doubled<T>(IEnumerable<T> items)
    {
        var result = new List<T>();
        foreach (var item in items)
        {
            result.Add(item);
            Insert(result, item);
        }
        return result;
    }

    [Effects("mutates-argument")] public static void Insert<T>(IList<T> items, T item) => items.Insert(0, item);
}

public static class Harder
{
    [Effects] public static Dictionary<int, List<Box>> GroupedByLinq(IEnumerable<Box> boxes)
    {
        var groups = boxes.GroupBy(b => b.Value).ToDictionary(g => g.Key, g => g.ToList());
        foreach (var group in groups.Values) group.Reverse();
        return groups;
    }

    [Effects] public static int[] Pooled(int[] numbers)
    {
        var rented = ArrayPool<int>.Shared.Rent(numbers.Length);
        numbers.CopyTo(rented, 0);
        Array.Sort(rented, 0, numbers.Length);
        var result = rented[..numbers.Length];
        ArrayPool<int>.Shared.Return(rented);
        return result;
    }

    [Effects("mutates-argument")] public static void CopyInto(int[] from, int[] to) => from.CopyTo(to, 0);
    [Effects("mutates-argument")] public static void WriteGrid(string[,] grid) => grid[0, 0] = "a";
    [Effects("mutates-argument")] public static void WriteInGrid(Box[,] grid) => grid[0, 0].Value = 1;
    [Effects] public static string ReadGrid(FileInfo?[,] grid) => grid[0, 0] is null ? "" : "file";
    [Effects] public static int[,] OwnGrid(int size)
    {
        var grid = new int[size, size];
        for (var i = 0; i < size; i++) grid[i, i] = 1;
        return grid;
    }

    [Effects("mutates-argument")] public static void SliceOfArgument(int[] numbers) => numbers.AsSpan(1).Clear();
    [Effects("mutates-argument")] public static void SpanOfList(List<int> list) => CollectionsMarshal.AsSpan(list)[0] = 1;
    [Effects] public static List<int> SpanOfOwnList(int count)
    {
        var list = new List<int>();
        CollectionsMarshal.SetCount(list, count);
        CollectionsMarshal.AsSpan(list).Fill(1);
        return list;
    }

    [Effects("mutates-argument")] public static void ReferenceLocal(int[] numbers)
    {
        ref var first = ref numbers[0];
        first = 1;
    }

    [Effects] public static int ReferenceToLocal(int number)
    {
        ref var alias = ref number;
        alias++;
        Arguments.ByReference(ref number);
        return number;
    }

    [Effects] public static int[] Resized(int count)
    {
        var numbers = new int[count];
        Array.Resize(ref numbers, count * 2);
        numbers[0] = 1;
        return numbers;
    }

    [Effects] public static (List<int> Even, List<int> Odd) Split(IEnumerable<int> numbers)
    {
        var parts = (Even: new List<int>(), Odd: new List<int>());
        foreach (var number in numbers) (number % 2 == 0 ? parts.Even : parts.Odd).Add(number);
        return parts;
    }

    [Effects] public static List<int> AfterSplit(IEnumerable<int> numbers)
    {
        var (even, odd) = Split(numbers);
        even.AddRange(odd);
        return even;
    }

    [Effects] public static int Recursive(Box box, List<int> path)
        => box.Inner is null ? path.Count : Recursive(box.Inner, [.. path, box.Value]);

    [Effects("mutates-argument")] public static void Visit(Box box, List<int> path)
    {
        path.Add(box.Value);
        if (box.Inner is not null) VisitInner(box.Inner, path);
    }

    [Effects("mutates-argument")] private static void VisitInner(Box box, List<int> path) => Visit(box, path);

    [Effects] public static List<int> Visited(Box box)
    {
        var path = new List<int>();
        Visit(box, path);
        return path;
    }

    [Effects("mutates-argument")] public static async IAsyncEnumerable<int> AsyncIterator(List<int> list)
    {
        await Task.Yield();
        list.Add(1);
        yield return list.Count;
    }

    [Effects] public static async Task<List<int>> Collected(IAsyncEnumerable<int> numbers)
    {
        var result = new List<int>();
        await foreach (var number in numbers.ConfigureAwait(false)) result.Add(number);
        return result;
    }

    [Effects] public static string Json(int value)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            WriteValue(writer, value);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    [Effects("mutates-argument")] public static void WriteValue(Utf8JsonWriter writer, int value) => writer.WriteNumber("value", value);
    [Effects("mutates-argument")] public static void ThroughWriter(IBufferWriter<byte> buffer)
    {
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteNullValue();
    }

    [Effects] public static JsonObject Node(string name) => new() { ["name"] = name, ["items"] = new JsonArray(1, 2) };
    [Effects("mutates-argument")] public static bool RemoveFrom(JsonObject node) => node.Remove("name");
    [Effects("mutates-argument")] public static void Complete(TaskCompletionSource<int> source) => source.TrySetResult(1);

    [Effects] public static Func<int, int> Adder(int amount) => number => number + amount;
    [Effects] public static int Applied(Func<int, int> change, int number) => change(number);
    [Effects] public static int Nested(int[] numbers)
    {
        var total = 0;
        Action<int> outer = n =>
        {
            var part = 0;
            Action inner = () => part += n;
            inner();
            total += part;
        };
        foreach (var number in numbers) outer(number);
        return total;
    }

    [Effects("mutates-argument")] public static int DelegateOnArgument(List<int> list)
    {
        Action<List<int>> add = l => l.Add(1);
        add(list);
        return list.Count;
    }

    [Effects("environment")] public static StringBuilder CultureOfAppend(double number) => new StringBuilder().Append($"{number}");
    [Effects] public static string InvariantAfterCulture(double number, string text)
    {
        var first = string.Create(CultureInfo.InvariantCulture, $"{number}");
        var second = string.Create(CultureInfo.InvariantCulture, $"{text}{number}");
        return first + second;
    }

    [Effects] public static Position With(Position position) => position with { X = 1 };
    [Effects] public static Position[] Positions(int count)
    {
        var positions = new Position[count];
        for (var i = 0; i < count; i++) positions[i].X = i;
        return positions;
    }

    [Effects("mutates-argument")] public static void PositionsOfArgument(Position[] positions) => positions[0].X = 1;
    [RuntimeAsyncMethodGeneration(false), Effects] public static async Task<int> SumInStateMachine(Task<int[]> numbers)
    {
        var copy = (await numbers.ConfigureAwait(false)).ToList();
        copy.Sort();
        return copy.Count;
    }

    [Effects] public static IReadOnlyList<int> Sorted(IEnumerable<int> numbers)
    {
        SortedSet<int> sorted = [.. numbers];
        sorted.Remove(0);
        return [.. sorted];
    }

    [Effects("mutates-argument")] public static int Taken(Queue<int> queue) => queue.Dequeue();
    [Effects("mutates-argument")] public static string? NextLine(TextReader reader) => reader.ReadLine();
    [Effects("mutates-argument")] public static XDocument LoadFrom(Stream stream) => XDocument.Load(stream);
    [Effects("mutates-argument")] public static string EntryText(ZipArchiveEntry entry)
    {
        using var reader = new StreamReader(entry.Open());
        return reader.ReadToEnd();
    }

    [Effects] public static XDocument LoadText(string text)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(text));
        using var reader = XmlReader.Create(stream);
        return XDocument.Load(reader);
    }

    // A void method of a struct from outside: it does something to what the struct holds.
    [Effects("mutates-argument")] public static void Unregister(CancellationTokenRegistration registration) => registration.Dispose();
    [Effects] public static void Check(CancellationToken token) => token.ThrowIfCancellationRequested();
    [Effects] public static int HashOwn(HashCode hash)
    {
        hash.Add(1);
        return 0;
    }

    [Effects("mutates-argument")] public static Task Flush(Stream stream) => stream.FlushAsync();
    [Effects] public static Task Both(Task first, Task second) => Task.WhenAll(first, second);
    [Effects("environment")] public static string Rooted(string path) => Path.GetFullPath(path);
    [Effects] public static string RootedAt(string path, string root) => Path.GetFullPath(path, root);
    [Effects] public static string? FirstLine(string text)
    {
        using var reader = new StringReader(text);
        return NextLine(reader);
    }
}
