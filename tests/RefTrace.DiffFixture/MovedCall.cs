namespace RefTrace.Diff;

// The call goes to a method of the same name with the same parameters on another type. The two Reader types also have the
// same name; only the types around them differ.
public static class MovedCall
{
#if NEW
    public static bool Exists(string path) => Directory.Exists(path);
    public static int Size(string text) => Strict.Reader.Read(text);
#else
    public static bool Exists(string path) => File.Exists(path);
    public static int Size(string text) => Lenient.Reader.Read(text);
#endif

    public static bool IsFolder(string path) => Directory.Exists(path);

    public static class Lenient
    {
        public static class Reader
        {
            public static int Read(string text) => text.Trim().Length;
        }
    }

    public static class Strict
    {
        public static class Reader
        {
            public static int Read(string text) => text.Length;
        }
    }
}
