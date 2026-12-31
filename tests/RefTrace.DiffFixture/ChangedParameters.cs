namespace RefTrace.Diff;

// A method is its name and its parameters. With another parameter it is another method: one is gone and one is new.
public static class ChangedParameters
{
#if NEW
    public static int Send(string text, int times) => text.Length * times;
#else
    public static int Send(string text) => text.Length;
#endif

    public static int Kept(string text) => text.Length;
}
