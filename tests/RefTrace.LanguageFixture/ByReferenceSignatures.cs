using System.Runtime.InteropServices;

namespace RefTrace.LanguageFixture;

public interface IByReference
{
    void Inspect(in int input, ref readonly int location);
}

public abstract class ByReference
{
    private static int s_slot;

    public virtual void Inspect(in int input, ref readonly int location) { }
    public static void Read(ref readonly int location) { }
    public static void InteropRef([In] ref int input, [In, Out] ref int both) { }
    public static ref int GetRef() => ref s_slot;
    public static ref readonly int GetRefReadonly() => ref s_slot;
    public static ref int MutableSlot => ref s_slot;
    public static ref readonly int ReadOnlySlot => ref s_slot;

    public virtual unsafe void Suppressed(in delegate* unmanaged[Cdecl, SuppressGCTransition]<ref int> callback) { }

    public static void Callback(delegate*<ref int> callback) { }
    public static void Callback(ref delegate*<int> callback) { }
    public static void Callback(ref delegate*<ref int> callback) { }
}

public static class ByReferenceExtensions
{
    extension(ref readonly int receiver)
    {
        public int ReadLocation(ref readonly long location) => receiver;
    }
}
