namespace RefTrace.Diff;

// A person wrote these, and they only look like the compiler's work: a text with the name of a state machine, a method whose
// name ends in a number, and a method with angle brackets in its name, because it implements a generic interface.
public static class LooksGenerated
{
#if NEW
    public static string Text() => "<LoadAsync>d__2";
    public static int Call() => Step2();
#else
    public static string Text() => "<LoadAsync>d__1";
    public static int Call() => Step1();
#endif

    public static int Step1() => 1;

    public static int Step2() => 2;

    public sealed class Descending : IComparer<int>
    {
#if NEW
        int IComparer<int>.Compare(int x, int y) => y.CompareTo(x);
#else
        int IComparer<int>.Compare(int x, int y) => x.CompareTo(y);
#endif
    }
}
