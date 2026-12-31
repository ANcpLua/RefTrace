using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace RefTrace.Diff;

// The instructions are the same or there are none, and the method does something else when it runs: another function of
// the library is called, a lock is taken, and memory is no longer cleared first.
public static class BesideTheInstructions
{
#if NEW
    [DllImport("libc", EntryPoint = "getppid")]
    public static extern int ProcessId();

    [MethodImpl(MethodImplOptions.Synchronized)]
    public static void Locked() => Console.WriteLine();

    [SkipLocalsInit]
    public static int Uncleared(int index)
    {
        Span<int> numbers = stackalloc int[8];
        return numbers[index];
    }
#else
    [DllImport("libc", EntryPoint = "getpid")]
    public static extern int ProcessId();

    public static void Locked() => Console.WriteLine();

    public static int Uncleared(int index)
    {
        Span<int> numbers = stackalloc int[8];
        return numbers[index];
    }
#endif

    [DllImport("libc", EntryPoint = "getuid")]
    public static extern int UserId();

    [SkipLocalsInit]
    public static int UnclearedBefore(int index)
    {
        Span<int> numbers = stackalloc int[4];
        return numbers[index];
    }
}
