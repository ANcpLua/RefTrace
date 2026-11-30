using System.Diagnostics.CodeAnalysis;

namespace RefTrace.LanguageFixture;

// What [Experimental] and [Obsolete] record on types and members. Nothing here is used, so no diagnostic fires.
[Experimental("FIX001")]
public sealed class Preview
{
    public void Member() { }

    public sealed class Nested
    {
        public void Inner() { }
    }
}

public sealed class Stable
{
    [Experimental("FIX002", UrlFormat = "https://example.invalid/{0}")]
    public void Trial() { }

    [Obsolete("Use Current instead.")]
    public void Old() { }

    [Obsolete("Removed.\nSee the notes.", true)]
    public int Gone { get; set; }

    [Obsolete]
    public int Plain;

    public void Current() { }

    // The compiler marks this type's constructor [Obsolete(error: true)] for older compilers. That is no API statement.
    public required string Name { get; init; }
}

// The compiler marks a ref struct [Obsolete(error: true)] for older compilers as well.
public ref struct Window
{
    public int Value;
}
