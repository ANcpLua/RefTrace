using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;

namespace RefTrace.Metadata;

// Follows every value of one method body back to its owner: a parameter, this, a static field, or something the
// method made itself. Variables are followed along the control flow; what objects hold is collected over the whole
// body, so a write counts wherever in the body the object got its owner.
internal sealed partial class MethodEffects
{
    private const int MaxPasses = 12;
    private const int MaxReadDepth = 8;

    private sealed class Frame(int[][] variables, List<EffectValue> stack, bool[]? variableMayBeNull = null, NullCheck?[]? variableNullTest = null,
        bool[]? variableAwaited = null, AwaitedCheck?[]? variableAwaitedTest = null)
    {
        public int[][] Variables { get; } = variables;
        public bool[] VariableMayBeNull { get; } = variableMayBeNull ?? new bool[variables.Length];
        public NullCheck?[] VariableNullTest { get; } = variableNullTest ?? new NullCheck?[variables.Length];
        public bool[] VariableAwaited { get; } = variableAwaited ?? new bool[variables.Length];
        public AwaitedCheck?[] VariableAwaitedTest { get; } = variableAwaitedTest ?? new AwaitedCheck?[variables.Length];
        public List<EffectValue> Stack { get; } = stack;
        public Frame Copy() => new((int[][])Variables.Clone(), [.. Stack], (bool[])VariableMayBeNull.Clone(), (NullCheck?[])VariableNullTest.Clone(),
            (bool[])VariableAwaited.Clone(), (AwaitedCheck?[])VariableAwaitedTest.Clone());
    }

    private readonly EffectProgram _program;
    private readonly OwnerPaths _paths;
    private readonly TypeRelations _types;
    private readonly Func<EffectMethod, EffectSummary> _summaryOf;
    private readonly bool _cultureIsFixed;
    private readonly bool _settleObjects;
    private readonly EffectMethod _method;
    private readonly EffectAssembly _assembly;
    private readonly MethodCfg _cfg;
    private readonly IReadOnlyList<IlOperation> _operations;
    private readonly ImmutableArray<EffectType> _variableTypes;
    private readonly int _argumentCount;
    private readonly List<EffectNode> _nodes = [];
    private readonly Dictionary<(int Site, int Part), EffectNode> _made = [];
    private readonly Dictionary<int, EffectNode> _variables = [];
    private readonly Dictionary<int, EffectNode> _variableFields = [];
    private readonly Dictionary<(int Holder, string Field), EffectNode> _cells = [];
    private readonly Dictionary<(int Holder, string Field), EffectNode> _cellFields = [];
    private readonly Dictionary<int, List<EffectNode>> _cellFieldsByHolder = [];
    private readonly Dictionary<int, EffectNode> _owned = [];
    private readonly HashSet<int> _ownWrites = [];
    private readonly HashSet<int> _stackAllocations = [];
    private readonly HashSet<int> _spanAllocations = [];
    private readonly List<int>?[] _handlersAt;
    private readonly Dictionary<int, EffectType?> _caught;
    // Where the code goes on after each finally block, by the block's first instruction.
    private readonly Dictionary<int, HashSet<int>> _afterFinally = [];
    private readonly Frame?[] _entries;
    private readonly PriorityQueue<int, int> _pending = new();
    private readonly bool[] _inPending;
    private readonly MethodFacts _facts = new();
    private int[] _returned = [];
    private Frame _frame = new([], []);
    private int _blockStart;
    private int _index;
    private int _offset;
    private bool _heapChanged;

    public MethodEffects(EffectProgram program, OwnerPaths paths, TypeRelations types, Func<EffectMethod, EffectSummary> summaryOf,
        bool cultureIsFixed, EffectMethod method, bool settleObjects = false)
    {
        _program = program;
        _paths = paths;
        _types = types;
        _summaryOf = summaryOf;
        _cultureIsFixed = cultureIsFixed;
        _settleObjects = settleObjects;
        _method = method;
        _assembly = method.Assembly;
        _cfg = method.Cfg;
        _operations = _cfg.Operations;
        _variableTypes = _cfg.VariableTypes;
        _argumentCount = method.ArgumentCount;
        _handlersAt = _cfg.HandlersAt;
        _caught = _cfg.Caught;
        _entries = new Frame?[_operations.Count];
        _inPending = new bool[_operations.Count];
        _nodes.Add(new(0, EffectNodeKind.Unknown));
    }

