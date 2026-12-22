using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;

namespace RefTrace.EffectsFixture;

// What a reviewer found on 2026-12-22, each with the answer it should have had.
public interface IJob
{
    void Run(string path);
}

file sealed class Deleter : IJob
{
    [Effects("filesystem")] public void Run(string path) => File.Delete(path);
}

public static class Jobs
{
    [Effects] public static IJob Create() => new Deleter();
    [Effects("filesystem")] public static void RunCreated(string path) => Create().Run(path);
}

public static class SetOnce
{
#pragma warning disable IDE0044 // fixture: static fields that nothing writes again, without readonly
    private static DateTime s_epoch = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static int s_plain = 3;
    private static int s_byReference = 3;
    private static Position s_position;
    private static int s_slot;
    private static Position s_pair;
    private static int s_covered;
    private static SpinWait s_spin;
#pragma warning restore IDE0044

    [Effects] public static DateTime After(double seconds) => s_epoch.AddSeconds(seconds);
    [Effects] public static string Text() => s_plain.ToString(CultureInfo.InvariantCulture);
    [Effects] public static int Plain() => s_plain;
    [Effects("mutable-static")] public static int ReadByReference() => s_byReference;
    [Effects("mutable-static")] public static void WriteByReference() => Arguments.ByReference(ref s_byReference);
    [Effects("mutable-static")] public static void WritePart() => s_position.X = 1;
    [Effects("mutable-static")] public static int ReadPart() => s_position.X;
    [Effects("mutable-static")] public static ref int Slot() => ref s_slot;
    [Effects("mutable-static")] public static void WriteSlot() => Slot() = 3;
    [Effects("mutable-static")] public static int ReadSlot() => s_slot;
    [Effects("mutable-static")] public static ref int PartOf() => ref s_pair.X;
    [Effects("mutable-static")] public static void WritePartOf() => PartOf() = 1;
    [Effects("mutable-static")] public static int ReadPair() => s_pair.X;
    [Effects("mutable-static")] public static void WriteCovered() => MemoryMarshal.CreateSpan(ref s_covered, 1)[0] = 1;
    [Effects("mutable-static")] public static int ReadCovered() => s_covered;
    [Effects("mutable-static")] public static void Spin() => s_spin.SpinOnce();
    [Effects("mutable-static")] public static int Spins() => s_spin.Count;
}

public sealed class Overloads<T>
{
    [Effects] public int Sum(T[] items) => items.Length;
    [Effects("mutates-argument")] public int Sum(T[,] items)
    {
        items[0, 0] = items[0, 1];
        return items.Length;
    }

    [Effects] public static int OfArray(Overloads<int> sums, int[] numbers) => sums.Sum(numbers);
    [Effects("mutates-argument")] public static int OfGrid(Overloads<int> sums, int[,] numbers) => sums.Sum(numbers);
}

public sealed class Tally
{
    public int Count { get; set; }
}

public static class Reviewed
{
    [Effects] public static IPAddress Mapped(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
    [Effects] public static StringBuilder Joined(StringBuilder other) => new StringBuilder().Append(other);
    [Effects("mutates-argument")] public static void WriteText(TextWriter writer, StringBuilder text) => writer.Write(text);
    [Effects] public static string Written(StringBuilder text)
    {
        using var writer = new StringWriter(CultureInfo.InvariantCulture);
        writer.Write(text);
        return writer.ToString();
    }

    [Effects] public static Dictionary<string, List<string>> Copied(Dictionary<string, List<string>> source)
    {
        var copy = source.ToDictionary(item => item.Key, item => item.Value.ToList(), StringComparer.Ordinal);
        copy["a"].Add("b");
        return copy;
    }

    [Effects("mutates-argument")] public static void Shared(Dictionary<string, List<string>> source)
    {
        var same = source.ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);
        same["a"].Add("b");
    }

    [Effects("mutates-argument")] public static void SharedThroughOwn(List<string> names)
    {
        var own = new Dictionary<string, List<string>>(StringComparer.Ordinal) { ["a"] = names };
        foreach (var (_, list) in own) list.Clear();
    }

