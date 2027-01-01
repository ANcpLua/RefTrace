using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;

namespace RefTrace.Metadata;

// Calls: which scanned methods they reach, and what those do to the arguments.
internal sealed partial class MethodEffects
{
    private void CallIndirect(int token)
    {
        var signature = _assembly.Reader.GetStandaloneSignature((StandaloneSignatureHandle)MetadataTokens.EntityHandle(token)).DecodeMethodSignature(_assembly.Types, null);
        Pop();
        PopArguments(signature.ParameterTypes.Length + (signature.Header.IsInstance ? 1 : 0));
        _facts.Add(new DirectFact(EffectKind.Unsafe, null, _offset, "calli",
            new EffectTarget(_assembly.Name, _method.Type.Name, _method.Name),
            "Calls a method indirectly through a function pointer."));
        if (!signature.ReturnType.IsVoid) Push(signature.ReturnType.IsImmutableLeaf ? [] : [Unknown.Id], signature.ReturnType);
    }

    private void Create(EffectMethodReference constructor)
    {
        var type = constructor.DeclaringType;
        var arguments = PopArguments(constructor.Parameters.Length);
        if (arguments is [var target, { Function: { } function, FunctionIsVirtual: var isVirtual }])
        {
            CreateFunction(type, target, function, isVirtual);
            return;
        }
        if (constructor.Definition is null && IsSpanOrMemory(type.Name))
        {
            Push(Covered(arguments), type);
            return;
        }
        var made = Made(Created, type, isExact: true, isOpaque: constructor.Definition is null);
        Call(constructor, [new([made.Id], constructor.Definition is { Type.IsValueType: true } ? EffectType.ReferenceTo(type) : type), .. arguments], false, null);
        if (constructor.Definition is { Type.IsGenerated: true } own && own.Type.Methods.Find(m => m.StateMachineOwner is not null) is { } iterator)
            Apply(iterator, [new([made.Id], type)], [], [], null, isFolded: iterator.StateMachineOwner == _method);
        Push([made.Id], type);
    }

    // What a function does counts where it is created: a later call through the delegate can't be matched to it.
    private void CreateFunction(EffectType type, EffectValue target, EffectMethodReference function, bool isVirtual)
    {
        var made = Made(Created, type, isExact: true);
        made.Function = function;
        made.FunctionIsVirtual = made.FunctionIsVirtual || isVirtual;
        made.FunctionTarget = NodeSets.Union(made.FunctionTarget, target.Nodes);
        InvokeFunction(made, []);
        Push([made.Id], type);
    }

    private int[] InvokeFunction(EffectNode node, IReadOnlyList<EffectValue> passed)
    {
        var function = node.Function!;
        var count = function.Parameters.Length + (function.HasThis ? 1 : 0);
        var arguments = new EffectValue[count];
        // An extension method made a delegate of its first argument is static with a target.
        var bound = function.HasThis || node.FunctionTarget.Length > 0 && passed.Count < count ? 1 : 0;
        for (var i = 0; i < count; i++)
        {
            var parameter = i - (function.HasThis ? 1 : 0);
            var type = parameter < 0 ? function.DeclaringType : function.Parameters[parameter];
            arguments[i] = i < bound ? new(node.FunctionTarget, type)
                : i - bound < passed.Count ? passed[i - bound]
                : new(type.IsImmutableLeaf ? [] : [Unknown.Id], type);
        }
        return Call(function, arguments, node.FunctionIsVirtual && function.HasThis, null).Nodes;
    }

