namespace RefTrace.Diff;

// Names reads the members of Step when it runs, so no instruction says which values they have. Second was 1 and is 2, and
// Third is new.
public static class HiddenConstants
{
    public static string[] Names() => Enum.GetNames<Step>();

    private enum Step
    {
        First = 0,
#if NEW
        Second = 2,
        Third = 3
#else
        Second = 1
#endif
    }
}
