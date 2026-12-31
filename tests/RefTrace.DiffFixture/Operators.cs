namespace RefTrace.Diff;

// Each changed method differs in one operation, or in a prefix of one.
public static class Operators
{
#if NEW
    private static volatile bool s_stopped;

    public static int Combine(int left, int right) => left - right;
    public static int Overflow(int left, int right) => checked(left + right);
    public static int Shift(int value) => value >>> 1;
    public static int Convert(long value) => checked((int)value);
#else
    private static bool s_stopped;

    public static int Combine(int left, int right) => left + right;
    public static int Overflow(int left, int right) => left + right;
    public static int Shift(int value) => value >> 1;
    public static int Convert(long value) => (int)value;
#endif

    private static volatile bool s_paused;

    // The field became volatile, and with it each access.
    public static bool IsStopped() => s_stopped;

    public static void Stop() => s_stopped = true;

    public static bool IsPaused() => s_paused;

    public static void Pause() => s_paused = true;

    public static int Add(int left, int right) => left + right;

    public class Shape
    {
        public virtual string Name() => "shape";
    }

    public class Square : Shape
    {
        public override string Name() => "square";

#if NEW
        public string Label() => Name();
#else
        public string Label() => base.Name();
#endif
    }
}