    private EffectValue Call(EffectMethodReference called, EffectValue[] arguments, bool isVirtual, EffectType? constraint)
    {
        var on = constraint is { IsParameter: false } ? constraint : called.DeclaringType;
        // grid[x, y] calls Get, Set and Address of the array type itself.
        if (on.Kind == EffectTypeKind.Array) on = EffectType.SystemArray;
        var definition = called.Definition;
        if (definition is { Type.IsCompilerHelper: true }) return Helper(called, arguments);

        if (definition is null && StateMachineStarted(called, arguments)) return EffectValue.None;
        var receiverIsStruct = called.HasThis && constraint is null && arguments[0].Type?.Kind == EffectTypeKind.ByReference;
        if (constraint is not null && called.HasThis)
        {
            var constrained = _program.FindType(constraint);
            if (constrained is { IsValueType: true } || constraint.Kind == EffectTypeKind.Named && constraint.IsValueType || constraint.IsImmutableLeaf) receiverIsStruct = true;
            else arguments = [new(Dereference(arguments[0].Nodes, constraint), constraint), .. arguments[1..]];
        }

        if (called.Name == "Invoke" && called.HasThis && (definition is null || definition.Type.IsDelegate))
        {
            if (definition is null) ClassifyCall(called, on, arguments, hashIsKnown: true);
            int[] nodes = [];
            foreach (var id in arguments[0].Nodes)
                nodes = NodeSets.Union(nodes, _nodes[id].Function is null ? [Unknown.Id] : InvokeFunction(_nodes[id], arguments[1..]));
            return new(Matching(nodes, called.Return), called.Return);
        }

        var (callees, isCertain, isComplete) = Targets(called, arguments, isVirtual, constraint);
        if (definition is null) ClassifyCall(called, on, arguments, hashIsKnown: callees.Count > 0 && isComplete || constraint is not null);
        int[] returned = callees.Count == 0 && isComplete && !called.Return.IsImmutableLeaf ? [Unknown.Id] : [];
        foreach (var callee in callees)
        {
            var isSame = callee == definition;
            returned = NodeSets.Union(returned, Apply(callee, arguments, isSame ? called.DeclaringType.Arguments : default, isSame ? called.MethodArguments : default,
                isCertain ? null : called.DisplayName));
        }
        if (!isComplete) returned = NodeSets.Union(returned, External(called, on, arguments, receiverIsStruct));
        AwaitedCheck? awaitedTest = definition is null && _method.IsAsyncStateMachineBody
            && EffectCatalog.IsAwaiterIsCompleted(on.Name, called.Name)
            && arguments.Length > 0 && arguments[0].Nodes is [var awaiterId]
            && _nodes[awaiterId] is { Kind: EffectNodeKind.Variable, Variable: var awaitedVariable }
                ? new(awaitedVariable, TrueWhenCompleted: true) : null;
        return new(Matching(returned, called.Return), called.Return, AwaitedTest: awaitedTest);
    }

    // The scanned methods a call can reach, whether that is certain, and whether code outside the scan is no target.
    private (IReadOnlyList<EffectMethod> Callees, bool IsCertain, bool IsComplete) Targets(EffectMethodReference called, EffectValue[] arguments, bool isVirtual, EffectType? constraint)
    {
        var definition = called.Definition;
        if (constraint is not null && _program.FindType(constraint) is { IsInterface: false } constrained && _program.Implementation(constrained, called) is { } exact
            && (constrained.IsSealed || !called.HasThis))
            return ([exact], true, true);
        if (definition is not null && (!isVirtual && called.HasThis || !definition.IsVirtual || definition.IsFinal || definition.Type.IsSealed && !definition.Type.IsInterface))
            return ([definition], true, true);
        if (!isVirtual || !called.HasThis)
            return definition is null || _program.Implementations(called, null) is not { Count: <= EffectProgram.MaxImplementations } possible ? ([], true, definition is not null) : (possible, false, true);

        var receiver = arguments[0];
        if (receiver.Nodes.Length > 0 && receiver.Nodes.All(id => _nodes[id].IsExact && _program.FindType(_nodes[id].Type) is not null))
        {
            var found = new List<EffectMethod>();
            var isComplete = true;
            foreach (var type in receiver.Nodes.Select(id => _program.FindType(_nodes[id].Type)!).Distinct())
            {
                if (_program.Implementation(type, called) is not { } implementation) isComplete = definition is not null;
                else if (!found.Contains(implementation)) found.Add(implementation);
            }
            return (found, true, isComplete);
        }

        var declared = _program.FindType(receiver.Type?.Kind == EffectTypeKind.ByReference ? receiver.Type.Element : receiver.Type);
        if (declared is not null && !_program.IsSubtype(declared, called.DeclaringType.Name)) declared = null;
        // object, IEnumerable<T>, IDisposable, Stream and the like have implementations everywhere: following them from
        // a receiver of unknown type would tie every caller to every implementation.
        if (definition is null && called.IsFramework && declared is null) return ([], true, false);
        var candidates = _program.Implementations(called, declared);
        if (candidates.Count > EffectProgram.MaxImplementations) return ([], true, definition is not null);
        var isOwn = candidates is [var only] && (only == definition || declared is { IsInterface: false } && only == _program.Implementation(declared, called));
        return (candidates, isOwn, definition is not null || candidates.Count > 0);
    }

