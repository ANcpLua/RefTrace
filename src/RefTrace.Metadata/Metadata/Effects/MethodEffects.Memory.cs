using System.Collections.Immutable;
using System.Reflection.Metadata;

namespace RefTrace.Metadata;

// The objects of one method body, what they hold, and what of it a caller has to know.
internal sealed partial class MethodEffects
{
    // One instruction can make several objects: which one this is. Reference counts up with the parameter's index.
    private const int Created = 0, Interior = 1, Allocated = 2, Projected = 3, Awaited = 4, Returned = 5, Constructed = 6, Reference = 10;

    private EffectNode NewNode(Func<int, EffectNode> create)
    {
        var node = create(_nodes.Count);
        _nodes.Add(node);
        return node;
    }

    private int[] Argument(int argument)
    {
        var type = _variableTypes[argument];
        if (type.IsImmutableLeaf) return [];
        var node = Owned(_paths.Argument(argument, type), isAddress: type.Kind == EffectTypeKind.ByReference,
            startsEmpty: argument == 0 && _method.HasThis && _method.IsConstructor || _method.IsOut(argument));
        return [node.Id];
    }

    private EffectNode Owned(OwnerPath path, bool isAddress = false, bool startsEmpty = false)
    {
        if (_owned.TryGetValue(path.Id, out var known)) return known;
        return _owned[path.Id] = NewNode(id => new(id, EffectNodeKind.Owned) { Path = path, IsAddress = isAddress, StartsEmpty = startsEmpty, Type = path.Type });
    }

    private EffectNode Made(int part, EffectType? type, bool isExact = false, bool isOpaque = false)
    {
        if (_made.TryGetValue((_offset, part), out var known))
        {
            // Two targets of one call can return objects of different types.
            if (known.Type is not null && !string.Equals(known.Type.Display, type?.Display, StringComparison.Ordinal))
            {
                known.Type = null;
                known.IsExact = false;
            }
            return known;
        }
        return _made[(_offset, part)] = NewNode(id => new(id, EffectNodeKind.Made) { Type = type, IsExact = isExact && type is not null, IsOpaque = isOpaque });
    }

    private EffectNode Variable(int variable)
        => _variables.TryGetValue(variable, out var known) ? known
            : _variables[variable] = NewNode(id => new(id, EffectNodeKind.Variable) { Variable = variable, IsAddress = true });

    private EffectNode FieldsOfVariable(int variable)
        => _variableFields.TryGetValue(variable, out var known) ? known
            : _variableFields[variable] = NewNode(id => new(id, EffectNodeKind.VariableFields) { Variable = variable, Type = _variableTypes[variable] });

    private EffectNode Cell(EffectNode holder, string field, EffectType? type)
        => _cells.TryGetValue((holder.Id, field), out var known) ? known
            : _cells[(holder.Id, field)] = NewNode(id => new(id, EffectNodeKind.Cell) { Holder = holder, Field = field, IsAddress = true, Type = type });

    private EffectNode FieldsOfCell(EffectNode holder, string field)
    {
        if (_cellFields.TryGetValue((holder.Id, field), out var known)) return known;
        var created = NewNode(id => new(id, EffectNodeKind.CellFields) { Holder = holder, Field = field });
        _cellFields[(holder.Id, field)] = created;
        if (!_cellFieldsByHolder.TryGetValue(holder.Id, out var list))
            _cellFieldsByHolder[holder.Id] = list = [];
        list.Add(created);
        return created;
    }

    private void AddField(EffectNode node, string field, int[] values) => _heapChanged |= node.Add(field, values);

    private int[] Load(int[] from, string field, EffectType? type)
    {
        if (type is { IsImmutableLeaf: true }) return [];
        int[] result = [];
        foreach (var id in from) result = NodeSets.Union(result, LoadOne(_nodes[id], field, type, 0));
        return Matching(result, type);
    }

