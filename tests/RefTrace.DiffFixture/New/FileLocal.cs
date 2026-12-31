namespace RefTrace.Diff;

// The same in all three projects. The compiled name of Local holds a hash of this file's path, which differs between them.
file static class Local
{
    public static int[] Twice(int[] items) => [.. items.Select(item => item * 2)];
}

public static class FileLocal
{
    public static int[] Twice(int[] items) => Local.Twice(items);
}
