namespace RefTrace.EffectsSince;

// The same in both versions. Its compiled name holds a hash of this file's path, which differs between them.
file static class Local
{
    public static void Log(string text) => Console.WriteLine(text);
}

public static class Logging
{
    public static void Log(string text) => Local.Log(text);
}
