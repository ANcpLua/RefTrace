namespace RefTrace.Diff;

// One string differs in each changed method, in Status only in the case of a letter.
public static class Texts
{
#if NEW
    public static string Greeting(string name) => $"Hi {name}";
    public static string Status() => "Failed";
#else
    public static string Greeting(string name) => $"Hello {name}";
    public static string Status() => "failed";
#endif

    public static string Farewell(string name) => $"Bye {name}";
}
