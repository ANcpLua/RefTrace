using System.Reflection.Metadata;

namespace RefTrace.Metadata;

// Whether a GetResult waits: the ways that lead to it, and what they know about the task.
internal sealed partial class MethodEffects
{
    // task.GetAwaiter().GetResult() blocks when a way leads to it, from the start, from a handler or from where the task is set, on
    // which nothing made sure of this very task: neither a check such as `if (task.IsCompleted)` nor an await of it.
    private bool IsTakenUnasked()
    {
        // An await ends in GetResult as well, and has asked the same awaiter for IsCompleted.
        if (CalledAt(_index - 3) != "GetAwaiter" || !IsKept(_index - 1))
            return _method.StateMachineOwner is null && !_method.IsRuntimeAsync
                || !Enumerable.Range(2, _index - 1).Any(back => CalledAt(_index - back) == "get_IsCompleted" && ReadsSame(_index - back - 1, _index - 1));
        var task = TaskTakenAt(_index);
        if (PlaceAt(task) < 0) return true;

        HashSet<int> seen = [];
        Stack<int> ways = new([0, .. _caught.Keys, .. Enumerable.Range(1, _operations.Count - 1).Where(i => IsSetAt(i - 1, task))]);
        while (ways.TryPop(out var index))
        {
            if (index == task) return true;
            if (!seen.Add(index) || ReadsSame(TaskTakenAt(index), task)) continue;
            var operation = At(index);
            if (index + 1 < _operations.Count && !IsFinishedBehind(index, isJump: false, task)
                && operation.Code is not (ILOpCode.Br or ILOpCode.Br_s or ILOpCode.Leave or ILOpCode.Leave_s or ILOpCode.Ret or ILOpCode.Throw or ILOpCode.Rethrow or ILOpCode.Endfinally))
                ways.Push(index + 1);
            if (IsResumption(index) || IsFinishedBehind(index, isJump: true, task)) continue;
            int[] targets = operation.Code is >= ILOpCode.Br_s and <= ILOpCode.Blt_un or ILOpCode.Leave or ILOpCode.Leave_s ? [operation.Operand] : operation.Targets ?? [];
            foreach (var target in targets) ways.Push(IndexAt(target));
        }
        return false;
    }

    private IlOperation At(int index) => _operations.ElementAtOrDefault(index);
    private string? CalledAt(int index) => At(index) is { Code: ILOpCode.Call or ILOpCode.Callvirt } call ? MethodAt(call.Operand).Name : null;
    private bool IsReference(int index) => At(index).Code is ILOpCode.Ldarga or ILOpCode.Ldarga_s or ILOpCode.Ldloca or ILOpCode.Ldloca_s or ILOpCode.Ldflda or ILOpCode.Ldsflda;
    private bool IsCheck(int index) => CalledAt(index) is "get_IsCompleted" or "get_IsCompletedSuccessfully" or "get_IsFaulted" or "get_IsCanceled";

    // The variable, field or property that an instruction reads or writes: its number, or the token of the field or the getter.
    // What a call returns and an element of a list can be another task each time, so they have none.
    private int PlaceAt(int index)
    {
        var operation = At(index);
        return operation.Code switch
        {
            >= ILOpCode.Ldarg_0 and <= ILOpCode.Ldarg_3 => operation.Code - ILOpCode.Ldarg_0,
            ILOpCode.Ldarg or ILOpCode.Ldarg_s => operation.Operand,
            >= ILOpCode.Ldloc_0 and <= ILOpCode.Ldloc_3 => _argumentCount + (operation.Code - ILOpCode.Ldloc_0),
            ILOpCode.Ldloc or ILOpCode.Ldloc_s => _argumentCount + operation.Operand,
            ILOpCode.Ldfld or ILOpCode.Ldflda or ILOpCode.Stfld or ILOpCode.Ldsfld or ILOpCode.Ldsflda or ILOpCode.Stsfld => operation.Operand,
            ILOpCode.Call or ILOpCode.Callvirt when MethodAt(operation.Operand) is { Parameters.Length: 0 } getter && getter.Name.StartsWith("get_", StringComparison.Ordinal) => operation.Operand,
            _ => AssignedVariable(operation)
        };
    }

