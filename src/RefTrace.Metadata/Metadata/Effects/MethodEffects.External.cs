using System.Globalization;

namespace RefTrace.Metadata;

// Calls into code outside the scan, by what ExternalCalls and EffectCatalog know of them.
internal sealed partial class MethodEffects
{
    private int[] External(EffectMethodReference called, EffectType on, EffectValue[] arguments, bool receiverIsStruct)
    {
        if (Builder(called, arguments) is { } built) return built.Nodes;
        var target = new EffectTarget(called.Assembly, on.Name, called.Name);
        var write = DirectWrite(_operations[_index].Code, target, $"{ShortName(on.Name)}.{called.Name} changes");
        var first = called.HasThis ? 1 : 0;
        var receiver = called.HasThis ? Dereference(arguments[0].Nodes, null) : arguments.Length > 0 ? Dereference(arguments[0].Nodes, null) : [];
        if (called.Name == ".ctor") return Construct(called, on, arguments, receiverIsStruct);

        var projected = InvokePassedFunctions(arguments, receiver);
        if (ExternalCalls.MutatesReceiver(called, on, receiverIsStruct))
        {
            Changed(receiverIsStruct ? arguments[0].Nodes : receiver, write);
            Store(receiver, EffectFields.Contents, NodeSets.Union(Contributed(called, arguments, first), projected), null);
        }
        if (receiverIsStruct && ExternalCalls.MutatesThroughStruct(called, on)) Changed(receiver, write);
        foreach (var index in ExternalCalls.MutatedParameters(called, on))
        {
            var changed = Dereference(arguments[index + first].Nodes, null);
            Changed(changed, write);
            Store(changed, EffectFields.Contents, Contributed(called, arguments, first + (index == 0 ? 1 : 0)), null);
        }
        if (!ExternalCalls.OnlyReadsReferences(called, on)) WriteReferences(called, arguments, first, receiver, write);
        return ResultOf(called, on, arguments, receiver, projected);
    }

    private static string FieldName(string name) => name.StartsWith('<') && name.IndexOf('>', StringComparison.Ordinal) is > 1 and var end ? "property " + name[1..end] : "field " + name;
    private static string ShortName(string type) => type[(type.LastIndexOf('.') + 1)..];

    private void Changed(int[] nodes, Action<EffectNode> write, int depth = 0)
    {
        foreach (var id in nodes)
        {
            write(_nodes[id]);
            if (depth < 2 && _nodes[id][EffectFields.Wrapped] is { Length: > 0 } wrapped) Changed(wrapped, write, depth + 1);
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

    private void WriteReferences(EffectMethodReference called, EffectValue[] arguments, int first, int[] receiver, Action<EffectNode> write)
    {
        for (var i = 0; i < called.Parameters.Length; i++)
        {
            if (called.Parameters[i] is not { Kind: EffectTypeKind.ByReference } reference) continue;
            var type = reference.Element;
            var values = type is { IsImmutableLeaf: true } ? [] : Matching(NodeSets.Union(called.HasThis ? Load(receiver, EffectFields.Contents, type) : [],
                Contributed(called, arguments, first)), type);
            if (values.Length == 0 && type is { IsImmutableLeaf: false }) values = [Made(Reference + i, type, isOpaque: true).Id];
            StoreThrough(arguments[i + first].Nodes, values, write, replaces: false);
        }
    }

    private int[] Construct(EffectMethodReference called, EffectType on, EffectValue[] arguments, bool receiverIsStruct)
    {
        var self = arguments[0].Nodes;
        if (receiverIsStruct)
        {
            // S s = new(x) runs the constructor on the variable itself.
            var made = Made(Constructed, on, isExact: true, isOpaque: true);
            StoreThrough(self, on.Name is "System.Span`1" or "System.ReadOnlySpan`1" or "System.Memory`1" or "System.ReadOnlyMemory`1" ? Covered(arguments[1..]) : [made.Id],
                DirectWrite(_operations[_index].Code, new(called.Assembly, on.Name, called.Name), "Assigns"));
            self = [made.Id];
        }
        for (var i = 1; i < arguments.Length; i++)
        {
            var declared = called.DeclaredParameters[i - 1];
            if (declared.Name is "System.IFormatProvider" && arguments[i].Nodes.Length > 0)
                foreach (var id in self) _nodes[id].IsSettled = true;
            if (ExternalCalls.IsFunction(declared)) InvokePassedFunctions(arguments, []);
            else if (on.Name.StartsWith("System.ValueTuple`", StringComparison.Ordinal) || on.Name.StartsWith("System.Tuple`", StringComparison.Ordinal))
                Store(self, "Item" + i.ToString(System.Globalization.CultureInfo.InvariantCulture), arguments[i].Nodes, null);
            if (ExternalCalls.Wraps(declared)) Store(self, EffectFields.Wrapped, arguments[i].Nodes, null);
        }
        if (ExternalCalls.HoldsElements(on) || on.Name.StartsWith("System.ValueTuple`", StringComparison.Ordinal) || on.Name.StartsWith("System.Tuple`", StringComparison.Ordinal))
            Store(self, EffectFields.Contents, Contributed(called, arguments, 1), null);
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
                    : new EffectValue([.. candidates.Where(n => _types.Fits(_nodes[n].Type, p))], p)).ToArray();
                // An extension method used as a delegate has its first parameter bound already.
                if (!function.HasThis && _nodes[id].FunctionTarget.Length > 0 && passed.Length > 0) passed = passed[1..];
                returned = NodeSets.Union(returned, InvokeFunction(_nodes[id], passed));
            }
        }
        return returned;
    }

    private int[] ResultOf(EffectMethodReference called, EffectType on, EffectValue[] arguments, int[] receiver, int[] projected)
    {
        var type = called.Return;
        if (type.IsVoid || type.IsImmutableLeaf) return [];
        var kind = ExternalCalls.ResultOf(called, on);
        if (type.Kind == EffectTypeKind.ByReference)
            return arguments.Length > 0 && !called.HasThis && arguments[0].Type?.Kind == EffectTypeKind.ByReference ? arguments[0].Nodes
                : CellsOf(receiver, EffectFields.Contents, type.Element);
        switch (kind)
        {
            case ExternalCalls.Result.Same:
                return receiver;
            case ExternalCalls.Result.Element:
                // KeyValuePair.Value of an element of a dictionary is that element itself.
                var held = on.Name is { } name && ExternalCalls.IsTransparent(name)
                    ? receiver.Aggregate(Array.Empty<int>(), (found, id) => NodeSets.Union(found, _nodes[id].Type is { } own && ExternalCalls.IsTransparent(own.Name) ? Load([id], EffectFields.Contents, type) : [id]))
                    : Load(receiver, EffectFields.Contents, type);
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
            AddField(made, EffectFields.Contents, NodeSets.Union(projected, NodeSets.Union(called.HasThis ? Load(receiver, EffectFields.Contents, null) : [],
                Contributed(called, arguments, called.HasThis ? 1 : 0))));
        }
        if (called.Name == "MemberwiseClone")
        {
            // A shallow copy: its fields hold the same objects.
            StoreThrough([made.Id], receiver, null);
            made.Type = arguments[0].Type;
        }
        return [made.Id];
    }
}
