namespace RefTrace.Diff;

// The method of a file-local type reads a file now. The compiled name of Source holds a hash of this file's path, and the
// report leaves it out, in the line about the method and in the one about its effect.
file static class Source
{
#if NEW
    public static string Text(string path) => File.ReadAllText(path);
#else
    public static string Text(string path) => path;
#endif
}

public static class FileLocalEffect
{
    public static string Text(string path) => Source.Text(path);
}