    // Helpers that the compiler writes for inline arrays and collection expressions hand their argument on.
    private EffectValue Helper(EffectMethodReference called, EffectValue[] arguments)
    {
        if (called.Return.IsVoid || called.Return.IsImmutableLeaf || arguments.Length == 0) return EffectValue.Of(called.Return);
        if (called.Return.Kind != EffectTypeKind.ByReference) return new(Dereference(arguments[0].Nodes, null), called.Return);
        return new(CellsOf(arguments[0].Nodes, EffectFields.Contents, called.Return.Element), called.Return);
    }

    private static bool IsSpanOrMemory(string typeName)
        => typeName is "System.Span`1" or "System.ReadOnlySpan`1" or "System.Memory`1" or "System.ReadOnlyMemory`1";

    private int[] CellsOf(int[] holders, string field, EffectType? type)
    {
        if (holders.Length == 0) return [];
        if (holders.Length == 1)
        {
            var single = _nodes[holders[0]];
            return [single.Kind == EffectNodeKind.Unknown ? single.Id : Cell(single, field, type).Id];
        }
        var result = new int[holders.Length];
        for (var i = 0; i < holders.Length; i++)
        {
            var node = _nodes[holders[i]];
            result[i] = node.Kind == EffectNodeKind.Unknown ? node.Id : Cell(node, field, type).Id;
        }
        Array.Sort(result);
        return result;
    }

    private static ExternalCall KnownOf(EffectMethodReference called, EffectType on) => called.KnownOn(on);