    private int[] LoadOne(EffectNode node, string field, EffectType? type, int depth)
    {
        if (depth > MaxReadDepth) return [];
        int[] result;
        switch (node.Kind)
        {
            case EffectNodeKind.Unknown:
                return [node.Id];
            case EffectNodeKind.Variable:
                if (field == EffectFields.Target) return VariableValue(node.Variable);
                result = _variableFields.TryGetValue(node.Variable, out var fields) ? fields[field] : [];
                foreach (var id in _frame.Variables[node.Variable]) result = NodeSets.Union(result, LoadOne(_nodes[id], field, type, depth + 1));
                return result;
            case EffectNodeKind.Cell:
                var values = LoadOne(node.Holder!, node.Field, node.Type, depth + 1);
                if (field == EffectFields.Target) return values;
                result = [];
                foreach (var id in values) result = NodeSets.Union(result, LoadOne(_nodes[id], field, type, depth + 1));
                return result;
            case EffectNodeKind.Owned:
                result = node[field];
                if (node.IsAddress && field != EffectFields.Target)
                    foreach (var id in node[EffectFields.Target]) result = NodeSets.Union(result, LoadOne(_nodes[id], field, type, depth + 1));
                var held = type ?? (field == EffectFields.Contents ? ExternalCalls.ElementOf(node.Type) : null);
                if (!node.StartsEmpty && held is not { IsImmutableLeaf: true }) result = NodeSets.Add(result, Owned(_paths.Field(node.Path!, field, held)).Id);
                break;
            default:
                result = node[field];
                foreach (var id in node.Copied) result = NodeSets.Union(result, LoadOne(_nodes[id], field, type, depth + 1));
                if (result.Length == 0 && node.IsOpaque) return [node.Id];
                break;
        }
        return _cellFields.TryGetValue((node.Id, field), out var written) ? NodeSets.Add(result, written.Id) : result;
    }

    private int[] VariableValue(int variable)
        => _variableFields.TryGetValue(variable, out var fields) && fields.Fields is not null
            ? NodeSets.Add(_frame.Variables[variable], fields.Id) : _frame.Variables[variable];

    // What an address points at; a value that is no address is itself.
    private int[] Dereference(int[] nodes, EffectType? type)
    {
        int[] result = [];
        foreach (var id in nodes)
            result = _nodes[id].IsAddress ? NodeSets.Union(result, LoadOne(_nodes[id], EffectFields.Target, type, 0)) : NodeSets.Add(result, id);
        return Matching(result, type);
    }

    private int[] Matching(int[] nodes, EffectType? type)
    {
        if (type is null || nodes.Length == 0) return nodes;
        if (type.IsImmutableLeaf) return [];
        var excluded = false;
        for (var i = 0; i < nodes.Length; i++)
        {
            var node = _nodes[nodes[i]];
            if (_types.Excludes(node.Type, node.IsExact, type))
            {
                excluded = true;
                break;
            }
        }
        if (!excluded) return nodes;
        var kept = new List<int>(nodes.Length);
        for (var i = 0; i < nodes.Length; i++)
        {
            var node = _nodes[nodes[i]];
            if (!_types.Excludes(node.Type, node.IsExact, type))
                kept.Add(nodes[i]);
        }
        return kept.Count == 0 ? [] : [.. kept];
    }

    private readonly record struct WriteSite(
        ILOpCode Instruction,
        string Assembly,
        string Type,
        string Member,
        string? Verb,
        bool FormatFieldVerb = false,
        bool FormatExternalVerb = false)
    {
        public bool IsActive => Verb is not null;

        public static WriteSite Field(ILOpCode instruction, EffectFieldReference written)
            => new(instruction, written.Assembly, written.DeclaringType, written.Name, "Writes", FormatFieldVerb: true);

        public static WriteSite External(ILOpCode instruction, EffectMethodReference called, EffectType on)
            => new(instruction, called.Assembly, on.Name, called.Name, "changes", FormatExternalVerb: true);
    }

    private void Store(int[] into, string field, int[] values, in WriteSite write)
    {
        foreach (var id in into)
        {
            var node = _nodes[id];
            switch (node.Kind)
            {
                case EffectNodeKind.Unknown:
                    break;
                case EffectNodeKind.Variable:
                    AddField(FieldsOfVariable(node.Variable), field, values);
                    break;
                case EffectNodeKind.Cell:
                    AddField(FieldsOfCell(node.Holder!, node.Field), field, values);
                    if (write.IsActive) RecordWrite(node, in write);
                    break;
                default:
                    AddField(node, field, values);
                    if (write.IsActive) RecordWrite(node, in write);
                    break;
            }
        }
    }

    private void StoreThrough(int[] addresses, int[] values, in WriteSite write, bool replaces = true)
    {
        foreach (var id in addresses)
        {
            var node = _nodes[id];
            switch (node.Kind)
            {
                case EffectNodeKind.Variable:
                    var v = node.Variable;
                    _frame.Variables[v] = addresses.Length == 1 && replaces ? values : NodeSets.Union(_frame.Variables[v], values);
                    _frame.VariableNullTest[v] = null;
                    _frame.VariableAwaited[v] = false;
                    _frame.VariableAwaitedTest[v] = null;
                    InvalidateNullTestsFor(v);
                    if (!_variableTypes[v].IsValueType && !(replaces && values.Length > 0 && AllExactMade(values)))
                        _frame.VariableMayBeNull[v] = true;
                    FlowToHandlers(_index);
                    break;
                case EffectNodeKind.Cell:
                    Store([node.Holder!.Id], node.Field, values, default);
                    if (write.IsActive) RecordWrite(node, in write);
                    break;
                case EffectNodeKind.Owned:
                    AddField(node, node.IsAddress ? EffectFields.Target : EffectFields.Contents, values);
                    if (write.IsActive) RecordWrite(node, in write);
                    break;
                case EffectNodeKind.Made:
                    var copied = NodeSets.Union(node.Copied, values);
                    _heapChanged |= !ReferenceEquals(copied, node.Copied);
                    node.Copied = copied;
                    break;
            }
        }
    }