    private int IndexAt(int offset) => _cfg.IndexAt(_method, offset);

    public (EffectSummary Summary, MethodFacts Facts) Run()
    {
        for (var pass = 0; pass < MaxPasses; pass++)
        {
            _heapChanged = false;
            _facts.Clear();
            _ownWrites.Clear();
            _returned = [];
            RunBlocks();
            if (!_heapChanged) break;
        }
        foreach (var site in _stackAllocations.Except(_spanAllocations).Order())
            _facts.Add(new DirectFact(EffectKind.Unsafe, null, site, nameof(ILOpCode.Localloc), new(_assembly.Name, _method.Type.Name, _method.Name),
                "Allocates unmanaged stack memory that is not held by a span."));
        return (Summarize(), _facts);
    }

    private void EnqueuePending(int target)
    {
        if (!_inPending[target])
        {
            _inPending[target] = true;
            _pending.Enqueue(target, target);
        }
    }

    private void RunBlocks()
    {
        Array.Clear(_entries);
        _pending.Clear();
        Array.Clear(_inPending);
        var variables = new int[_variableTypes.Length][];
        for (var i = 0; i < variables.Length; i++) variables[i] = i < _argumentCount ? Argument(i) : [];
        Flow(0, new(variables, []));
        while (_pending.TryDequeue(out var start, out _))
        {
            _inPending[start] = false;
            _blockStart = start;
            _frame = _entries[start]!.Copy();
            FlowToHandlers(start);
            for (_index = start; ; _index++)
            {
                if (_index >= _operations.Count) break;
                if (_index != start && (_entries[_index] is not null || _cfg.IsJumpTarget[_index]))
                {
                    Flow(_index, _frame);
                    break;
                }
                _offset = _operations[_index].Offset;
                if (!Step(_operations[_index])) break;
            }
        }
    }

    private void Flow(int target, Frame from)
    {
        if (target >= _operations.Count) return;
        var entry = _entries[target];
        if (entry is null)
        {
            _entries[target] = from.Copy();
            EnqueuePending(target);
            return;
        }
        var changed = false;
        for (var i = 0; i < entry.Variables.Length; i++)
        {
            var merged = NodeSets.Union(entry.Variables[i], from.Variables[i]);
            if (!ReferenceEquals(merged, entry.Variables[i]))
            {
                entry.Variables[i] = merged;
                changed = true;
            }
            if (from.VariableMayBeNull[i] && !entry.VariableMayBeNull[i])
            {
                entry.VariableMayBeNull[i] = true;
                changed = true;
            }
            if (entry.VariableNullTest[i] is not null && entry.VariableNullTest[i] != from.VariableNullTest[i])
            {
                entry.VariableNullTest[i] = null;
                changed = true;
            }
            if (entry.VariableAwaited[i] && !from.VariableAwaited[i])
            {
                entry.VariableAwaited[i] = false;
                changed = true;
            }
            if (entry.VariableAwaitedTest[i] is not null && entry.VariableAwaitedTest[i] != from.VariableAwaitedTest[i])
            {
                entry.VariableAwaitedTest[i] = null;
                changed = true;
            }
        }
        for (var i = 0; i < Math.Min(entry.Stack.Count, from.Stack.Count); i++)
        {
            var (left, right) = (entry.Stack[i], from.Stack[i]);
            var nodes = NodeSets.Union(left.Nodes, right.Nodes);
            // From unknown to one type to mixed, and never back: a loop has to settle.
            var type = left.Type is null ? right.Type : right.Type is null || string.Equals(left.Type.Display, right.Type.Display, StringComparison.Ordinal) ? left.Type : EffectType.Mixed;
            var literal = string.Equals(left.Literal, right.Literal, StringComparison.Ordinal) ? left.Literal : null;
            var function = left.Function ?? right.Function;
            var functionIsVirtual = left.FunctionIsVirtual || right.FunctionIsVirtual;
            var mayBeNull = left.MayBeNull || right.MayBeNull;
            var isNullLiteral = left.IsNullLiteral && right.IsNullLiteral;
            var sourceVariable = left.SourceVariable == right.SourceVariable ? left.SourceVariable : -1;
            var nullTest = left.NullTest == right.NullTest ? left.NullTest : null;
            var isAwaited = left.IsAwaited && right.IsAwaited;
            var awaitedTest = left.AwaitedTest == right.AwaitedTest ? left.AwaitedTest : null;
            if (ReferenceEquals(nodes, left.Nodes) && ReferenceEquals(type, left.Type)
                && string.Equals(literal, left.Literal, StringComparison.Ordinal)
                && ReferenceEquals(function, left.Function) && functionIsVirtual == left.FunctionIsVirtual
                && mayBeNull == left.MayBeNull && isNullLiteral == left.IsNullLiteral
                && sourceVariable == left.SourceVariable && nullTest == left.NullTest
                && isAwaited == left.IsAwaited && awaitedTest == left.AwaitedTest)
                continue;
            entry.Stack[i] = new(nodes, type, literal, function, functionIsVirtual, mayBeNull, isNullLiteral, sourceVariable, nullTest, isAwaited, awaitedTest);
            changed = true;
        }
        if (changed) EnqueuePending(target);
    }

