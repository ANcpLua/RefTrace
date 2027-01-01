using System.Collections.Immutable;
using System.Globalization;

namespace RefTrace.Metadata;

// Where a value came from that a method did not make: a parameter or a static field, and the fields read from there.
// Paths are shared per program, so two equal paths are one object.
internal sealed class OwnerPath
{
    public const int MaxDepth = 3;

    public required int Id { get; init; }
    public OwnerPath? Parent { get; init; }
    public required OwnerPath? Root { private get; init; }
    public int Argument { get; init; } = -1;
    public EffectFieldReference? Static { get; init; }
    public string Field { get; init; } = "";
    public EffectType? Type { get; init; }
    public int Depth { get; init; }

    public OwnerPath Origin => Root ?? this;
    public bool IsStatic => Origin.Static is not null;

    // "values", "this._items[]", "Cache.s_entries". The fields of a closure or a state machine are the variables of
    // the method it was made for.
    public string Describe(EffectMethod method)
        => Static is not null ? Static.Key : Parent is null ? method.ArgumentName(Argument) : Parent.DescribeField(Field, method);

    public string DescribeField(string field, EffectMethod method)
    {
        if (Parent is not null || Argument != 0 || !method.HasThis || !method.Type.IsGenerated) return Describe(Describe(method), field);
        return field.StartsWith("<>4__this", StringComparison.Ordinal) ? "this"
            : field.StartsWith('<') && field.IndexOf('>', StringComparison.Ordinal) is > 1 and var end ? field[1..end] : field;
    }

    public static string Describe(string holder, string field)
        => field switch
        {
            EffectFields.Contents => holder + "[]",
            EffectFields.Target => holder,
            // An automatic property's field: <Name>k__BackingField.
            ['<', .., '>', 'k', '_', '_', 'B', 'a', 'c', 'k', 'i', 'n', 'g', 'F', 'i', 'e', 'l', 'd'] => holder + "." + field[1..^16],
            _ => holder + "." + field.TrimStart('.')
        };
}

internal static class EffectFields
{
    // What a container holds.
    public const string Contents = "[]";
    // What a reference (ref, in, out, or the this of a struct) points at.
    public const string Target = "*";
    // What an asynchronous state machine will return.
    public const string Result = "<result>";
    // The object a reader or a writer was made from.
    public const string Wrapped = "<wrapped>";

    // An iterator keeps each parameter twice, and hands its elements out through a field.
    public static string Normalize(string field)
        => field.StartsWith("<>3__", StringComparison.Ordinal) ? field[5..] : field == "<>2__current" ? Contents : field;
}

internal sealed class OwnerPaths
{
    private readonly Dictionary<(int Parent, string Field, string Type), OwnerPath> _fields = [];
    private readonly Dictionary<(int Argument, string Type), OwnerPath> _arguments = [];
    private readonly Dictionary<(string Assembly, string Field), OwnerPath> _statics = [];
    private int _next;

    public OwnerPath Argument(int argument, EffectType type)
        => _arguments.TryGetValue((argument, type.Display), out var known) ? known
            : _arguments[(argument, type.Display)] = new() { Id = _next++, Root = null, Argument = argument, Type = type };

    public OwnerPath Static(EffectFieldReference field)
        => _statics.TryGetValue((field.Assembly, field.Key), out var known) ? known
            : _statics[(field.Assembly, field.Key)] = new() { Id = _next++, Root = null, Static = field, Type = field.Type };

    // Returns null beyond MaxDepth so deep reads become unknown instead of collapsing sibling fields onto parent.
    public OwnerPath? Field(OwnerPath parent, string field, EffectType? type)
    {
        if (parent.Depth >= OwnerPath.MaxDepth) return null;
        var key = (parent.Id, field, type?.Display ?? "");
        return _fields.TryGetValue(key, out var known) ? known
            : _fields[key] = new() { Id = _next++, Parent = parent, Root = parent.Origin, Field = field, Type = type, Depth = parent.Depth + 1 };
    }
}

// What a caller needs to know about a method. Result stands for the object it returns, Interior for everything else
// it made and left reachable.
// With Field it is the address of that field or element of Path, as `ref int First() => ref _items[0]` returns it.
internal readonly record struct SummaryTarget(SummaryTargetKind Kind, OwnerPath? Path = null, string? Field = null);

internal enum SummaryTargetKind { Unknown, Result, Interior, Owned }

// Values were written to a field of Node, or to a field of the struct that StructField of Node holds.
internal sealed class SummaryStore(OwnerPath node, string? structField, string field, ImmutableArray<SummaryTarget> values)
{
    public OwnerPath Node { get; } = node;
    public string? StructField { get; } = structField;
    public string Field { get; } = field;
    public ImmutableArray<SummaryTarget> Values { get; } = values;

    public bool SameAs(SummaryStore other)
        => Node == other.Node && string.Equals(StructField, other.StructField, StringComparison.Ordinal)
           && string.Equals(Field, other.Field, StringComparison.Ordinal) && Values.SequenceEqual(other.Values);
}

