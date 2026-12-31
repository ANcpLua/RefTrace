using System.Text;

namespace RefTrace.Diff;

// The same method name on the same type with the same instructions around it; only another overload is called. The two
// conversions of Cut differ in nothing but what they return.
public static class CalledOverload
{
#if NEW
    public static StringBuilder Append(StringBuilder text) => text.Append((int)'a');
    public static string Name(string value) => NameOf((object)value);
    public static int Cut(decimal value) => (short)value;
#else
    public static StringBuilder Append(StringBuilder text) => text.Append('a');
    public static string Name(string value) => NameOf(value);
    public static int Cut(decimal value) => (int)value;
#endif

    public static StringBuilder AppendComma(StringBuilder text) => text.Append(',');

    public static string NameOf(object value) => value.GetType().Name;

    public static string NameOf(string value) => value;
}
