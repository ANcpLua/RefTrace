using System.Runtime.InteropServices;

namespace RefTrace.Diff;

// Two fields changed places. Difference names them, so its instructions are the same, but a native call and MemoryMarshal
// take the fields in the order in which they stand here.
public static class StructFields
{
    public static int Difference(Pair pair) => pair.First - pair.Second;

    public struct Pair
    {
#if NEW
        public int Second;
        public int First;
#else
        public int First;
        public int Second;
#endif
    }

    // The same four bytes, and no method reads them. A public field would have a line in the API.
    [StructLayout(LayoutKind.Explicit)]
    public struct Word
    {
#if NEW
        [FieldOffset(0)] internal float Value;
#else
        [FieldOffset(0)] internal int Value;
#endif
    }
}
