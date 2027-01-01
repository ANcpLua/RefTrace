using System.Globalization;

namespace RefTrace.Metadata;

// Calls into code outside the scan, by what ExternalCalls and EffectCatalog know of them.
internal sealed partial class MethodEffects
{
    private int[] External(EffectMethodReference called, EffectType on, EffectValue[] arguments, bool receiverIsStruct)
    {
        if (Builder(called, arguments) is { } built) return built.Nodes;
        var first = called.HasThis ? 1 : 0;
        var receiver = called.HasThis ? Dereference(arguments[0].Nodes, null) : arguments.Length > 0 ? Dereference(arguments[0].Nodes, null) : [];
        if (called.Name == ".ctor") return Construct(called, on, arguments, receiverIsStruct);

        var write = WriteSite.External(_operations[_index].Code, called, on);
        var known = KnownOf(called, on);
        var projected = InvokePassedFunctions(arguments, receiver);
        if (receiverIsStruct ? known.MutatesStruct : known.MutatesReceiver)
        {
            Changed(receiverIsStruct ? arguments[0].Nodes : receiver, in write);
            Store(receiver, EffectFields.Contents, NodeSets.Union(Contributed(called, arguments, first), projected), default);
        }
        if (receiverIsStruct && known.MutatesThroughStruct)
        {
            Changed(receiver, in write);
            if (!known.MutatesStruct && (on.Name == "System.Span`1" || ExternalCalls.IsContainerViewStruct(on.Name)))
                Store(receiver, EffectFields.Contents, NodeSets.Union(Contributed(called, arguments, first), projected), default);
            // s_spin.SpinOnce() may change the struct in the field as well.
            foreach (var id in arguments[0].Nodes)
                if (OwnerOf(_nodes[id]) is { } owner && IsReported(owner)) NoteStaticWrite(_nodes[id]);
        }
        foreach (var index in known.MutatedParameters)
        {
            var changed = Dereference(arguments[index + first].Nodes, null);
            Changed(changed, in write);
            var added = Contributed(called, arguments, first + (index == 0 ? 1 : 0));
            if (called.HasThis && index == 0 && ExternalCalls.HoldsElements(on))
                added = NodeSets.Union(added, Load(receiver, EffectFields.Contents, null));
            Store(changed, EffectFields.Contents, added, default);
        }
        if (!known.OnlyReadsReferences) WriteReferences(called, on, arguments, first, receiver, in write);
        return ResultOf(called, on, arguments, receiver, projected);
    }

    private static string FieldName(string name) => name.StartsWith('<') && name.IndexOf('>', StringComparison.Ordinal) is > 1 and var end ? "property " + name[1..end] : "field " + name;
    private static string ShortName(string type) => type[(type.LastIndexOf('.') + 1)..];

    private void Changed(int[] nodes, in WriteSite write, int depth = 0)
    {
        foreach (var id in nodes)
        {
            RecordWrite(_nodes[id], in write);
            if (depth < 2 && _nodes[id][EffectFields.Wrapped] is { Length: > 0 } wrapped) Changed(wrapped, in write, depth + 1);
        }
    }

    // The objects a call adds to a container: the items, or for AddRange(items) what the items hold.
    private int[] Contributed(EffectMethodReference called, EffectValue[] arguments, int from)
    {
        int[] result = [];
        var first = called.HasThis ? 1 : 0;
        for (var i = from; i < arguments.Length; i++)
        {
            var declared = called.DeclaredParameters[i - first];
            if (ExternalCalls.IsOption(declared)) continue;
            result = NodeSets.Union(result, ExternalCalls.HoldsElements(declared) ? Load(arguments[i].Nodes, EffectFields.Contents, null)
                : Dereference(arguments[i].Nodes, null));
        }
        return result;
    }

    private void WriteReferences(EffectMethodReference called, EffectType on, EffectValue[] arguments, int first, int[] receiver, in WriteSite write)
    {
        for (var i = 0; i < called.Parameters.Length; i++)
        {
            if (called.Parameters[i] is not { Kind: EffectTypeKind.ByReference } reference) continue;
            var type = reference.Element;
            // Interlocked.Exchange(ref field, value) stores its other argument; any other method keeps its arguments to itself.
            var values = type is { IsImmutableLeaf: true } ? []
                : called.HasThis && ExternalCalls.HandsOut(on, type) ? HeldBy(receiver, on, type)
                : on.Name.StartsWith("System.Threading.", StringComparison.Ordinal) ? Matching(Contributed(called, arguments, first), type) : [];
            if (values.Length == 0 && type is { IsImmutableLeaf: false }) values = [Made(Reference + i, type, isOpaque: true).Id];
            // The out arguments of these; a reference does not say whether an argument is out or ref.
            StoreThrough(arguments[i + first].Nodes, values, in write, replaces: called.Name == "Deconstruct" || called.Name.StartsWith("Try", StringComparison.Ordinal));
        }
    }

