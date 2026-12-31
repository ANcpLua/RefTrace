using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;

namespace RefTrace.Diff;

// The compiler writes four of these attributes into flags and tables of their own, and the fifth stands on a type
// parameter. So whoever reads the attributes of types and members finds none of them. No instruction differs.
public static class AttributesInTables
{
#if NEW
    [DllImport("libc", EntryPoint = "abs")]
    public static extern int Absolute([MarshalAs(UnmanagedType.I1)] bool value);

    public static string NameOf<T>() => typeof(T).Name;

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    public struct Packed
    {
        public byte First;
        public long Second;
    }

    [StructLayout(LayoutKind.Explicit)]
    public struct Placed
    {
        [FieldOffset(8)]
        public int Value;
    }

    public sealed class Stored
    {
        public int Value { get; set; }
    }
#else
    [DllImport("libc", EntryPoint = "abs")]
    public static extern int Absolute([MarshalAs(UnmanagedType.Bool)] bool value);

    public static string NameOf<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] T>() => typeof(T).Name;

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct Packed
    {
        public byte First;
        public long Second;
    }

    [StructLayout(LayoutKind.Explicit)]
    public struct Placed
    {
        [FieldOffset(4)]
        public int Value;
    }

    [Serializable]
    public sealed class Stored
    {
        public int Value { get; set; }
    }
#endif
}
