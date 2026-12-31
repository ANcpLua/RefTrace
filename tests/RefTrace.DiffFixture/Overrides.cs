namespace RefTrace.Diff;

// The body of Name is the same. A call through Shape reached it, and in the new version it ends in Shape itself.
public static class Overrides
{
    public static string NameOf(Shape shape) => shape.Name();

    public class Shape
    {
        public virtual string Name() => "shape";
    }

    public class Circle : Shape
    {
#if NEW
        public new virtual string Name() => "circle";
#else
        public override string Name() => "circle";
#endif
    }
}
