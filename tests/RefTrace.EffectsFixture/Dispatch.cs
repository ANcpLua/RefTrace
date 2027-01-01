using System.Runtime.CompilerServices;

namespace RefTrace.EffectsFixture;

public abstract class Shape
{
    [Effects("filesystem")] public string Name() => ReadName();
    protected abstract string ReadName();
    [Effects] public virtual int Sides() => 0;
}

public sealed class FileShape(string path) : Shape
{
    [Effects("filesystem")] protected override string ReadName() => File.ReadAllText(path);
    [Effects] public override int Sides() => 1;
}

public interface IStore<T>
{
    void Save(T item);
}

public sealed class NumberStore : IStore<int>
{
    [Effects("environment")] public void Save(int item) => Console.WriteLine(item);
}

public sealed class TextStore : IStore<string>
{
    private readonly List<string> _saved = [];
    [Effects("mutates-state")] void IStore<string>.Save(string item) => _saved.Add(item);
    [Effects] public int Count() => _saved.Count;
}

public static class Dispatch
{
    [Effects("filesystem")] public static string ByBaseClass(Shape shape) => shape.Name();
    [Effects] public static int VirtualWithoutEffect(Shape shape) => shape.Sides();
    [Effects("environment")] public static void SaveNumber(IStore<int> store) => store.Save(1);
    [Effects("mutates-argument")] public static void SaveText(IStore<string> store) => store.Save("a");
    [Effects] public static void SaveToOwn()
    {
        IStore<string> store = new TextStore();
        store.Save("a");
    }

    [Effects("environment")] public static void DisposeOwn()
    {
        using var scope = Begin();
    }

    [Effects] public static void DisposeUnknown(IEnumerable<int> items)
    {
        foreach (var _ in items) { }
    }

    [Effects] private static IDisposable Begin() => new Scope();

    private sealed class Scope : IDisposable
    {
        [Effects("environment")] public void Dispose() => Console.WriteLine("done");
    }
}

public static class Hazards
{
    private static readonly Lock s_gate = new();

    [Effects("locking")] public static int TakeLock()
    {
        lock (s_gate) return 1;
    }

    [Effects("sync-over-async")] public static int BlockOnTask(Task<int> task) => task.GetAwaiter().GetResult();
    [Effects] public static async Task<int> Await(Task<int> task) => await task;
    [RuntimeAsyncMethodGeneration(false), Effects] public static async Task<int> AwaitInStateMachine(Task<int> task) => await task;
    [RuntimeAsyncMethodGeneration(false), Effects] public static async Task<int> AwaitMultipleInStateMachine(Task<int> first, Task<int> second)
        => await first.ConfigureAwait(false) + await second.ConfigureAwait(false);
    [RuntimeAsyncMethodGeneration(false), Effects("sync-over-async")] public static async Task<int> BlockInsideAsyncStateMachine(Task<int> awaited, Task<int> blocked)
    {
        var value = await awaited.ConfigureAwait(false);
#pragma warning disable WD2002, MA0042 // fixture: intentional sync-over-async inside async state machine read by EffectsInspectorTests
        return value + blocked.GetAwaiter().GetResult();
#pragma warning restore WD2002, MA0042
    }
    [Effects("sync-over-async")] public static IEnumerable<int> BlockInsideIterator(Task<int> blocked)
    {
        yield return blocked.GetAwaiter().GetResult();
    }
    [Effects] public static async IAsyncEnumerable<int> AwaitInsideAsyncIterator(Task<int> awaited)
    {
        yield return await awaited.ConfigureAwait(false);
    }
    [Effects("sync-over-async")] public static async IAsyncEnumerable<int> BlockInsideAsyncIterator(Task<int> awaited, Task<int> blocked)
    {
#pragma warning disable WD2002, MA0042 // fixture: intentional sync-over-async inside async iterator state machine read by EffectsInspectorTests
        yield return await awaited.ConfigureAwait(false) + blocked.GetAwaiter().GetResult();
#pragma warning restore WD2002, MA0042
    }
    [Effects("unsafe")] public static unsafe int Pointer(int* number) => *number;
    [Effects("unsafe")] public static unsafe int StackPointer()
    {
        var numbers = stackalloc int[2];
        numbers[0] = 1;
        return numbers[0];
    }

#pragma warning disable MA0155, WD2001 // fixture: an async void method is what the tests look for
    [Effects("async-void")] public static async void FireAndForget(Task task) => await task;
#pragma warning restore MA0155, WD2001
    [Effects("reflection")] public static object? Create(Type type) => Activator.CreateInstance(type);
}
