using System.Runtime.InteropServices;

namespace RefTrace.Diff;

// The import is a local function, as [LibraryImport] writes it. It has no body, and only the name of the function in the
// library differs.
public static class ImportedInside
{
    public static int ProcessId()
    {
        return Native();
#if NEW
        [DllImport("libc", EntryPoint = "getppid")]
#else
        [DllImport("libc", EntryPoint = "getpid")]
#endif
        static extern int Native();
    }
}
