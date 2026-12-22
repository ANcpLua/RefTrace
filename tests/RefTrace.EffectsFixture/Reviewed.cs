using System.Globalization;
using System.Net;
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
#pragma warning restore IDE0044

    [Effects] public static DateTime After(double seconds) => s_epoch.AddSeconds(seconds);
    [Effects] public static string Text() => s_plain.ToString(CultureInfo.InvariantCulture);
    [Effects] public static int Plain() => s_plain;
    [Effects("mutable-static")] public static int ReadByReference() => s_byReference;
    [Effects("mutable-static")] public static void WriteByReference() => Arguments.ByReference(ref s_byReference);
    [Effects("mutable-static")] public static void WritePart() => s_position.X = 1;
    [Effects("mutable-static")] public static int ReadPart() => s_position.X;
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

    [Effects("environment")] public static bool ExplicitCulture(string text) => text.StartsWith("a", StringComparison.CurrentCultureIgnoreCase);
    [Effects("environment")] public static void SortStrings()
    {
        var names = new[] { "b", "a" };
        Array.Sort(names);
    }

    [Effects("environment")] public static string JoinedNumbers(IEnumerable<double> numbers) => string.Join(';', numbers);
    [Effects] public static string JoinedCounts(IEnumerable<int> numbers) => string.Join(';', numbers);
    [Effects("non-determinism")] public static string RandomName() => Path.GetRandomFileName();
}