    private int[] Construct(EffectMethodReference called, EffectType on, EffectValue[] arguments, bool receiverIsStruct)
    {
        var self = arguments[0].Nodes;
        if (receiverIsStruct)
        {
            // S s = new(x) runs the constructor on the variable itself.
            var made = Made(Constructed, on, isExact: true, isOpaque: true);
            StoreThrough(self, IsSpanOrMemory(on.Name) ? Covered(arguments[1..]) : [made.Id],
                new WriteSite(_operations[_index].Code, called.Assembly, on.Name, called.Name, "Assigns"));
            self = [made.Id];
        }
        for (var i = 1; i < arguments.Length; i++)
        {
            var declared = called.DeclaredParameters[i - 1];
            if (declared.Name is "System.IFormatProvider" && !arguments[i].MayBeNull && arguments[i].Nodes.Length > 0)
                foreach (var id in self) _nodes[id].IsSettled = true;
            if (ExternalCalls.IsFunction(declared)) InvokePassedFunctions(arguments, []);
            else if (on.Name.StartsWith("System.ValueTuple`", StringComparison.Ordinal) || on.Name.StartsWith("System.Tuple`", StringComparison.Ordinal))
                Store(self, "Item" + i.ToString(CultureInfo.InvariantCulture), arguments[i].Nodes, default);
            if (ExternalCalls.Wraps(declared)) Store(self, EffectFields.Wrapped, arguments[i].Nodes, default);
        }
        if (ExternalCalls.HoldsElements(on) || on.Name.StartsWith("System.ValueTuple`", StringComparison.Ordinal) || on.Name.StartsWith("System.Tuple`", StringComparison.Ordinal))
            Store(self, EffectFields.Contents, Contributed(called, arguments, 1), default);
        return [];
    }

    // A span is the memory it covers.
    private int[] Covered(EffectValue[] arguments)
    {
        if (arguments.Length == 0) return [];
        foreach (var id in arguments[0].Nodes)
            if (_nodes[id].StackSite >= 0) _spanAllocations.Add(_nodes[id].StackSite);
        return arguments[0].Nodes;
    }

    // items.ForEach(x => x.Count++) and items.Select(x => …): the function gets what the other arguments hold.
    private int[] InvokePassedFunctions(EffectValue[] arguments, int[] receiver)
    {
        int[] returned = [];
        foreach (var argument in arguments)
        {
            foreach (var id in argument.Nodes)
            {
                if (_nodes[id].Function is not { } function) continue;
                var candidates = Load(receiver, EffectFields.Contents, null);
                foreach (var other in arguments)
                {
                    if (other.Nodes.Length == 0 || other.Nodes.Any(n => _nodes[n].Function is not null)) continue;
                    candidates = NodeSets.Union(candidates, NodeSets.Union(Dereference(other.Nodes, null), Load(Dereference(other.Nodes, null), EffectFields.Contents, null)));
                }
                candidates = NodeSets.Union(candidates, returned);
                var passed = function.Parameters.Select(p => p.IsImmutableLeaf ? EffectValue.Of(p)
                    : new EffectValue([.. candidates.Where(n => _types.Fits(_nodes[n].Type, p) || ExternalCalls.IsTransparent(p.Name) && p.Arguments.Any(a => _types.Fits(_nodes[n].Type, a)))], p)).ToArray();
                // An extension method used as a delegate has its first parameter bound already.
                if (!function.HasThis && _nodes[id].FunctionTarget.Length > 0 && passed.Length > 0) passed = passed[1..];
                returned = NodeSets.Union(returned, InvokeFunction(_nodes[id], passed));
            }
        }
        return returned;
    }

