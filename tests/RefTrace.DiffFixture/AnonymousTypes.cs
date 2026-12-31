namespace RefTrace.Diff;

// The compiler numbers anonymous types over the whole assembly, in the order of the source. Order and Person changed
// places, so the names <>f__AnonymousType0 and <>f__AnonymousType1 did too. In Answer only the name of the property
// differs. No instruction of the method has that name, and the JSON of the object would.
public static class AnonymousTypes
{
#if NEW
    public static object Order(int id, int count) => new { Id = id, Count = count };
    public static object Person(int id, int years) => new { Id = id, Years = years };
    public static object Answer(int value) => new { Total = value };
#else
    public static object Person(int id, int years) => new { Id = id, Years = years };
    public static object Order(int id, int count) => new { Id = id, Count = count };
    public static object Answer(int value) => new { Count = value };
#endif
}
