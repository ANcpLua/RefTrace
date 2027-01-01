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

// The delegate lies in the same list as the items, and it is no item: closing what Take returns changes nothing static.
public sealed class HandlerQueue<T>
{
    private delegate bool Handler(T item);
    private static readonly Handler s_any = static _ => true;
    private readonly List<object> _entries = [];

    [Effects("mutates-state")] public T Take(T item) => Take(item, s_any);
    [Effects("mutates-argument")] public static void Shorten(HandlerQueue<Stream> queue, Stream stream) => queue.Take(stream).SetLength(0);

    [Effects("mutates-state")] private T Take(T item, Handler handler)
    {
        _entries.Add(item!);
        _entries.Add(handler);
        return (T)_entries[0];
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
    [Effects] public static int TakeIfFinished(ValueTask<int> task) => task.IsCompletedSuccessfully ? task.GetAwaiter().GetResult() : 0;
    [Effects("sync-over-async")] public static void BlockAtTheEnd(Task task)
    {
        try { ArgumentNullException.ThrowIfNull(task); }
        finally { task.GetAwaiter().GetResult(); }
    }

    [Effects] public static async Task<int> Await(Task<int> task) => await task;
    [RuntimeAsyncMethodGeneration(false), Effects] public static async Task<int> AwaitInStateMachine(Task<int> task) => await task;
    [RuntimeAsyncMethodGeneration(false), Effects] public static async IAsyncEnumerable<int> AwaitInAsyncIterator(Task<int> first, Task<int> second)
    {
        yield return await first + await second.ConfigureAwait(false);
    }

    [Effects("sync-over-async")] public static IEnumerable<int> BlockInIterator(Task<int> task)
    {
        yield return task.GetAwaiter().GetResult();
    }

#pragma warning disable WD2002, MA0042 // fixture: async methods that take the result of a task without waiting for it
    [RuntimeAsyncMethodGeneration(false), Effects("sync-over-async")] public static async Task<int> BlockInStateMachine(Task<int> first, Task<int> second)
        => await first + second.ConfigureAwait(false).GetAwaiter().GetResult();

    [RuntimeAsyncMethodGeneration(false), Effects("sync-over-async")] public static async Task<int> BlockOnUnfinished(Task<int> task)
    {
        if (!task.IsCompleted) return task.GetAwaiter().GetResult();
        return await task;
    }

    [RuntimeAsyncMethodGeneration(false), Effects("sync-over-async")] public static async Task<int> BlockOnTheOther(Task<int> first, Task<int> second)
    {
        if (first.IsCompleted) return second.GetAwaiter().GetResult();
        return await first;
    }

    [RuntimeAsyncMethodGeneration(false), Effects("sync-over-async")] public static async Task<int> BlockUnlessAsync(Task<int> task, bool isAsync)
    {
        if (isAsync) await task;
        return task.GetAwaiter().GetResult();
    }

    [RuntimeAsyncMethodGeneration(false), Effects] public static async Task<int> TakeFinished(Task<int> task)
    {
        if (task.IsCompletedSuccessfully) return task.GetAwaiter().GetResult();
        return await task;
    }

    [RuntimeAsyncMethodGeneration(false), Effects] public static async Task<int> TakeAfterWhenAll(Task<int> first, Task<int> second)
    {
        await Task.WhenAll(first, second);
        return first.GetAwaiter().GetResult() + second.GetAwaiter().GetResult();
    }

    [Effects] public static async Task<int> TakeAfterRuntimeWhenAll(Task<int> first, Task<int> second)
    {
        await Task.WhenAll(first, second);
        return first.GetAwaiter().GetResult() + second.GetAwaiter().GetResult();
    }
#pragma warning restore WD2002, MA0042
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
