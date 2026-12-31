using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace RefTrace.EffectsFixture;

#pragma warning disable CA1304, CA1305, CA1310, CA1311, WD3001 // fixture: the clocks and cultures that ref effects has to find
public interface IClock
{
    DateTime Now { get; }
}

public sealed class SystemClock : IClock
{
    public DateTime Now
    {
        [Effects("non-determinism")]
        get => DateTime.UtcNow;
    }
}

public sealed class FixedClock(DateTime now) : IClock
{
    public DateTime Now
    {
        [Effects]
        get => now;
    }
}

public static class Clocks
{
    [Effects("environment", "non-determinism")] public static DateTime Now() => DateTime.Now;
    [Effects("non-determinism")] public static DateTime UtcNow() => DateTime.UtcNow;
    [Effects("environment", "non-determinism")] public static DateTime Today() => DateTime.Today;
    [Effects("environment", "non-determinism")] public static DateTimeOffset DateTimeOffsetNow() => DateTimeOffset.Now;
    [Effects("non-determinism")] public static DateTimeOffset OffsetNow() => DateTimeOffset.UtcNow;
    [Effects("non-determinism")] public static long Ticks() => Environment.TickCount64;
    [Effects("non-determinism")] public static long Timestamp() => Stopwatch.GetTimestamp();
    [Effects("non-determinism")] public static DateTimeOffset SystemProvider() => TimeProvider.System.GetUtcNow();
    [Effects("non-determinism")] public static DateTimeOffset PassedProvider(TimeProvider time) => time.GetUtcNow();
    [Effects("environment", "non-determinism")] public static DateTimeOffset PassedProviderLocalNow(TimeProvider time) => time.GetLocalNow();
    [Effects("non-determinism")] public static TimeSpan ProviderElapsedOneArg(TimeProvider time, long start) => time.GetElapsedTime(start);
    [Effects] public static TimeSpan ProviderElapsedTwoArgs(TimeProvider time, long start, long end) => time.GetElapsedTime(start, end);
    [Effects] public static TimeSpan StopwatchElapsedTwoArgs(long start, long end) => Stopwatch.GetElapsedTime(start, end);
    [Effects("environment")] public static TimeZoneInfo ProviderLocalTimeZone(TimeProvider time) => time.LocalTimeZone;
    [Effects("environment")] public static DateTime DateTimeToUniversal(DateTime value) => value.ToUniversalTime();
    [Effects("environment")] public static long DateTimeToFileTime(DateTime value) => value.ToFileTime();
    [Effects("environment")] public static long DateTimeToFileTimeUtc(DateTime value) => value.ToFileTimeUtc();
    [Effects("environment")] public static DateTime DateTimeFromFileTime(long fileTime) => DateTime.FromFileTime(fileTime);
    [Effects("environment")] public static long DateTimeToBinary(DateTime value) => value.ToBinary();
    [Effects("environment")] public static DateTime DateTimeFromBinary(long dateData) => DateTime.FromBinary(dateData);
    [Effects("environment")] public static bool DateTimeIsDst(DateTime value) => value.IsDaylightSavingTime();
    [Effects("environment")] public static DateTimeOffset DateTimeOffsetFromFileTime(long fileTime) => DateTimeOffset.FromFileTime(fileTime);
    [Effects("environment")] public static DateTimeOffset DateTimeOffsetFromDateTime(DateTime value) => new(value);
    [Effects("environment")] public static DateTimeOffset DateTimeOffsetImplicit(DateTime value) => value;
    [Effects("environment")] public static DateTimeOffset DateTimeOffsetWithOffset(DateTime value, TimeSpan offset) => new(value, offset);
    [Effects("environment")] public static DateTime ZoneConvertToUtcOneArg(DateTime value) => TimeZoneInfo.ConvertTimeToUtc(value);
    [Effects("environment")] public static DateTime ZoneConvertDateTime(DateTime value, TimeZoneInfo zone) => TimeZoneInfo.ConvertTime(value, zone);
    [Effects("environment")] public static bool ZoneIsDst(TimeZoneInfo zone, DateTime value) => zone.IsDaylightSavingTime(value);
    [Effects("environment")] public static bool ZoneIsAmbiguous(TimeZoneInfo zone, DateTime value) => zone.IsAmbiguousTime(value);
    [Effects("environment")] public static TimeSpan[] ZoneAmbiguousOffsets(TimeZoneInfo zone, DateTime value) => zone.GetAmbiguousTimeOffsets(value);
    [Effects("environment")] public static TimeSpan ZoneGetUtcOffset(TimeZoneInfo zone, DateTime value) => zone.GetUtcOffset(value);
    [Effects("environment")] public static bool ZoneIsInvalidTime(TimeZoneInfo zone, DateTime value) => zone.IsInvalidTime(value);
    [Effects] public static TimeSpan ZoneGetUtcOffsetOffset(TimeZoneInfo zone, DateTimeOffset value) => zone.GetUtcOffset(value);
    [Effects("environment")] public static TimeZoneInfo ZoneById(string id) => TimeZoneInfo.FindSystemTimeZoneById(id);
    [Effects("environment")] public static bool TryZoneById(string id, out TimeZoneInfo? zone) => TimeZoneInfo.TryFindSystemTimeZoneById(id, out zone);
    [Effects("environment")] public static IReadOnlyCollection<TimeZoneInfo> AllZones() => TimeZoneInfo.GetSystemTimeZones();
    [Effects] public static DateTime ZoneConvertToUtcTwoArgs(DateTime value, TimeZoneInfo zone) => TimeZoneInfo.ConvertTimeToUtc(value, zone);
    [Effects("non-determinism")] public static Func<DateTime> InLambda() => () => DateTime.UtcNow;
    [Effects("non-determinism")] public static Func<long> AsMethodGroup() => Stopwatch.GetTimestamp;
    [Effects("non-determinism")] public static DateTime ByInterface(IClock clock) => clock.Now;
    [Effects("non-determinism")] public static DateTime OfMadeClock() => new SystemClock().Now;
    [Effects] public static DateTime OfMadeFixedClock(DateTime now) => ReadMade(now);
    [Effects] public static DateTime ByInterfaceOfMadeFixedClock(DateTime now)
    {
        IClock clock = new FixedClock(now);
        return clock.Now;
    }