    // What the receiver holds. A dictionary's own keys and values stand for its pairs: KeyValuePair.Value of such an
    // element is that element itself.
    private int[] HeldBy(int[] receiver, EffectType on, EffectType? type)
    {
        if (!ExternalCalls.IsTransparent(on.Name)) return Load(receiver, EffectFields.Contents, type);
        int[] held = [];
        foreach (var id in receiver)
            held = NodeSets.Union(held, _nodes[id].Type is { } own && ExternalCalls.IsTransparent(own.Name) ? Load([id], EffectFields.Contents, type) : [id]);
        return Matching(held, type);
    }

    // A group, a chunk or a pair: made by the call, with the elements inside.
    private EffectNode Nested(EffectValue[] arguments, int[] contents)
    {
        var nested = Made(Projected, null);
        AddField(nested, EffectFields.Contents, contents);
        for (var i = 0; i < arguments.Length; i++)
            AddField(nested, "Item" + (i + 1).ToString(CultureInfo.InvariantCulture), Load(arguments[i].Nodes, EffectFields.Contents, null));
        // Index() pairs each element with its number.
        AddField(nested, "Item2", arguments.Length == 1 ? contents : []);
        return nested;
    }

    private int[] ResultOf(EffectMethodReference called, EffectType on, EffectValue[] arguments, int[] receiver, int[] projected)
    {
        var type = called.Return;
        if (type.IsVoid || type.IsImmutableLeaf) return [];
        var kind = KnownOf(called, on).Result;
        if (type.Kind == EffectTypeKind.ByReference)
            return arguments.Length > 0 && !called.HasThis && arguments[0].Type?.Kind == EffectTypeKind.ByReference ? arguments[0].Nodes
                : CellsOf(receiver, EffectFields.Contents, type.Element);
        switch (kind)
        {
            case ExternalCalls.Result.Same:
                // MemoryMarshal.CreateSpan(ref x, 1) covers x itself.
                return called.Name is "CreateSpan" or "CreateReadOnlySpan" && arguments[0].Type?.Kind == EffectTypeKind.ByReference ? arguments[0].Nodes : receiver;
            case ExternalCalls.Result.Element:
                var held = HeldBy(receiver, on, type);
                if (called.Name is "GetOrAdd" or "AddOrUpdate" or "Aggregate" or "GetValueOrDefault") held = NodeSets.Union(held, NodeSets.Union(projected, Contributed(called, arguments, 1)));
                return Matching(held, type);
            case ExternalCalls.Result.Property:
                return Load(receiver, "." + called.Name[4..], type);
            case ExternalCalls.Result.Unknown:
                return [Unknown.Id];
            case ExternalCalls.Result.Projected:
                var projection = Made(Projected, type, isOpaque: false);
                AddField(projection, EffectFields.Contents, called.Name == "SelectMany" ? Load(projected, EffectFields.Contents, null) : projected);
                return [projection.Id];
        }
        var made = Made(Returned, type, isOpaque: kind == ExternalCalls.Result.New);
        if (arguments.Length > 0 && ExternalCalls.ReturnsWrapper(called)) AddField(made, EffectFields.Wrapped, receiver);
        if (kind == ExternalCalls.Result.Contents)
        {
            var contents = NodeSets.Union(projected, NodeSets.Union(called.HasThis ? Load(receiver, EffectFields.Contents, null) : [],
                Contributed(called, arguments, called.HasThis ? 1 : 0)));
            if (ExternalCalls.IsNested(called.Name) && on.Name.StartsWith("System.Linq.", StringComparison.Ordinal))
            {
                // GroupBy(key, element) groups what the second function returns.
                var isSelected = called.Parameters.Count(ExternalCalls.IsFunction) > 1;
                contents = NodeSets.Union([Nested(arguments, isSelected ? projected : contents).Id], isSelected ? projected : []);
            }
            else if (called.Name == "WhenAll" && type is { Arguments: [{ Kind: EffectTypeKind.Array } results] })
            {
                // An array of its own, with what the tasks return.
                var array = Made(Projected, results, isExact: true);
                AddField(array, EffectFields.Contents, Load(contents, EffectFields.Contents, null));
                contents = [array.Id];
            }
            AddField(made, EffectFields.Contents, contents);
        }
        if (called.Name == "MemberwiseClone")
        {
            // A shallow copy: its fields hold the same objects.
            StoreThrough([made.Id], receiver, default);
            made.Type = arguments[0].Type;
        }
        return [made.Id];
    }
}