    [Effects("mutates-argument")] public static void EachOfValues(Dictionary<string, Tally> tallies)
    {
        foreach (var tally in tallies.Values) tally.Count = 0;
    }

    [Effects] public static int Tallied(IReadOnlyList<Box> boxes)
    {
        var tallies = boxes.ToDictionary(box => box, _ => new Tally());
        foreach (var box in boxes) tallies[box].Count++;
        return tallies.Values.Max(tally => tally.Count);
    }

    [Effects] public static async Task<int[]> SortedResults(IEnumerable<Task<int>> tasks)
    {
        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        Array.Sort(results);
        return results;
    }

    [Effects("mutates-argument")] public static void EachOfGroups(IEnumerable<Tally> tallies)
    {
        foreach (var group in tallies.GroupBy(tally => tally.Count))
            foreach (var tally in group) tally.Count = 0;
    }

    [Effects("mutates-argument")] public static void EachOfChunks(IEnumerable<Tally> tallies)
    {
        foreach (var chunk in tallies.Chunk(2)) chunk[0].Count = 0;
    }

    [Effects("mutates-argument")] public static void EachOfPairs(IEnumerable<Tally> tallies, int[] counts)
    {
        foreach (var (tally, count) in tallies.Zip(counts)) tally.Count = count;
    }

    [Effects("mutates-argument")] public static void OfLookup(IEnumerable<Tally> tallies)
    {
        foreach (var tally in tallies.ToLookup(tally => tally.Count)[1]) tally.Count = 0;
    }

    [Effects] public static List<int[]> OwnChunks(int[] numbers)
    {
        var chunks = numbers.Chunk(2).ToList();
        foreach (var chunk in chunks) Array.Reverse(chunk);
        return chunks;
    }

    [Effects("mutates-argument")] public static void AssignedInFinally(List<int> list)
    {
        List<int> chosen;
        try
        {
            _ = list.Count;
        }
        finally
        {
            chosen = list;
        }
        chosen.Add(1);
    }

    [Effects("locking")] public static List<int> ReplacedUnderLock(List<int> items, Lock gate)
    {
        // The value that items had before the assignment is gone, although the finally block of the lock has seen it.
        using (gate.EnterScope()) items = [.. items];
        items.Add(1);
        return items;
    }

    [Effects] public static List<int> ReplacedInTry(List<int> items)
    {
        var count = 0;
        try
        {
            count = items.Count;
            items = [.. items];
        }
        finally
        {
            count++;
        }
        items.Add(count);
        return items;
    }

    [Effects] public static int GroupedCopies(IEnumerable<List<int>> lists)
    {
        var total = 0;
        foreach (var group in lists.GroupBy(list => list.Count, list => list.ToList()))
            foreach (var list in group)
            {
                list.Add(1);
                total += list.Count;
            }
        return total;
    }

    [Effects] public static Dictionary<string, List<int>> TwoLoops(Dictionary<string, List<int>> source)
    {
        var copy = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        foreach (var (key, list) in source) copy[key] = [.. list];
        foreach (var (_, list) in copy) list.Add(1);
        return copy;
    }

    [Effects("process")] public static void SetExitCode() => Environment.ExitCode = 3;
    [Effects("environment")] public static bool ExplicitCulture(string text) => text.StartsWith("a", StringComparison.CurrentCultureIgnoreCase);
    [Effects("environment")] public static void SortStrings()
    {
        var names = new[] { "b", "a" };
        // ReSharper disable once DefaultStringComparerUsage // fixture: the culture-sensitive order that ref effects has to find
        Array.Sort(names);
    }

    [Effects("environment")] public static string JoinedNumbers(IEnumerable<double> numbers) => string.Join(';', numbers);
    [Effects] public static string JoinedCounts(IEnumerable<int> numbers) => string.Join(';', numbers);
    [Effects("non-determinism")] public static string RandomName() => Path.GetRandomFileName();
}
