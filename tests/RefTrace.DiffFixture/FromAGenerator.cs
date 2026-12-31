using System.CodeDom.Compiler;

namespace RefTrace.Diff;

// Source generators mark their types like this. Nobody wrote Load, so a note counts its new body, and the file it reads
// now is no news either.
[GeneratedCode("RefTrace.DiffFixture", "1.0.0")]
public static class FromAGenerator
{
#if NEW
    public static string Load(string path) => File.ReadAllText(path);
#else
    public static string Load(string path) => path;
#endif

    public static string Kept(string path) => Path.GetFileName(path);
}
