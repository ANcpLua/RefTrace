namespace RefTrace.Diff;

// A lambda that uses nothing but this is a method of the type itself: <Scaled>b__3_0 is now <Scaled>b__5_0. A call of the base
// method out of an async method goes through a method that the compiler adds to the type: <>n__0 calls LoadAsync in the old
// version and SaveAsync in the new one, where LoadAsync has <>n__1. No method stands in the brackets of that name.
public static class InstanceMembers
{
    public class Store
    {
        public virtual Task<int> LoadAsync() => Task.FromResult(1);

        public virtual Task SaveAsync() => Task.CompletedTask;
    }

    public sealed class Cached(int factor) : Store
    {
        private readonly int _factor = factor;

#if NEW
        public override async Task SaveAsync() => await base.SaveAsync();

        public int Sum(int[] items) => items.Sum(item => item + _factor);
#endif

        public override async Task<int> LoadAsync() => await base.LoadAsync() + 1;

        public int Scaled(int[] items) => items.Sum(item => item * _factor);

#if NEW
        public int Shared(int[] items) => items.Sum(item => item / _factor);
#else
        public int Shared(int[] items) => items.Sum(item => item - _factor);
#endif
    }
}