    private void ClassifyCall(EffectMethodReference called, EffectType on, EffectValue[] arguments, bool hashIsKnown)
    {
        var target = new EffectTarget(called.Assembly, on.Name, called.Name);
        var instruction = _operations[_index].Code.ToString();
        var knownCall = KnownOf(called, on);
        var known = knownCall.Effect;
        // The generated MoveNext takes the result of a task that has completed; manual GetAwaiter().GetResult() on an
        // un-awaited task, or inside a synchronous iterator, still blocks and must be reported.
        if (known is { Kind: EffectKind.SyncOverAsync } && _method.IsAsyncStateMachineBody && IsAwaitedReceiver(arguments))
            known = EffectCatalog.Classify(called, on, isStateMachineBody: true);
        if ((known ?? (_cultureIsFixed ? null : EffectCatalog.ClassifyCulture(called, on, arguments))) is { } effect)
        {
            var isSettled = effect.Kind == EffectKind.Reflection && _program.WrittenIn(_method.Type).IsSerializerContext
                || effect.Kind == EffectKind.HashSeed && hashIsKnown
                // A Random made from a seed gives the same numbers every time.
                || on.Name == "System.Random" && called.HasThis && called.Name != ".ctor" && arguments[0].Nodes is { Length: > 0 } nodes
                    && nodes.All(id => _nodes[id] is { Kind: EffectNodeKind.Made, IsExact: true, IsSettled: true });
            if (!isSettled) _facts.Add(new DirectFact(effect.Kind, null, _offset, instruction, target, effect.Reason));
        }
        if (knownCall.ReadsLocalTimeZone)
            _facts.Add(new DirectFact(EffectKind.Environment, null, _offset, instruction, target,
                $"Reads the local time zone via {on.Name}.{called.Name}."));
        if (on.Name == "System.Random" && called is { Name: ".ctor", Parameters.Length: 1 })
            foreach (var id in arguments[0].Nodes) _nodes[id].IsSettled = true;
        if (_cultureIsFixed) return;
        var isBoxedFormat = EffectCatalog.FormatsArguments(called, on, arguments)
            && arguments.Any(a => a.Nodes.Any(id => EffectCatalog.IsCultureFormattedValue(_nodes[id].IsExact ? _nodes[id].Type : null)
                || _nodes[id][EffectFields.Contents].Any(held => EffectCatalog.IsCultureFormattedValue(_nodes[held].IsExact ? _nodes[held].Type : null))));
        var isInterpolated = EffectCatalog.IsInterpolationHandler(on.Name) && EffectCatalog.FormatsWithCulture(called, arguments)
            && !(Dereference(arguments[0].Nodes, null) is { Length: > 0 } handlerNodes
                && handlerNodes.All(id => _nodes[id] is { Kind: EffectNodeKind.Made, IsExact: true, IsSettled: true }));
        if (isBoxedFormat || isInterpolated)
            _facts.Add(new DirectFact(EffectKind.CultureRead, null, _offset, instruction, target,
                "Formats a number or a date in the current culture; pass one, for example string.Create(CultureInfo.InvariantCulture, $\"…\")."));
    }

    private bool IsAwaitedReceiver(EffectValue[] arguments)
    {
        if (arguments.Length == 0) return false;
        if (arguments[0].IsAwaited) return true;
        if (arguments[0].Nodes is not [var id]) return false;
        return _nodes[id] switch
        {
            { Kind: EffectNodeKind.Variable, Variable: var v } => _frame.VariableAwaited[v],
            { Kind: EffectNodeKind.Cell, Field: var f } => f.StartsWith("<>u__", StringComparison.Ordinal),
            _ => false
        };
    }

