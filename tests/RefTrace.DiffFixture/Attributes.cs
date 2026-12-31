using System.ComponentModel;
using System.Runtime.CompilerServices;

#if NEW
[assembly: CLSCompliant(false)]
#else
[assembly: InternalsVisibleTo("RefTrace.Diff.Friend")]
#endif

namespace RefTrace.Diff;

// An attribute speaks to others: a framework, a serializer, an editor. No method here does anything else in the new
// version, but Gone lost its attribute, Came has one, OtherValue has another text in it, and the assembly lets nobody in
// anymore. In OtherOrder the same attributes and the same arguments stand the other way round, and that says nothing new.
public static class Attributes
{
#if NEW
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static int Came() => 0;

    public static int Gone() => 1;

    [Description("two")]
    public static int OtherValue() => 2;

    [Category("order")]
    [Contract(Minimum = 1, Maximum = 9)]
    public static int OtherOrder() => 3;
#else
    public static int Came() => 0;

    [Description("gone")]
    public static int Gone() => 1;

    [Description("one")]
    public static int OtherValue() => 2;

    [Contract(Maximum = 9, Minimum = 1)]
    [Category("order")]
    public static int OtherOrder() => 3;
#endif

    [Description("kept")]
    public static int Kept() => 4;

    [AttributeUsage(AttributeTargets.Method)]
    public sealed class ContractAttribute : Attribute
    {
        public int Minimum { get; set; }

        public int Maximum { get; set; }
    }
}
