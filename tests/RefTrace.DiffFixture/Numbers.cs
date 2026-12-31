namespace RefTrace.Diff;

// Each changed method differs in one number. The small one is part of the opcode and has no operand. The long and the
// double differ only in their upper four bytes. Unknown is the same, although NaN is not equal to itself.
public static class Numbers
{
#if NEW
    public static int Retries() => 5;
    public static int Timeout() => 60;
    public static long MaxBytes() => 8L * 1024 * 1024 * 1024;
    public static double Share() => 0.25;
#else
    public static int Retries() => 3;
    public static int Timeout() => 30;
    public static long MaxBytes() => 4L * 1024 * 1024 * 1024;
    public static double Share() => 0.5;
#endif

    public static int Port() => 8080;
    public static double Unknown() => double.NaN;
}
