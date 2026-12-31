namespace RefTrace.Diff;

// A call through a function pointer names a signature. Signatures are numbered together with the local variables of all
// methods, so Kept has another number and the same signature. In Called the calling convention changed.
public static unsafe class FunctionPointers
{
#if NEW
    public static int Called(nint function, int value) => ((delegate* unmanaged[Stdcall]<int, int>)function)(value);
#else
    public static int Called(nint function, int value) => ((delegate* unmanaged[Cdecl]<int, int>)function)(value);
#endif

    public static int Kept(nint function, int value) => ((delegate*<int, int>)function)(value);
}