    private void FlowToHandlers(int index)
    {
        if (index >= _handlersAt.Length || _handlersAt[index] is not { } handlers) return;
        foreach (var handler in handlers)
            Flow(handler, new(_frame.Variables, [new([Unknown.Id], _caught[handler])],
                (bool[])_frame.VariableMayBeNull.Clone(), variableAwaited: (bool[])_frame.VariableAwaited.Clone()));
    }

    private EffectNode Unknown => _nodes[0];

    private EffectValue Pop()
    {
        var stack = _frame.Stack;
        if (stack.Count == 0) return EffectValue.None;
        var value = stack[^1];
        stack.RemoveAt(stack.Count - 1);
        return value;
    }

    private void Push(int[] nodes, EffectType? type) => _frame.Stack.Add(new(nodes, type));
    private void Push(EffectValue value) => _frame.Stack.Add(value);
    private EffectType TypeAt(int token) => _assembly.TypeOf(MetadataTokens.EntityHandle(token));
    private EffectFieldReference FieldAt(int token) => _program.FieldOf(_assembly, MetadataTokens.EntityHandle(token));
    private EffectMethodReference MethodAt(int token) => _program.MethodOf(_assembly, MetadataTokens.EntityHandle(token));
    private EffectType? Constraint => _index > 0 && _operations[_index - 1].Code == ILOpCode.Constrained ? TypeAt(_operations[_index - 1].Operand)
        : _index > 1 && _operations[_index - 1].Code == ILOpCode.Tail && _operations[_index - 2].Code == ILOpCode.Constrained ? TypeAt(_operations[_index - 2].Operand) : null;

    private bool Jump(int offset)
    {
        Flow(IndexAt(offset), _frame);
        return true;
    }

    // A variable that a finally block assigns has that value where the code goes on.
    private void LeaveThroughFinally(IlOperation leave)
    {
        foreach (var region in _method.Body.ExceptionRegions)
        {
            bool Covers(int offset) => offset >= region.TryOffset && offset < region.TryOffset + region.TryLength;
            if (region.Kind != ExceptionRegionKind.Finally || !Covers(leave.Offset) || Covers(leave.Operand)) continue;
            var handler = IndexAt(region.HandlerOffset);
            if (!_afterFinally.TryGetValue(handler, out var targets)) _afterFinally[handler] = targets = [];
            if (targets.Add(IndexAt(leave.Operand)) && _entries[handler] is not null) EnqueuePending(handler);
        }
    }

    // The other variables come straight from the leave: this block has seen every value they had inside the try.
    private void ResumeAfter(ExceptionRegion region)
    {
        var start = IndexAt(region.HandlerOffset);
        if (!_afterFinally.TryGetValue(start, out var targets)) return;
        var assigned = new int[_frame.Variables.Length][];
        Array.Fill(assigned, []);
        var assignedMayBeNull = new bool[_frame.Variables.Length];
        var assignedAwaited = (bool[])_frame.VariableAwaited.Clone();
        for (var i = start; i < _operations.Count && _operations[i].Offset < region.HandlerOffset + region.HandlerLength; i++)
            if (AssignedVariable(_operations[i]) is >= 0 and var variable)
            {
                assigned[variable] = _frame.Variables[variable];
                assignedMayBeNull[variable] = _frame.VariableMayBeNull[variable];
                assignedAwaited[variable] = _frame.VariableAwaited[variable];
            }
        foreach (var target in targets) Flow(target, new(assigned, [], assignedMayBeNull, variableAwaited: assignedAwaited));
    }

