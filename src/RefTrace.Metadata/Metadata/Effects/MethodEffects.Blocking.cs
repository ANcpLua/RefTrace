using System.Reflection.Metadata;

namespace RefTrace.Metadata;

// Whether a GetResult waits: the ways that lead to it, and what they know about the task.
internal sealed partial class MethodEffects
{
    // task.GetAwaiter().GetResult() blocks when the code can come to it, from its start or from where it makes the task, without
    // having made sure of the task: by a check such as `if (task.IsCompleted)`, or by an await of it or of what it was handed
    // to, as Task.WhenAll. An await ends in GetResult as well, and asks the awaiter for IsCompleted in between.
    private bool IsTakenUnasked()
    {
        var canAwait = _method.StateMachineOwner is not null || _method.IsRuntimeAsync;
        var awaiter = _index - 1;
        while (awaiter >= 0 && CalledAt(awaiter) is not ("GetAwaiter" or "get_IsCompleted")) awaiter--;
        if (CalledAt(awaiter) != "GetAwaiter") return !canAwait;
        // What task.ConfigureAwait(false) returns lies in a variable of its own.
        if (IsStore(awaiter - 2) && CalledAt(awaiter - 3) == "ConfigureAwait") awaiter -= 4;
        var task = awaiter - 1;
        // One that lies on the stack since before another variable was set is used only here.
        if (MakesTask(task) || IsStore(task)) return true;

        var stores = Enumerable.Range(0, _operations.Count).Where(i => IsStore(i) && PlaceAt(i) == PlaceAt(task)).ToLookup(i => MakesTask(i - 1));
        HashSet<(int Index, bool IsHandedOn)> seen = [];
        // A task that comes from a list or out of Task.WhenAny is in other hands from the start.
        Stack<(int Index, bool IsHandedOn)> ways = new([(0, PlaceAt(task) < 0 || stores[false].Any()), .. stores[true].Select(static i => (i + 1, false))]);
        // What came before a handler is not known. Where it can be an await of the task, that counts for it.
        if (!canAwait)
            foreach (var handler in _caught.Keys) ways.Push((handler, false));
        while (ways.TryPop(out var way))
        {
            var (index, isHandedOn) = way;
            if (index == awaiter) return true;
            if (!seen.Add(way)) continue;
            isHandedOn |= ReadsSame(index, task) && !IsCheck(index + 1);
            // A runtime-async method has AsyncHelpers.Await for an await.
            if (canAwait && isHandedOn && CalledAt(index) is "GetResult" or "Await") continue;
            var operation = At(index);
            if (index + 1 < _operations.Count && !IsFinishedBehind(index, isJump: false, task)
                && operation.Code is not (ILOpCode.Br or ILOpCode.Br_s or ILOpCode.Leave or ILOpCode.Leave_s or ILOpCode.Ret or ILOpCode.Throw or ILOpCode.Rethrow or ILOpCode.Endfinally))
                ways.Push((index + 1, isHandedOn));
            if (IsResumption(index) || IsFinishedBehind(index, isJump: true, task)) continue;
            int[] targets = operation.Code is >= ILOpCode.Br_s and <= ILOpCode.Blt_un or ILOpCode.Leave or ILOpCode.Leave_s ? [operation.Operand] : operation.Targets ?? [];
            foreach (var target in targets) ways.Push((IndexAt(target), isHandedOn));
        }
        return false;
    }

    private IlOperation At(int index) => _operations.ElementAtOrDefault(index);
    private string? CalledAt(int index) => At(index) is { Code: ILOpCode.Call or ILOpCode.Callvirt } call ? MethodAt(call.Operand).Name : null;
    private bool MakesTask(int index) => CalledAt(index) is { } name and not ("GetResult" or "Await") && !name.StartsWith("get_", StringComparison.Ordinal);
    private bool IsCheck(int index) => CalledAt(index) is "get_IsCompleted" or "get_IsCompletedSuccessfully" or "get_IsFaulted" or "get_IsCanceled";
    private bool IsStore(int index)
        => At(index).Code is >= ILOpCode.Stloc_0 and <= ILOpCode.Stloc_3 or ILOpCode.Stloc or ILOpCode.Stloc_s or ILOpCode.Starg or ILOpCode.Starg_s or ILOpCode.Stfld or ILOpCode.Stsfld;

    // The variable, field or property that an instruction reads or writes: its number, or the token of the field or the getter.
    // An element of a list has none.
    private int PlaceAt(int index)
    {
        var operation = At(index);
        return operation.Code switch
        {
            >= ILOpCode.Ldarg_0 and <= ILOpCode.Ldarg_3 => operation.Code - ILOpCode.Ldarg_0,
            ILOpCode.Ldarg or ILOpCode.Ldarg_s => operation.Operand,
            >= ILOpCode.Ldloc_0 and <= ILOpCode.Ldloc_3 => _argumentCount + (operation.Code - ILOpCode.Ldloc_0),
            ILOpCode.Ldloc or ILOpCode.Ldloc_s => _argumentCount + operation.Operand,
            ILOpCode.Call or ILOpCode.Callvirt when CalledAt(index) is "get_Item" or "get_Current" or "get_Value" => -1,
            ILOpCode.Ldfld or ILOpCode.Ldflda or ILOpCode.Stfld or ILOpCode.Ldsfld or ILOpCode.Ldsflda or ILOpCode.Stsfld
                or ILOpCode.Call or ILOpCode.Callvirt => operation.Operand,
            _ => AssignedVariable(operation)
        };
    }

    private bool ReadsSame(int left, int right)
    {
        if (PlaceAt(left) != PlaceAt(right)) return false;
        // A field and a property are those of an object, which the instruction before has read.
        var isOfObject = At(left).Code is ILOpCode.Ldfld or ILOpCode.Ldflda || CalledAt(left) is not null && MethodAt(At(left).Operand).HasThis;
        return !isOfObject || ReadsSame(left - 1, right - 1);
    }

    // Whether the code goes this way from a branch only when the task is finished, which the instruction `task` reads.
    private bool IsFinishedBehind(int branch, bool isJump, int task)
    {
        if (At(branch).Code is not (ILOpCode.Brtrue or ILOpCode.Brtrue_s or ILOpCode.Brfalse or ILOpCode.Brfalse_s)) return false;
        var isTrue = (At(branch).Code is ILOpCode.Brtrue or ILOpCode.Brtrue_s) == isJump;
        var asked = branch - 1;
        // A Debug build keeps the answer in a variable, and turns it around by comparing it with 0.
        if (IsStore(asked - 1) && PlaceAt(asked - 1) == PlaceAt(asked)) asked -= 2;
        if (At(asked).Code == ILOpCode.Ceq && At(asked - 1).Code == ILOpCode.Ldc_i4_0) (isTrue, asked) = (!isTrue, asked - 2);
        // `task.IsCompleted && isOpen` is one `and` where the second one is only a variable.
        if (At(asked).Code == ILOpCode.And)
            while (asked > 0 && CalledAt(asked) is null && !IsStore(asked)) asked--;
        return isTrue && IsCheck(asked) && ReadsSame(asked - 1, task);
    }

    // The MoveNext of an async method goes on behind an await by a jump on its state, which is its first variable. That of an
    // iterator, which returns a bool, begins by one.
    private bool IsResumption(int jump)
    {
        var tested = jump - 1;
        while (At(tested).Code is >= ILOpCode.Ldc_i4_m1 and <= ILOpCode.Ldc_i4 or ILOpCode.Sub) tested--;
        return _method is { StateMachineOwner: not null, Return.IsVoid: true } && At(tested).Code == ILOpCode.Ldloc_0;
    }
}
