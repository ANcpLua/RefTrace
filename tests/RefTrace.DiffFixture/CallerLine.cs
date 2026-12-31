using System.Runtime.CompilerServices;

namespace RefTrace.Diff;

// The line of a call is a constant in the method that calls, when the method that is called asks for it. Comments above a
// call move that line, and nothing else. Only Reworded really changed: its text did, not only its line.
public static class CallerLine
{
    public static void BelowAComment()
    {
#if !NEW
        Write("started");
#else
        // The new version says why it writes this.
        // It takes two lines for it.
        Write("started");
#endif
    }

    public static void Reworded()
    {
#if !NEW
        Write("stopped");
#else
        // The new version says why it writes this.
        Write("ended");
#endif
    }

    // From here on the new version stands a thousand lines further down, as if there were long comments above. A line number
    // up to 127 takes one byte and a greater one four, so the jumps of the loop differ as well.
#if NEW
#line 1050
#else
#line 50
#endif
    public static void InALoop(int count)
    {
        for (var i = 0; i < count; i++) Write("step");
    }

    public static void InALambda(List<string> names) => names.ForEach(name => Write(name));

    public static async Task AfterAnAwait(Task pending)
    {
        await pending;
        Write("done");
    }

    // The line is no longer the last thing before the call: another argument comes after it, with a call of its own.
    public static void BeforeAnotherArgument() => Explain("started", detail: Environment.NewLine);

    public static Exception OfAConstructor() => new Problem("failed");

    // A method of a generic type is called through a reference and not through its own row.
    public static void OfAGenericType() => Journal<int>.Add("started");
#line default

    private static void Write(string text, [CallerMemberName] string member = "", [CallerLineNumber] int line = 0)
        => Console.WriteLine($"{member}, line {line}: {text}");

    private static void Explain(string text, [CallerLineNumber] int line = 0, string detail = "")
        => Console.WriteLine($"line {line}: {text}{detail}");

    private sealed class Problem(string text, [CallerLineNumber] int line = 0) : Exception($"line {line}: {text}");

    private static class Journal<T>
    {
        public static void Add(string text, [CallerLineNumber] int line = 0) => Console.WriteLine($"{typeof(T)}, line {line}: {text}");
    }
}