    private int AssignedVariable(IlOperation operation) => operation.Code switch
    {
        ILOpCode.Stloc_0 or ILOpCode.Stloc_1 or ILOpCode.Stloc_2 or ILOpCode.Stloc_3 => _argumentCount + (operation.Code - ILOpCode.Stloc_0),
        ILOpCode.Stloc or ILOpCode.Stloc_s or ILOpCode.Ldloca or ILOpCode.Ldloca_s => _argumentCount + operation.Operand,
        ILOpCode.Starg or ILOpCode.Starg_s or ILOpCode.Ldarga or ILOpCode.Ldarga_s => operation.Operand,
        _ => -1
    };

    private void LoadVariable(int variable)
    {
        var type = _variableTypes[variable];
        Push(new(type.IsImmutableLeaf ? [] : VariableValue(variable), type,
            MayBeNull: _frame.VariableMayBeNull[variable],
            SourceVariable: variable,
            NullTest: _frame.VariableNullTest[variable],
            IsAwaited: _frame.VariableAwaited[variable],
            AwaitedTest: _frame.VariableAwaitedTest[variable]));
    }

    private void StoreVariable(int variable)
    {
        var value = Pop();
        _frame.Variables[variable] = _variableTypes[variable].IsImmutableLeaf ? [] : value.Nodes;
        _frame.VariableMayBeNull[variable] = value.MayBeNull;
        _frame.VariableNullTest[variable] = value.NullTest;
        _frame.VariableAwaited[variable] = value.IsAwaited;
        _frame.VariableAwaitedTest[variable] = value.AwaitedTest;
        InvalidateNullTestsFor(variable);
        FlowToHandlers(_index);
    }

    private void InvalidateNullTestsFor(int variable)
    {
        for (var i = 0; i < _frame.VariableNullTest.Length; i++)
        {
            if (_frame.VariableNullTest[i]?.Variable == variable)
                _frame.VariableNullTest[i] = null;
            if (_frame.VariableAwaitedTest[i]?.Variable == variable)
                _frame.VariableAwaitedTest[i] = null;
        }
        for (var i = 0; i < _frame.Stack.Count; i++)
        {
            var item = _frame.Stack[i];
            var clearNullTest = item.NullTest?.Variable == variable;
            var clearAwaitedTest = item.AwaitedTest?.Variable == variable;
            var clearSource = item.SourceVariable == variable;
            if (clearNullTest || clearAwaitedTest || clearSource)
                _frame.Stack[i] = item with
                {
                    NullTest = clearNullTest ? null : item.NullTest,
                    AwaitedTest = clearAwaitedTest ? null : item.AwaitedTest,
                    SourceVariable = clearSource ? -1 : item.SourceVariable
                };
        }
    }

    private static void RefineNonNull(Frame branch, EffectValue condition, bool prevWasDup, bool truthyBranch)
    {
        if (truthyBranch)
        {
            if (condition.SourceVariable >= 0)
                branch.VariableMayBeNull[condition.SourceVariable] = false;
            if (prevWasDup && branch.Stack.Count > 0)
                branch.Stack[^1] = branch.Stack[^1] with { MayBeNull = false, IsNullLiteral = false };
            if (condition.NullTest is { TrueWhenNull: false } nonNull)
                branch.VariableMayBeNull[nonNull.Variable] = false;
        }
        else if (condition.NullTest is { TrueWhenNull: true } nonNull)
        {
            branch.VariableMayBeNull[nonNull.Variable] = false;
        }
        if (condition.AwaitedTest is { } awaited && awaited.TrueWhenCompleted == truthyBranch)
            branch.VariableAwaited[awaited.Variable] = true;
    }