    [Effects("non-determinism")]
    public static DateTime InLocalFunction()
    {
        return Read();

        static DateTime Read() => DateTime.UtcNow;
    }

    [Effects("non-determinism")]
    public static IEnumerable<DateTime> InIterator()
    {
        yield return DateTime.UtcNow;
    }

    private static DateTime ReadMade(DateTime now) => new FixedClock(now).Now;
}

public static class Randomness
{
    [Effects("non-determinism")] public static Guid NewGuid() => Guid.NewGuid();
    [Effects("non-determinism")] public static int Shared() => Random.Shared.Next();
    [Effects] public static int FromSeed(int seed) => new Random(seed).Next();
}

public sealed record Point(int X, string Name);

public static class Hashes
{
    [Effects("non-determinism")] public static int OfString(string text) => text.GetHashCode(StringComparison.Ordinal);
    [Effects("non-determinism")] public static int OfStringByDefault(string text) => text.GetHashCode();
    [Effects("non-determinism")] public static int Combined(int a, int b) => HashCode.Combine(a, b);
    [Effects("non-determinism")] public static int OfRecord(Point point) => point.GetHashCode();
    [Effects] public static int OfInteger(int number) => number.GetHashCode();
    [Effects] public static bool InSet(HashSet<string> known, string text) => known.Contains(text);
}

public sealed class HashedByValue(string name)
{
    private readonly string _name = name;
    [Effects] public override int GetHashCode() => _name.GetHashCode(StringComparison.Ordinal);
    [Effects] public override bool Equals(object? obj) => obj is HashedByValue other && other._name == _name;
}

public static class Cultures
{
    [Effects("environment")] public static string Format(double number) => number.ToString();
    [Effects("environment")] public static string Interpolated(double number) => $"{number}";
    [Effects("environment")] public static string InterpolatedDate(DateTimeOffset at) => $"at {at:d}";
    [Effects("environment")] public static string BoxedFormat(double number) => string.Format("{0}", number);
    [Effects("environment")] public static string ExplicitNull(double number) => number.ToString((IFormatProvider?)null);
    [Effects("environment")] public static StringBuilder Appended(double number) => new StringBuilder().Append(number);
    [Effects("environment")] public static string Current() => CultureInfo.CurrentCulture.Name;
    [Effects("environment")] public static string Upper(string text) => text.ToUpper();
    [Effects("environment")] public static bool Prefix(string text) => text.StartsWith("a");
    // ReSharper disable once DefaultStringComparerUsage // fixture: the culture-sensitive order that ref effects has to find
    [Effects("environment")] public static string[] Sorted(string[] names) => names.OrderBy(n => n).ToArray();
    [Effects("environment")] public static double Parse(string text) => double.Parse(text);
    [Effects] public static string Invariant(double number) => number.ToString(CultureInfo.InvariantCulture);
    [Effects] public static string InterpolatedInvariant(double number) => string.Create(CultureInfo.InvariantCulture, $"{number}");
    [Effects] public static string InterpolatedTwice(double number, int count)
        => string.Create(CultureInfo.InvariantCulture, $"{number}") + $"{count}";
    [Effects] public static string RoundTrip(DateTimeOffset at) => at.ToString("O");
    [Effects] public static string InterpolatedRoundTrip(DateTimeOffset at) => $"{at:O}";
    [Effects] public static string Count(int count) => $"{count} items";
    [Effects] public static string UpperInvariant(string text) => text.ToUpperInvariant();
    [Effects] public static bool OrdinalPrefix(string text) => text.StartsWith("a", StringComparison.Ordinal);
    [Effects] public static string[] SortedOrdinal(string[] names) => names.OrderBy(n => n, StringComparer.Ordinal).ToArray();
    [Effects] public static double ParseInvariant(string text) => double.Parse(text, CultureInfo.InvariantCulture);
}

// Its ToString is written by the compiler and prints a number in the current culture: that counts for who calls it.
public sealed record Measured(double Value);

public static class Printing
{
    [Effects("environment")] public static string Print(Measured measured) => measured.ToString();
    [Effects("environment")] public static void Write(string text) => Console.WriteLine(text);
    [Effects("environment")] public static string? Variable() => Environment.GetEnvironmentVariable("PATH");
    [Effects("filesystem")] public static string Read(string path) => File.ReadAllText(path);
    [Effects("filesystem")] public static IEnumerable<string> ReadAll(IEnumerable<string> paths) => paths.Select(File.ReadAllText);
    [Effects("filesystem")] public static bool Exists(string path) => Path.Exists(path);
    [Effects("network")] public static Task<string> Fetch(HttpClient client, Uri uri) => client.GetStringAsync(uri);
    [Effects] public static string Joined(string folder, string file) => Path.Combine(folder, file);
}
