namespace RefTrace.Diff;

// The old version has one method more, and it stands first.
public static class RemovedMethod
{
#if !NEW
    public static int Dropped(int value) => Half(value) + 1;
#endif

    public static int Quarter(int value) => Half(Half(value));

    public static int Half(int value) => value / 2;
}
