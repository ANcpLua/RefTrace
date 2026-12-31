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
}
