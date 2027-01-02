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

public sealed class Pending(Task<int> work)
{
    public Task<int> Work { get; set; } = work;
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
    [Effects("sync-over-async")] public static int BlockOnOtherElement(Task<int>[] tasks) => tasks[0].IsCompleted ? tasks[1].GetAwaiter().GetResult() : 0;
    [Effects("sync-over-async")] public static int BlockOnOtherWork(Pending first, Pending second) => first.Work.IsCompleted ? second.Work.GetAwaiter().GetResult() : 0;
    [Effects("sync-over-async")] public static int BlockOnEither(Task<int> task, bool isOpen, bool force) => (isOpen ? task.IsCompleted : force) ? task.GetAwaiter().GetResult() : 0;
    [Effects("sync-over-async")] public static int BlockOnFirst(Task<int> first, Task<int> second, bool isFirst) => (isFirst ? first : second).IsCompleted ? first.GetAwaiter().GetResult() : 0;
    [Effects("sync-over-async")] public static int BlockOnSecond(Task<int> first, Task<int> second, bool isFirst) => first.IsCompleted ? (isFirst ? first : second).GetAwaiter().GetResult() : 0;
    [Effects("sync-over-async")] public static int BlockWhileItRuns(Task<int> task, bool isOpen) => !task.IsCompleted && isOpen ? task.GetAwaiter().GetResult() : 0;
    [Effects("sync-over-async")] public static int BlockOnReplaced(Task<int> task, Task<int> other)
    {
        if (!task.IsCompleted) return 0;
        task = other;
        return task.GetAwaiter().GetResult();
    }

    [Effects("mutates-argument", "sync-over-async")] public static int BlockOnReplacedWork(Pending pending, Task<int> next)
    {
        if (!pending.Work.IsCompleted) return 0;
        pending.Work = next;
        return pending.Work.GetAwaiter().GetResult();
    }

    [Effects("sync-over-async")] public static int BlockOnReplacedOwner(Pending pending, Pending next)
    {
        if (!pending.Work.IsCompleted) return 0;
        pending = next;
        return pending.Work.GetAwaiter().GetResult();
    }

    [Effects("mutates-argument", "sync-over-async")] public static int BlockOnDequeued(Queue<ValueTask<int>> queue)
    {
        if (!queue.TryDequeue(out var task) || !task.IsCompleted) return 0;
        queue.TryDequeue(out task);
        return task.GetAwaiter().GetResult();
    }

    [Effects("sync-over-async")] public static int BlockOnFirstAwaiter(Task<int> first, Task<int> second)
    {
        if (!second.IsCompleted) return 0;
        var waiting = first.GetAwaiter();
        var finished = second.GetAwaiter();
        return waiting.GetResult() + finished.GetResult();
    }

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

    [RuntimeAsyncMethodGeneration(false), Effects("sync-over-async")] public static async Task<int> BlockOnElement(List<Task<int>> tasks, Task other)
    {
        await other;
        return tasks[0].GetAwaiter().GetResult();
    }

    [RuntimeAsyncMethodGeneration(false), Effects("sync-over-async")] public static async Task<int> BlockOnUnawaited(Task<int> task)
    {
        if (!task.GetAwaiter().IsCompleted) return task.GetAwaiter().GetResult();
        return await task;
    }

    [RuntimeAsyncMethodGeneration(false), Effects("sync-over-async")] public static async Task<int> BlockOnKeptAwaiter(Task<int> task, Task other)
    {
        var awaiter = task.GetAwaiter();
        await other;
        return awaiter.GetResult();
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

    [Effects("sync-over-async")] public static async IAsyncEnumerable<int> BlockInAsyncIterator(Task<int> task, Task other)
    {
        yield return 1;
        await other;
        yield return task.GetAwaiter().GetResult();
    }

    [Effects] public static async IAsyncEnumerable<int> TakeInAsyncIterator(Task<int> task)
    {
        await task;
        yield return task.GetAwaiter().GetResult();
    }

    [RuntimeAsyncMethodGeneration(false), Effects] public static async Task<int> TakeAfterAwait(Task<int> task, Task other)
    {
        await ((Task)task).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await other;
        return task.GetAwaiter().GetResult();
    }

    [Effects] public static async Task<int> TakeAfterRuntimeAwait(Task<int> task)
    {
        await ((Task)task).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        return task.GetAwaiter().GetResult();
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
