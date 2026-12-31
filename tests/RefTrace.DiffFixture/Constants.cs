namespace RefTrace.Diff;

// The compiler writes the value of a constant into the methods that use it, and so it does with a member of an enum: High
// was 1 and is 2. These methods changed, although their source reads the same.
public static class Constants
{
#if NEW
    public const int Limit = 200;

    public enum Level
    {
        Low,
        Middle,
        High
    }
#else
    public const int Limit = 100;

    public enum Level
    {
        Low,
        High
    }
#endif

    public static bool IsFull(int count) => count >= Limit;

    public static bool IsUrgent(Level level) => level == Level.High;

    public static bool IsIdle(Level level) => level == Level.Low;
}