    // Applies a scanned method to the arguments: what it writes to becomes a write of this method when the memory is
    // this method's to answer for, and nothing when this method made it.
    private int[] Apply(EffectMethod callee, EffectValue[] arguments, ImmutableArray<EffectType> typeArguments, ImmutableArray<EffectType> methodArguments,
        string? declared, bool isFolded = false)
    {
        var summary = _summaryOf(callee);
        var call = new CallFact(callee, _offset, declared, isFolded);
        _facts.Add(call);
        if (summary.Mutated.IsEmpty && summary.Stores.IsEmpty && summary.Returned.IsEmpty
            && summary.ResultFields.IsEmpty && summary.InteriorFields.IsEmpty)
            return [];

        Dictionary<int, int[]>? mapped = null;
        int[] Map(OwnerPath path)
        {
            mapped ??= [];
            if (mapped.TryGetValue(path.Id, out var known)) return known;
            if (path.Static is not null) return mapped[path.Id] = [Owned(path).Id];
            if (path.Parent is null) return mapped[path.Id] = path.Argument < arguments.Length ? arguments[path.Argument].Nodes : [];
            var type = path.Type?.Substitute(typeArguments, methodArguments);
            var parents = Map(path.Parent);
            return mapped[path.Id] = path.Field == EffectFields.Target ? Dereference(parents, type) : Load(parents, path.Field, type);
        }
        int[] MapAll(ImmutableArray<SummaryTarget> targets)
        {
            int[] result = [];
            foreach (var target in targets)
            {
                result = target.Kind switch
                {
                    SummaryTargetKind.Owned => NodeSets.Union(result, target.Field is { } field ? CellsOf(Map(target.Path!), field, null) : Map(target.Path!)),
                    SummaryTargetKind.Result => NodeSets.Add(result, Made(callee.IsConstructor ? Interior : Returned, summary.ReturnedType?.Substitute(typeArguments, methodArguments), summary.ReturnedType is not null).Id),
                    SummaryTargetKind.Interior => NodeSets.Add(result, Made(Interior, null).Id),
                    _ => NodeSets.Add(result, Unknown.Id)
                };
            }
            return result;
        }

        foreach (var store in summary.Stores)
        {
            var (node, field) = (store.Node, store.Field);
            // An out parameter is assigned before it is read: what the variable held is gone.
            if (node.Parent is null && field == EffectFields.Target) StoreThrough(Map(node), MapAll(store.Values), default, replaces: callee.IsOut(node.Argument));
            else if (store.StructField is null) Store(Map(node), field, MapAll(store.Values), default);
            else
                foreach (var id in Map(node))
                    if (_nodes[id].Kind != EffectNodeKind.Unknown) AddField(FieldsOfCell(_nodes[id], store.StructField), field, MapAll(store.Values));
        }
        foreach (var path in summary.Mutated)
        {
            foreach (var id in Map(path))
            {
                if (OwnerOf(_nodes[id]) is not { } owner || !IsReported(owner)) continue;
                NoteStaticWrite(_nodes[id]);
                if (!owner.IsStatic) _ownWrites.Add(owner.Id);
                _facts.Add(new WriteThroughCall(owner.IsStatic ? null : owner, path, call));
            }
        }
        var returned = summary.Returned.IsEmpty ? [] : MapAll(summary.Returned);
        if (summary.ResultFields.Length > 0)
        {
            var result = Made(callee.IsConstructor ? Interior : Returned, summary.ReturnedType?.Substitute(typeArguments, methodArguments), summary.ReturnedType is not null);
            foreach (var field in summary.ResultFields) AddField(result, field.Name, MapAll(field.Values));
        }
        foreach (var field in summary.InteriorFields) AddField(Made(Interior, null), field.Name, MapAll(field.Values));
        return returned;
    }

    private bool StateMachineStarted(EffectMethodReference called, EffectValue[] arguments)
    {
        if (called.Name != "Start" || called.MethodArguments is not [var machine] || !called.DeclaringType.Name.StartsWith("System.Runtime.CompilerServices.Async", StringComparison.Ordinal)
            || _program.FindType(machine) is not { } type || type.Methods.Find(m => m.StateMachineOwner is not null) is not { } body) return false;
        var self = type.IsValueType ? arguments[^1].Nodes : Dereference(arguments[^1].Nodes, null);
        Apply(body, [new(self, machine)], machine.Arguments, [], null, isFolded: body.StateMachineOwner == _method);
        return true;
    }

    // The builder in a state machine's field carries the returned value from the generated body to the method.
    private EffectValue? Builder(EffectMethodReference called, EffectValue[] arguments)
    {
        if (!called.HasThis || !called.DeclaringType.Name.StartsWith("System.Runtime.CompilerServices.Async", StringComparison.Ordinal)
            || !called.DeclaringType.Name.Contains("MethodBuilder", StringComparison.Ordinal)) return null;
        var machines = arguments[0].Nodes.Where(id => _nodes[id].Kind == EffectNodeKind.Cell).Select(id => _nodes[id].Holder!.Id).ToArray();
        if (called.Name == "SetResult" && arguments.Length == 2) Store(machines, EffectFields.Result, arguments[1].Nodes, default);
        if (called.Name != "get_Task") return EffectValue.Of(called.Return);
        var task = Made(Awaited, called.Return);
        int[] held = [];
        foreach (var id in machines) held = NodeSets.Union(held, LoadOne(_nodes[id], EffectFields.Result, null, 0));
        AddField(task, EffectFields.Contents, held);
        return new([task.Id], called.Return);
    }
}
