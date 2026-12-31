namespace RefTrace.Diff;

// The getters changed and the setters did not. In the old version the compiler wrote the getter of Level, which makes the
// new one no added method. An operator changed too. The report has their names in metadata.
public static class Accessors
{
    private static int s_limit;

#if NEW
    public static int Limit { get => s_limit + 1; set => s_limit = value; }
    public static int Level { get => field + 1; set; }
#else
    public static int Limit { get => s_limit; set => s_limit = value; }
    public static int Level { get; set; }
#endif

    public readonly record struct Money(int Cents)
    {
#if NEW
        public static Money operator +(Money left, Money right) => new(left.Cents - right.Cents);
#else
        public static Money operator +(Money left, Money right) => new(left.Cents + right.Cents);
#endif

        public static Money operator *(Money money, int count) => new(money.Cents * count);
    }
}
