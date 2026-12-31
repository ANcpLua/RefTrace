namespace RefTrace.Diff;

// One method was added. For its collection expression the compiler writes two methods of its own into
// <PrivateImplementationDetails>, and for the list in Kept a whole type, <>z__ReadOnlyArray`1.
public static class CompilerHelpers
{
#if NEW
    public static string Joined(string first, string second) => string.Join(", ", [first, second]);
#endif

    public static IReadOnlyList<int> Kept() => [1, 2, 3];
}