    private bool AllExactMade(int[] values)
    {
        for (var i = 0; i < values.Length; i++)
            if (_nodes[values[i]] is not { Kind: EffectNodeKind.Made, IsExact: true }) return false;
        return true;
    }

    private string Describe(EffectNode node)
        => node.Kind != EffectNodeKind.Cell ? node.Path!.Describe(_method)
            : node.Holder!.Path is { } holder ? holder.DescribeField(node.Field, _method) : OwnerPath.Describe(Describe(node.Holder), node.Field);

    // The path of the memory a node stands for, when it is not the method's own.
    private static OwnerPath? OwnerOf(EffectNode node)
    {
        while (node.Kind == EffectNodeKind.Cell) node = node.Holder!;
        return node.Path;
    }

    // A write through the address of a static field, or of a part of the struct in it, changes the field.
    private void NoteStaticWrite(EffectNode node)
    {
        for (; node.Kind == EffectNodeKind.Cell; node = node.Holder!)
            if (node.Field == EffectFields.Target && node.Holder!.Path?.Static is { } field) _facts.StaticWrites.Add((field.Assembly, field.Key));
    }

    private void RecordWrite(EffectNode node, in WriteSite write)
    {
        if (OwnerOf(node) is not { } owner || !IsReported(owner)) return;
        NoteStaticWrite(node);
        _ownWrites.Add(owner.Id);
        var verb = write.FormatFieldVerb ? $"Writes {FieldName(write.Member)} of"
            : write.FormatExternalVerb ? $"{ShortName(write.Type)}.{write.Member} {write.Verb}"
            : write.Verb ?? "";
        _facts.Add(new DirectFact(EffectKind.MutableStatic, owner.IsStatic ? null : owner, _offset, write.Instruction.ToString(),
            new(write.Assembly, write.Type, write.Member),
            $"{verb} {(owner.IsStatic ? "static " : "")}{Describe(node)}."));
    }

    // A type's own initializer may fill its static fields: nothing has read them yet.
    private bool IsReported(OwnerPath owner)
        => owner.Origin.Static is not { } field || !field.IsGenerated && !EffectProgram.IsOwnInitializer(_method, field);

