namespace RefTrace.Diff;

// The initial value of a field or a property is set in each constructor, that of a static one in the static constructor, and
// a lambda in such a value belongs to the same constructors. The methods that read the value are the same.
public static class Initializers
{
#if NEW
    private const int Factor = 3;
#else
    private const int Factor = 2;
#endif

    private static readonly TimeSpan s_delay = TimeSpan.FromSeconds(Factor);

    public static TimeSpan Delay() => s_delay;

    public static class Rules
    {
        public static readonly Func<int, bool> IsValid = value => value % Factor == 0;
    }

    public sealed class Settings
    {
        public Settings() { }

        public Settings(string name) => Name = name;

        public string Name { get; } = "";

        public int Retries { get; set; } = Factor;
    }

    public sealed class Backoff
    {
        public Backoff() { }

        public Backoff(string name) => Name = name;

        public string Name { get; } = "";

        public Func<int, int> Wait { get; set; } = attempt => attempt * Factor;
    }
}
