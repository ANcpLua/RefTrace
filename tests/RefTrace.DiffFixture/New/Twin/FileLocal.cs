namespace RefTrace.Diff;

// Another file of the same name with another Local: only the hash of the path tells the two apart. Its Twice does something
// else, and OldAgain compiles the two files in the opposite order.
file static class Local
{
    public static int[] Twice(int[] items) => [.. items.Concat(items)];
}

public static class FileLocalTwin
{
    public static int[] Twice(int[] items) => Local.Twice(items);
}
