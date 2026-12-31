namespace RefTrace.Diff;

// Members of an extension block. The compiler writes a static method for each, and beside it a type with an empty copy of
// the member as it was declared. A person added one method, so Added stands in the report once.
public static class ExtensionMembers
{
    extension(string text)
    {
#if NEW
        public int Added() => text.Length + 1;
        public int Tripled() => text.Length * 4;
#else
        public int Tripled() => text.Length * 3;
#endif

        public int Doubled() => text.Length * 2;
    }
}
