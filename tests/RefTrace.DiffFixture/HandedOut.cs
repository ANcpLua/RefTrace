namespace RefTrace.Diff;

// The lambda makes an anonymous object, and Rows hands the objects out, so the new name of the property can be seen in their
// JSON.
public static class HandedOut
{
#if NEW
    public static object Rows(int[] items) => items.Select(item => new { Total = item });
#else
    public static object Rows(int[] items) => items.Select(item => new { Count = item });
#endif
}
