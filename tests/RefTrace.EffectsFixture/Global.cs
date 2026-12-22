using RefTrace.EffectsFixture;

// In the global namespace the compiled name of a file-local type starts with the angle bracket of its file's name.
file static class Numbers
{
    private static int s_next;

    [Effects("mutable-static")] public static int Next() => ++s_next;
}

public static class Numbering
{
    [Effects("mutable-static")] public static int Next() => Numbers.Next();
}