    // Returns whether the next instruction follows.
    private bool Step(IlOperation operation)
    {
        var code = operation.Code;
        switch (code)
        {
            case ILOpCode.Ldarg_0 or ILOpCode.Ldarg_1 or ILOpCode.Ldarg_2 or ILOpCode.Ldarg_3:
                LoadVariable(code - ILOpCode.Ldarg_0);
                return true;
            case ILOpCode.Ldarg or ILOpCode.Ldarg_s:
                LoadVariable(operation.Operand);
                return true;
            case ILOpCode.Ldloc_0 or ILOpCode.Ldloc_1 or ILOpCode.Ldloc_2 or ILOpCode.Ldloc_3:
                LoadVariable(_argumentCount + (code - ILOpCode.Ldloc_0));
                return true;
            case ILOpCode.Ldloc or ILOpCode.Ldloc_s:
                LoadVariable(_argumentCount + operation.Operand);
                return true;
            case ILOpCode.Ldarga or ILOpCode.Ldarga_s:
                InvalidateNullTestsFor(operation.Operand);
                Push([Variable(operation.Operand).Id], EffectType.ReferenceTo(_variableTypes[operation.Operand]));
                return true;
            case ILOpCode.Ldloca or ILOpCode.Ldloca_s:
                InvalidateNullTestsFor(_argumentCount + operation.Operand);
                Push([Variable(_argumentCount + operation.Operand).Id], EffectType.ReferenceTo(_variableTypes[_argumentCount + operation.Operand]));
                return true;
            case ILOpCode.Starg or ILOpCode.Starg_s:
                StoreVariable(operation.Operand);
                return true;
            case ILOpCode.Stloc_0 or ILOpCode.Stloc_1 or ILOpCode.Stloc_2 or ILOpCode.Stloc_3:
                StoreVariable(_argumentCount + (code - ILOpCode.Stloc_0));
                return true;
            case ILOpCode.Stloc or ILOpCode.Stloc_s:
                StoreVariable(_argumentCount + operation.Operand);
                return true;

            case >= ILOpCode.Ldc_i4_m1 and <= ILOpCode.Ldc_i4:
                // 0 and 1 are StringComparison.CurrentCulture and CurrentCultureIgnoreCase.
                Push(new([], EffectType.Primitive("System.Int32"), code == ILOpCode.Ldc_i4_0 ? "0" : code == ILOpCode.Ldc_i4_1 ? "1" : null));
                return true;
            case ILOpCode.Ldnull:
                Push(new([], null, MayBeNull: true, IsNullLiteral: true));
                return true;
            case ILOpCode.Ldc_i8 or ILOpCode.Ldc_r4 or ILOpCode.Ldc_r8 or ILOpCode.Ldtoken or ILOpCode.Sizeof or ILOpCode.Arglist:
                Push(EffectValue.None);
                return true;
            case ILOpCode.Ldstr:
                Push(new([], EffectType.Primitive("System.String"), _assembly.Reader.GetUserString(MetadataTokens.UserStringHandle(operation.Operand))));
                return true;
            case ILOpCode.Dup:
                var top = Pop();
                Push(top);
                Push(top);
                return true;
            case ILOpCode.Pop:
                Pop();
                return true;

            case ILOpCode.Br or ILOpCode.Br_s:
                Jump(operation.Operand);
                return false;
            case ILOpCode.Leave or ILOpCode.Leave_s:
                _frame.Stack.Clear();
                Jump(operation.Operand);
                LeaveThroughFinally(operation);
                return false;
            case ILOpCode.Endfinally:
                foreach (var region in _method.Body.ExceptionRegions)
                    if (region.Kind == ExceptionRegionKind.Finally && operation.Offset >= region.HandlerOffset && operation.Offset < region.HandlerOffset + region.HandlerLength)
                        ResumeAfter(region);
                return false;
            case ILOpCode.Brtrue or ILOpCode.Brtrue_s or ILOpCode.Brfalse or ILOpCode.Brfalse_s:
                var condition = Pop();
                var isTrueBranch = code is ILOpCode.Brtrue or ILOpCode.Brtrue_s;
                var prevWasDup = _index > _blockStart && _operations[_index - 1].Code == ILOpCode.Dup;
                var taken = _frame.Copy();
                RefineNonNull(isTrueBranch ? taken : _frame, condition, prevWasDup, truthyBranch: true);
                RefineNonNull(isTrueBranch ? _frame : taken, condition, prevWasDup: false, truthyBranch: false);
                Flow(IndexAt(operation.Operand), taken);
                return true;
            case ILOpCode.Beq or ILOpCode.Beq_s or ILOpCode.Bne_un or ILOpCode.Bne_un_s:
                var cmpRight = Pop();
                var cmpLeft = Pop();
                var testedVar = cmpLeft.IsNullLiteral ? cmpRight.SourceVariable : cmpRight.IsNullLiteral ? cmpLeft.SourceVariable : -1;
                var takenCmp = _frame.Copy();
                if (testedVar >= 0)
                {
                    if (code is ILOpCode.Bne_un or ILOpCode.Bne_un_s) takenCmp.VariableMayBeNull[testedVar] = false;
                    else _frame.VariableMayBeNull[testedVar] = false;
                }
                Flow(IndexAt(operation.Operand), takenCmp);
                return true;
            case >= ILOpCode.Bge_s and <= ILOpCode.Blt_un_s or >= ILOpCode.Bge and <= ILOpCode.Blt_un:
                Pop();
                Pop();
                return Jump(operation.Operand);
            case ILOpCode.Switch:
                Pop();
                foreach (var target in operation.Targets!) Jump(target);
                return true;
            case ILOpCode.Ret:
                if (!_method.Return.IsVoid) Return(Pop());
                return false;
            case ILOpCode.Throw:
                Pop();
                return false;
            case ILOpCode.Rethrow or ILOpCode.Jmp:
                return false;
            case ILOpCode.Endfilter:
                Pop();
                return false;

            case ILOpCode.Ldfld or ILOpCode.Ldflda:
                var read = FieldAt(operation.Operand);
                var from = Pop();
                if (code == ILOpCode.Ldfld)
                    Push(new(Load(from.Nodes, EffectFields.Normalize(read.Name), read.Type), read.Type,
                        IsAwaited: _method.IsAsyncStateMachineBody && read.IsGenerated && read.Name.StartsWith("<>u__", StringComparison.Ordinal)));
                else Push(CellsOf(from.Nodes, EffectFields.Normalize(read.Name), read.Type), EffectType.ReferenceTo(read.Type));
                return true;
            case ILOpCode.Stfld:
                var stored = Pop();
                var target0 = Pop();
                var written = FieldAt(operation.Operand);
                Store(target0.Nodes, EffectFields.Normalize(written.Name), written.Type.IsImmutableLeaf ? [] : stored.Nodes,
                    written.IsGenerated ? default : WriteSite.Field(code, written));
                return true;
            case ILOpCode.Ldsfld or ILOpCode.Ldsflda or ILOpCode.Stsfld:
                Static(code, FieldAt(operation.Operand));
                return true;

            case ILOpCode.Newarr:
                Pop();
                var array = EffectType.ArrayOf(TypeAt(operation.Operand));
                Push([Made(Created, array, isExact: true).Id], array);
                return true;
            case ILOpCode.Ldlen:
                Pop();
                Push(EffectValue.Of(EffectType.Primitive("System.IntPtr")));
                return true;
            case ILOpCode.Ldelema:
                Pop();
                var elements = Pop();
                var elemType = TypeAt(operation.Operand);
                Push(CellsOf(elements.Nodes, EffectFields.Contents, elemType), EffectType.ReferenceTo(elemType));
                return true;
            case >= ILOpCode.Ldelem_i1 and <= ILOpCode.Ldelem_ref or ILOpCode.Ldelem:
                Pop();
                var source = Pop();
                var element = code == ILOpCode.Ldelem ? TypeAt(operation.Operand)
                    : code == ILOpCode.Ldelem_ref ? source.Type is { Kind: EffectTypeKind.Array } known ? known.Arguments[0] : null
                    : EffectType.Primitive("System.Int32");
                Push(Load(source.Nodes, EffectFields.Contents, element), element);
                return true;
            case >= ILOpCode.Stelem_i and <= ILOpCode.Stelem_ref or ILOpCode.Stelem:
                var item = Pop();
                Pop();
                var into = Pop();
                Store(into.Nodes, EffectFields.Contents, item.Nodes,
                    new WriteSite(code, "", into.Type?.Display ?? "System.Array", EffectFields.Contents, "Writes an element of"));
                return true;

            case >= ILOpCode.Ldind_i1 and <= ILOpCode.Ldind_r8:
                Pop();
                Push(EffectValue.Of(EffectType.Primitive("System.Int64")));
                return true;
            case ILOpCode.Ldind_ref or ILOpCode.Ldobj:
                var address = Pop();
                var pointee = code == ILOpCode.Ldobj ? TypeAt(operation.Operand) : address.Type?.Kind == EffectTypeKind.ByReference ? address.Type.Element : null;
                Push(Dereference(address.Nodes, pointee), pointee);
                return true;
            case >= ILOpCode.Stind_ref and <= ILOpCode.Stind_r8 or ILOpCode.Stind_i or ILOpCode.Stobj or ILOpCode.Cpobj:
                var value = Pop();
                if (code == ILOpCode.Cpobj) value = new(Dereference(value.Nodes, null), null);
                var place = Pop();
                StoreThrough(place.Nodes, value.Nodes,
                    new WriteSite(code, "", place.Type?.Element?.Display ?? "reference", EffectFields.Target, "Writes through a reference into"));
                return true;
            case ILOpCode.Initobj:
                var cleared = Pop();
                StoreThrough(cleared.Nodes, [],
                    new WriteSite(code, "", TypeAt(operation.Operand).Display, EffectFields.Target, "Resets"));
                return true;
            case ILOpCode.Cpblk or ILOpCode.Initblk:
                Pop();
                Pop();
                var block = Pop();
                // stackalloc int[] { 1, 2, 3 } copies its values into the memory it has just allocated.
                if (block.Nodes.Length == 0 || block.Nodes.Any(id => _nodes[id].StackSite < 0))
                    _facts.Add(new DirectFact(EffectKind.Unsafe, null, _offset, code.ToString(), new(_assembly.Name, _method.Type.Name, _method.Name),
                        $"Executes unmanaged memory opcode {code}."));
                return true;
            case ILOpCode.Localloc:
                Pop();
                _stackAllocations.Add(_offset);
                var allocated = Made(Allocated, null);
                allocated.StackSite = _offset;
                Push([allocated.Id], null);
                return true;

            case ILOpCode.Castclass or ILOpCode.Isinst or ILOpCode.Unbox_any:
                var cast = Pop();
                Push(Matching(cast.Nodes, TypeAt(operation.Operand)), TypeAt(operation.Operand));
                return true;
            case ILOpCode.Unbox:
                var boxed = Pop();
                Push(boxed.Nodes, EffectType.ReferenceTo(TypeAt(operation.Operand)));
                return true;
            case ILOpCode.Box:
                Box(TypeAt(operation.Operand));
                return true;

            case ILOpCode.Ldftn:
                Push(new([], null, null, MethodAt(operation.Operand), FunctionIsVirtual: false));
                return true;
            case ILOpCode.Ldvirtftn:
                Pop();
                Push(new([], null, null, MethodAt(operation.Operand), FunctionIsVirtual: true));
                return true;
            case ILOpCode.Newobj:
                Create(MethodAt(operation.Operand));
                return true;
            case ILOpCode.Call or ILOpCode.Callvirt:
                var called = MethodAt(operation.Operand);
                var arguments = PopArguments(called.Parameters.Length + (called.HasThis ? 1 : 0));
                var result = Call(called, arguments, code == ILOpCode.Callvirt, Constraint);
                if (!called.Return.IsVoid) Push(result);
                return true;
            case ILOpCode.Calli:
                CallIndirect(operation.Operand);
                return true;

            case ILOpCode.Neg or ILOpCode.Not:
                var unary = Pop();
                Push(unary with { Literal = null, IsNullLiteral = false, NullTest = null, IsAwaited = false, AwaitedTest = null });
                return true;
            case ILOpCode.Mkrefany or ILOpCode.Refanyval or ILOpCode.Refanytype or ILOpCode.Ckfinite:
            case >= ILOpCode.Conv_i1 and <= ILOpCode.Conv_u8:
            case ILOpCode.Conv_r_un or ILOpCode.Conv_u or ILOpCode.Conv_i or ILOpCode.Conv_u1 or ILOpCode.Conv_u2:
            case >= ILOpCode.Conv_ovf_i1_un and <= ILOpCode.Conv_ovf_u_un:
            case >= ILOpCode.Conv_ovf_i1 and <= ILOpCode.Conv_ovf_u8:
            case ILOpCode.Conv_ovf_i or ILOpCode.Conv_ovf_u:
                return true;
            case ILOpCode.Ceq or ILOpCode.Cgt_un:
                var eqSecond = Pop();
                var eqFirst = Pop();
                NullCheck? nullCheck = null;
                AwaitedCheck? awaitedCheck = null;
                if (code == ILOpCode.Ceq && eqFirst.IsNullLiteral && eqSecond.SourceVariable >= 0)
                    nullCheck = new(eqSecond.SourceVariable, TrueWhenNull: true);
                else if (eqSecond.IsNullLiteral && eqFirst.SourceVariable >= 0)
                    nullCheck = new(eqFirst.SourceVariable, TrueWhenNull: code == ILOpCode.Ceq);
                else if (code == ILOpCode.Ceq && eqFirst.NullTest is { } firstTest && eqSecond.Literal == "0")
                    nullCheck = firstTest with { TrueWhenNull = !firstTest.TrueWhenNull };
                else if (code == ILOpCode.Ceq && eqSecond.NullTest is { } secondTest && eqFirst.Literal == "0")
                    nullCheck = secondTest with { TrueWhenNull = !secondTest.TrueWhenNull };
                if (code == ILOpCode.Ceq && eqFirst.AwaitedTest is { } firstAwaited && eqSecond.Literal == "0")
                    awaitedCheck = firstAwaited with { TrueWhenCompleted = !firstAwaited.TrueWhenCompleted };
                else if (code == ILOpCode.Ceq && eqSecond.AwaitedTest is { } secondAwaited && eqFirst.Literal == "0")
                    awaitedCheck = secondAwaited with { TrueWhenCompleted = !secondAwaited.TrueWhenCompleted };
                Push(new([], EffectType.Primitive("System.Int32"), NullTest: nullCheck, AwaitedTest: awaitedCheck));
                return true;
            case ILOpCode.Cgt or ILOpCode.Clt or ILOpCode.Clt_un:
                Pop();
                Pop();
                Push(EffectValue.Of(EffectType.Primitive("System.Int32")));
                return true;
            case >= ILOpCode.Add and <= ILOpCode.Shr_un:
            case >= ILOpCode.Add_ovf and <= ILOpCode.Sub_ovf_un:
                var second = Pop();
                var first = Pop();
                // Arithmetic on a reference or a pointer stays inside what it points at.
                Push(NodeSets.Union(first.Nodes, second.Nodes), first.Type);
                return true;
            default:
                // Prefixes and nop.
                return true;
        }
    }

