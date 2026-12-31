namespace RefTrace.Diff;

// A method with a local function was added on top, so the local functions below have other numbers: <Factorial>g__Step|0_0
// is now <Factorial>g__Step|1_0. Step calls itself, and so do Even and Odd through each other.
public static class ShiftedLocalFunctions
{
#if NEW
    public static int Successor(int value)
    {
        return Next(value);
        static int Next(int number) => number + 1;
    }
#endif

    public static int Factorial(int value)
    {
        return Step(value);
        static int Step(int number) => number <= 1 ? 1 : number * Step(number - 1);
    }

    public static bool IsEven(int value)
    {
        return Even(value);
        static bool Even(int number) => number == 0 || Odd(number - 1);
        static bool Odd(int number) => number != 0 && Even(number - 1);
    }

    public static int Cubed(int value)
    {
        return Times(Times(value));
        int Times(int factor) => factor * value;
    }
}
