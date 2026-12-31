namespace RefTrace.Diff;

// What a type builds on when nobody outside the assembly sees it. Another base class brings other code along, and a type
// without IGuest is no guest for Enters anymore. The methods written here are the same.
public static class BaseTypes
{
    public static object Speaker() => new Voice();

    public static object Someone() => new Visitor();

    public static bool Enters(object value) => value is IGuest;

    private interface IGuest;

    public class Quiet
    {
        public override string ToString() => "";
    }

    public class Loud
    {
        public override string ToString() => "!";
    }

#if NEW
    private sealed class Voice : Loud;

    private sealed class Visitor;
#else
    private sealed class Voice : Quiet;

    private sealed class Visitor : IGuest;
#endif
}