    // A field and a call without parameters are those of an object, which the instruction before has read.
    private bool IsOfObject(int index)
        => At(index).Code is ILOpCode.Ldfld or ILOpCode.Ldflda || CalledAt(index) is not null && MethodAt(At(index).Operand) is { HasThis: true, Parameters.Length: 0 };

    // Where a jump leads behind a read, as in (isFirst ? first : second).IsCompleted, the value can be another one.
    private bool ReadsSame(int left, int right)
        => PlaceAt(left) >= 0 && PlaceAt(left) == PlaceAt(right) && !_cfg.IsJumpTarget[left + 1] && !_cfg.IsJumpTarget[right + 1]
            && (!IsOfObject(left) || ReadsSame(left - 1, right - 1));

    // The task, or the object it belongs to, is stored to or handed out by reference: everything but the way in which `task` reads it.
    // For get_Current that is set_Current. A ValueTask is read by reference as well, but only for a call on it.
    private bool IsSetAt(int index, int task)
        => PlaceAt(index) == PlaceAt(task) && (At(index).Code != At(task).Code || IsReference(index) && !IsOfObject(index + 1))
            || CalledAt(task) is { } getter && CalledAt(index) == "s" + getter[1..]
            || IsOfObject(task) && IsSetAt(index, task - 1);

    // Where the task was read whose result is taken here, by GetResult, which ends an await as well, or in a runtime-async method by
    // AsyncHelpers.Await. What task.ConfigureAwait(false) returns lies in a variable of its own.
    private int TaskTakenAt(int index)
    {
        if (CalledAt(index) == "Await") return CalledAt(index - 1) == "ConfigureAwait" ? index - 3 : index - 1;
        if (CalledAt(index) != "GetResult") return -1;
        var awaiter = index - 2;
        while (awaiter > 0 && (CalledAt(awaiter) != "GetAwaiter" || PlaceAt(awaiter + 1) != PlaceAt(index - 1))) awaiter--;
        return IsKept(awaiter - 1) && CalledAt(awaiter - 3) == "ConfigureAwait" ? awaiter - 5 : awaiter - 1;
    }

    // Put into a variable and read from it at once.
    private bool IsKept(int read)
        => PlaceAt(read) >= 0 && PlaceAt(read) == PlaceAt(read - 1) && !_cfg.IsJumpTarget[read] && !_cfg.IsJumpTarget[read - 1];

    // Whether the code goes this way from a branch only when the task is finished.
    private bool IsFinishedBehind(int branch, bool isJump, int task)
    {
        if (At(branch).Code is not (ILOpCode.Brtrue or ILOpCode.Brtrue_s or ILOpCode.Brfalse or ILOpCode.Brfalse_s)) return false;
        var isTrue = (At(branch).Code is ILOpCode.Brtrue or ILOpCode.Brtrue_s) == isJump;
        var asked = branch - 1;
        // A Debug build keeps the answer in a variable, and turns it around by comparing it with 0.
        if (IsKept(asked)) asked -= 2;
        if (At(asked).Code == ILOpCode.Ceq && At(asked - 1).Code == ILOpCode.Ldc_i4_0) (isTrue, asked) = (!isTrue, asked - 2);
        // `task.IsCompleted && isOpen` is one `and` where isOpen is only a variable or a field.
        if (At(asked).Code == ILOpCode.And) asked -= At(asked - 1).Code == ILOpCode.Ldfld ? 3 : 2;
        // Where two ways meet in between, the answer can be that of the other one.
        return isTrue && IsCheck(asked) && ReadsSame(asked - 1, task) && !Enumerable.Range(asked + 1, branch - asked).Any(i => _cfg.IsJumpTarget[i]);
    }

    // The MoveNext of an async method goes on behind an await by a jump on its state, which is its first variable. That of an
    // iterator begins by one.
    private bool IsResumption(int jump)
    {
        if (_method.StateMachineOwner is not { } owner || owner.Return.Name.StartsWith("System.Collections.", StringComparison.Ordinal)) return false;
        var tested = jump - 1;
        while (At(tested).Code is >= ILOpCode.Ldc_i4_m1 and <= ILOpCode.Ldc_i4 or ILOpCode.Sub) tested--;
        return At(tested).Code == ILOpCode.Ldloc_0;
    }
}
