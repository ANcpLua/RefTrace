namespace RefTrace.Diff;

// Conversions have one name and one parameter and differ only in what they return. The new version has one more, and it
// stands first. Of the two old ones only the one to long changed.
public static class Conversions
{
    public readonly struct Money(decimal value)
    {
        private readonly decimal _value = value;

#if NEW
        public static explicit operator double(Money money) => (double)money._value;
#endif

        public static explicit operator int(Money money) => (int)money._value;

#if NEW
        public static explicit operator long(Money money) => (long)decimal.Round(money._value);
#else
        public static explicit operator long(Money money) => (long)money._value;
#endif
    }
}
