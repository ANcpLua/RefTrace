namespace RefTrace.Diff;

// Both local functions were called before. Then one call goes to the other of the two: in Run in the method itself, in IsEven
// inside of Odd.
public static class OtherLocalFunction
{
    public static int Run(int value)
    {
#if NEW
        return Next(Twice(value)) - Twice(value);
#else
        return Next(Twice(value)) - Next(value);
#endif
        static int Next(int number) => number + 1;
        static int Twice(int number) => number * 2;
    }

    public static bool IsEven(int value)
    {
        return Even(value);
        static bool Even(int number) => number == 0 || Odd(number - 1);
#if NEW
        static bool Odd(int number) => number != 0 && Odd(number - 1);
#else
        static bool Odd(int number) => number != 0 && Even(number - 1);
#endif
    }
}