// What a returned or reachable object holds in one of its fields.
internal sealed class SummaryField(string name, ImmutableArray<SummaryTarget> values)
{
    public string Name { get; } = name;
    public ImmutableArray<SummaryTarget> Values { get; } = values;

    public bool SameAs(SummaryField other) => string.Equals(Name, other.Name, StringComparison.Ordinal) && Values.SequenceEqual(other.Values);
}

internal sealed class EffectSummary
{
    public ImmutableArray<OwnerPath> Mutated { get; init; } = [];
    public ImmutableArray<SummaryStore> Stores { get; init; } = [];
    public ImmutableArray<SummaryTarget> Returned { get; init; } = [];
    // The returned object's own type, when every way out returns that one.
    public EffectType? ReturnedType { get; init; }
    public ImmutableArray<SummaryField> ResultFields { get; init; } = [];
    public ImmutableArray<SummaryField> InteriorFields { get; init; } = [];

    // Large object graphs that call each other in circles would make summaries grow with every round. What is left out
    // is what lies deepest, and leaving it out can hide an effect but never invent one.
    public const int MaxWrittenPathsPerArgument = 12;
    public const int MaxStores = 32;
    public const int MaxFields = 24;
    public const int MaxValues = 8;

    // The same knowledge of what is written and returned, with what this summary knows of the objects.
    public EffectSummary WithObjectsOf(EffectSummary settled) => new()
    {
        Mutated = Mutated,
        Returned = Returned,
        ReturnedType = ReturnedType,
        Stores = settled.Stores,
        ResultFields = settled.ResultFields,
        InteriorFields = settled.InteriorFields
    };

    public static EffectSummary Empty { get; } = new();
    public static EffectSummary NoBody { get; } = new() { Returned = [new(SummaryTargetKind.Unknown)] };

    public bool SameAs(EffectSummary other)
        => Mutated.SequenceEqual(other.Mutated) && Returned.SequenceEqual(other.Returned)
           && string.Equals(ReturnedType?.Display, other.ReturnedType?.Display, StringComparison.Ordinal)
           && Same(Stores, other.Stores, (a, b) => a.SameAs(b)) && Same(ResultFields, other.ResultFields, (a, b) => a.SameAs(b))
           && Same(InteriorFields, other.InteriorFields, (a, b) => a.SameAs(b));

    private static bool Same<T>(ImmutableArray<T> left, ImmutableArray<T> right, Func<T, T, bool> areSame)
    {
        if (left.Length != right.Length) return false;
        for (var i = 0; i < left.Length; i++)
            if (!areSame(left[i], right[i])) return false;
        return true;
    }
}

internal sealed record EffectTarget(string Assembly, string Type, string Member);

// An effect that an instruction of the method has by itself. Owner is null for what touches the outside, else the
// path of the memory it writes to.
// Reads names the static field that is only read here: no effect if it turns out that nothing changes the field.
internal sealed record DirectFact(EffectKind Kind, OwnerPath? Owner, int Offset, string Instruction, EffectTarget Target, string Reason,
    EffectFieldReference? Reads = null);

// A call into a scanned method. Declared names the member called when the callee is one of its possible targets.
internal sealed record CallFact(EffectMethod Callee, int Offset, string? Declared, bool IsFolded);

// The callee writes to memory that this method knows as Owner; null when that is a static field.
internal sealed record WriteThroughCall(OwnerPath? Owner, OwnerPath CalleePath, CallFact Call);

internal sealed class MethodFacts
{
    public List<DirectFact> Direct { get; } = [];
    public List<CallFact> Calls { get; } = [];
    public List<WriteThroughCall> Writes { get; } = [];
    // Static fields that get another value here, outside their own type's initializer.
    public HashSet<(string Assembly, string Field)> StaticWrites { get; } = [];
    private readonly HashSet<(EffectKind, int Owner, int Offset, string Member)> _direct = [];
    private readonly HashSet<(int Callee, int Offset)> _calls = [];
    private readonly HashSet<(int Owner, int CalleePath, int Callee, int Offset)> _writes = [];

    public void Clear()
    {
        Direct.Clear();
        Calls.Clear();
        Writes.Clear();
        StaticWrites.Clear();
        _direct.Clear();
        _calls.Clear();
        _writes.Clear();
    }

    public void Add(DirectFact fact)
    {
        if (_direct.Add((fact.Kind, fact.Owner?.Id ?? -1, fact.Offset, fact.Target.Member))) Direct.Add(fact);
    }

    public void Add(CallFact fact)
    {
        if (_calls.Add((fact.Callee.Index, fact.Offset))) Calls.Add(fact);
    }

    public void Add(WriteThroughCall fact)
    {
        if (_writes.Add((fact.Owner?.Id ?? -1, fact.CalleePath.Id, fact.Call.Callee.Index, fact.Call.Offset))) Writes.Add(fact);
    }

    public static string At(int offset) => "IL_" + offset.ToString("x4", CultureInfo.InvariantCulture);
}