    private EffectValue[] PopArguments(int count)
    {
        var arguments = new EffectValue[count];
        for (var i = count - 1; i >= 0; i--) arguments[i] = Pop();
        return arguments;
    }

    private void Return(EffectValue value)
    {
        if (_method.IsRuntimeAsync)
        {
            if (value.Nodes.Length == 0) return;
            var task = Made(Created, _method.Return);
            AddField(task, EffectFields.Contents, value.Nodes);
            _returned = NodeSets.Add(_returned, task.Id);
            return;
        }
        _returned = NodeSets.Union(_returned, value.Nodes);
    }

    private void Box(EffectType type)
    {
        var value = Pop();
        if (type.IsParameter)
        {
            Push(value.Nodes, type);
            return;
        }
        var box = Made(Created, type, isExact: true);
        StoreThrough([box.Id], value.Nodes, default);
        Push([box.Id], type);
    }

    private void Static(ILOpCode code, EffectFieldReference field)
    {
        var target = new EffectTarget(field.Assembly, field.DeclaringType, field.Name);
        var isOwn = field.IsGenerated || EffectProgram.IsOwnInitializer(_method, field);
        if (code == ILOpCode.Stsfld)
        {
            Pop();
            if (isOwn) return;
            _facts.StaticWrites.Add((field.Assembly, field.Key));
            _facts.Add(new DirectFact(EffectKind.MutableStatic, null, _offset, code.ToString(), target, $"Writes static field {field.Key}."));
            return;
        }
        if (!isOwn && !field.IsReadOnly)
            _facts.Add(new DirectFact(EffectKind.MutableStatic, null, _offset, code.ToString(), target,
                $"{(code == ILOpCode.Ldsflda ? "Takes the address of" : "Reads")} static field {field.Key}, which can change.", field));
        if (field.IsGenerated)
        {
            Push([Unknown.Id], code == ILOpCode.Ldsflda ? EffectType.ReferenceTo(field.Type) : field.Type);
            return;
        }
        var held = Owned(_paths.Static(field));
        // The address of the field itself: writing through it gives the field another value.
        if (code == ILOpCode.Ldsflda) Push([Cell(held, EffectFields.Target, field.Type).Id], EffectType.ReferenceTo(field.Type));
        else Push(field.Type.IsImmutableLeaf ? [] : [held.Id], field.Type);
    }
}