    private EffectSummary Summarize()
    {
        var returned = _returned;
        var hasOwnedStores = !_settleObjects && HasOwnedStores();
        if (returned.Length == 0 && _ownWrites.Count == 0 && !hasOwnedStores)
            return EffectSummary.Empty;

        var results = new HashSet<int>();
        foreach (var id in returned)
            if (IsOwn(_nodes[id])) results.Add(id);

        var visited = _settleObjects ? null : new HashSet<int>();
        var pending = _settleObjects ? null : new Queue<int>();

        SummaryTarget TargetOf(int id)
        {
            var node = _nodes[id];
            if (OwnerOf(node) is { } owner)
            {
                // The address of a part of a struct counts as the address of the struct.
                while (node.Kind == EffectNodeKind.Cell && node.Holder!.Kind == EffectNodeKind.Cell) node = node.Holder;
                return new(SummaryTargetKind.Owned, owner, node.Kind == EffectNodeKind.Cell ? node.Field : null);
            }
            if (node.Kind == EffectNodeKind.Unknown) return new(SummaryTargetKind.Unknown);
            if (visited is not null && visited.Add(id)) pending!.Enqueue(id);
            return new(results.Contains(id) ? SummaryTargetKind.Result : SummaryTargetKind.Interior);
        }

        var returnedTargets = returned.Length == 0 ? ImmutableArray<SummaryTarget>.Empty : InOrder(returned.Select(TargetOf));
        var types = results.Select(id => _nodes[id]).Select(n => n.IsExact ? n.Type : null).DistinctBy(t => t?.Display).ToArray();
        var returnedType = types is [{ } type] && results.Count == returned.Length ? type : null;
        ImmutableArray<OwnerPath> mutated = _ownWrites.Count == 0
            ? []
            : [
                .. _ownWrites.Select(id => _owned[id].Path!).GroupBy(p => p.Origin.Argument).OrderBy(g => g.Key)
                    .SelectMany(g => g.OrderBy(p => p.Depth).ThenBy(p => p.Id).Take(EffectSummary.MaxWrittenPathsPerArgument))
            ];

        if (_settleObjects)
        {
            return new()
            {
                Mutated = mutated,
                Returned = returnedTargets,
                ReturnedType = returnedType
            };
        }

        var resultFields = new SortedDictionary<string, SortedSet<SummaryTarget>>(StringComparer.Ordinal);
        var interiorFields = new SortedDictionary<string, SortedSet<SummaryTarget>>(StringComparer.Ordinal);
        var stores = new List<SummaryStore>();
        if (hasOwnedStores)
        {
            foreach (var node in _nodes.Where(n => n.Kind == EffectNodeKind.Owned && !n.Path!.IsStatic && n.Fields is not null).OrderBy(n => n.Path!.Depth).ThenBy(n => n.Path!.Id).ToArray())
                foreach (var (field, values) in node.Fields!.OrderBy(f => f.Key, StringComparer.Ordinal))
                    stores.Add(new(node.Path!, null, field, InOrder(values.Select(TargetOf))));
            foreach (var ((holder, structField), fields) in _cellFields.Where(c => _nodes[c.Key.Holder].Path is { IsStatic: false } && c.Value.Fields is not null)
                .OrderBy(c => _nodes[c.Key.Holder].Path!.Depth).ThenBy(c => _nodes[c.Key.Holder].Path!.Id).ThenBy(c => c.Key.Field, StringComparer.Ordinal).ToArray())
                foreach (var (field, values) in fields.Fields!.OrderBy(f => f.Key, StringComparer.Ordinal))
                    stores.Add(new(_nodes[holder].Path!, structField, field, InOrder(values.Select(TargetOf))));
        }

        while (pending!.TryDequeue(out var id))
        {
            var node = _nodes[id];
            var into = results.Contains(id) ? resultFields : interiorFields;
            void Export(string field, IEnumerable<int> values)
            {
                if (!into.TryGetValue(field, out var set)) into[field] = set = new(TargetOrder);
                foreach (var value in values) set.Add(TargetOf(value));
            }
            if (node.Fields is not null)
                foreach (var (field, values) in node.Fields) Export(field, values);
            // A struct written field by field: its parts belong to whoever holds it.
            if (_cellFieldsByHolder.TryGetValue(id, out var holderCells))
            {
                for (var i = 0; i < holderCells.Count; i++)
                {
                    var cell = holderCells[i];
                    if (cell.Fields is not null) Export(cell.Field, [cell.Id]);
                }
            }
            foreach (var copied in node.Copied)
            {
                var source = _nodes[copied];
                if (source.Fields is not null)
                    foreach (var (field, values) in source.Fields) Export(field, values);
                if (source.Path is not { } path || (node.Type ?? path.Type) is not { } shared) continue;
                foreach (var field in _program.InstanceFields(shared))
                    Export(field.Name, LoadOne(source, field.Name, field.Type, 0));
            }
        }

        return new()
        {
            Mutated = mutated,
            Stores = [.. stores.Take(EffectSummary.MaxStores)],
            Returned = returnedTargets,
            ReturnedType = returnedType,
            ResultFields = Bounded(resultFields),
            InteriorFields = Bounded(interiorFields)
        };
    }

    private bool HasOwnedStores()
    {
        foreach (var node in _owned.Values)
            if (!node.Path!.IsStatic && node.Fields is not null) return true;
        foreach (var (key, value) in _cellFields)
            if (_nodes[key.Holder].Path is { IsStatic: false } && value.Fields is not null) return true;
        return false;
    }

    private static ImmutableArray<SummaryField> Bounded(SortedDictionary<string, SortedSet<SummaryTarget>> fields)
        => [.. fields.Where(f => f.Value.Count > 0).Take(EffectSummary.MaxFields).Select(f => new SummaryField(f.Key, [.. f.Value.Take(EffectSummary.MaxValues)]))];

    private static bool IsOwn(EffectNode node) => node.Kind != EffectNodeKind.Unknown && OwnerOf(node) is null;

    private static ImmutableArray<SummaryTarget> InOrder(IEnumerable<SummaryTarget> targets) => [.. new SortedSet<SummaryTarget>(targets, TargetOrder).Take(EffectSummary.MaxValues)];

    private static readonly Comparer<SummaryTarget> TargetOrder = Comparer<SummaryTarget>.Create((left, right)
        => left.Kind != right.Kind ? left.Kind.CompareTo(right.Kind) : left.Path != right.Path ? (left.Path?.Id ?? -1).CompareTo(right.Path?.Id ?? -1)
            : string.CompareOrdinal(left.Field, right.Field));
}
