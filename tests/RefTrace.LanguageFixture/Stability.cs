using System.Diagnostics.CodeAnalysis;

namespace RefTrace.LanguageFixture;

// What [Experimental] and [Obsolete] record on types and members. Nothing here is used, so no diagnostic fires.
[Experimental("FIX001")]
public sealed class Preview
{
    public static void Member() { }

    public sealed class Nested
    {
        public static void Inner() { }
    }
}

public sealed class Stable
{
    [Experimental("FIX002", UrlFormat = "https://example.invalid/{0}")]
    public static void Trial() { }

    [Obsolete("Use Current instead.")]
    public void Old() { }

    [Obsolete("Soft warning.", false)]
    public void SoftOld() { }

    [Obsolete("Removed.\nSee the notes.", true)]
    public int Gone { get; set; }

#pragma warning disable CA1041 // fixture: [Obsolete] without a message is the case the tests read: "[obsolete] public System.Int32 Plain".
    [Obsolete]
    public int Plain;
#pragma warning restore CA1041

    public static void Current() { }

    // The compiler marks this type's constructor [Obsolete(error: true)] for older compilers. That is no API statement.
    public required string Name { get; init; }
}

// The compiler marks a ref struct [Obsolete(error: true)] for older compilers as well.
public ref struct Window
{
    public int Value;
}

// A user-declared [Obsolete] on a ref struct must not be hidden by the compiler's [CompilerFeatureRequired] gate.
[Obsolete("Use Window instead.")]
public ref struct LegacyWindow
{
    public int Value;
}
