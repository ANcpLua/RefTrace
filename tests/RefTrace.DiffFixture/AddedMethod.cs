using System.Globalization;

namespace RefTrace.Diff;

// The new version has one field and one method more, and they stand first. So the tokens in the methods below are other
// numbers: Describe has them for its field, its strings, its own methods and those of other types.
public static class AddedMethod
{
#if NEW
    private static int s_added;

    public static int Newcomer(string path)
    {
        s_added++;
        return new DirectoryInfo(path).GetFiles("*.txt").Length + Enumerable.Repeat("newcomer", s_added).Count();
    }
#endif

    private static int s_calls;

    public static string Describe(object? value, int count)
    {
        s_calls++;
        var names = new List<string> { "first", "second" };
        return value is Uri uri
            ? Join(names, uri.Host)
            : NameOf<Version>() + (count + s_calls).ToString(CultureInfo.InvariantCulture);
    }

    public static string Join(List<string> names, string last) => string.Join(", ", names) + last;

    public static string NameOf<T>() => typeof(T).Name;

    // The compiler writes the methods of a record, and their tokens move too.
    public sealed record Entry(int Id, string Name);
}
