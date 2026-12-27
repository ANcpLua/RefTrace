using System.Collections.Immutable;

namespace RefTrace.Metadata;

internal enum EffectNodeKind
{
    // Not known where it comes from: a write to it is not reported.
    Unknown,
    // Reached from a parameter or a static field: Path says from where.
    Owned,
    // Made by this method or by something it called.
    Made,
    // The address of an argument or a local variable, and what is written into the struct that lives there.
    Variable,
    VariableFields,
    // The address of a field or an element, and what is written into the struct that lives there.
    Cell,
    CellFields
}

internal sealed class EffectNode(int id, EffectNodeKind kind)
{
    public int Id { get; } = id;
    public EffectNodeKind Kind { get; } = kind;
    public OwnerPath? Path { get; init; }
    // A reference (ref, in, out) or the this of a struct: reading through it gives another object.
    public bool IsAddress { get; init; }
    // The this of a constructor or the target of an out parameter: nothing was there before.
    public bool StartsEmpty { get; init; }
    public int Variable { get; init; } = -1;
    public EffectNode? Holder { get; init; }
    public string Field { get; init; } = "";

    public EffectType? Type { get; set; }
    // Type is the object's own type and not only its declared one.
    public bool IsExact { get; set; }
    // Made outside the scan: what it holds is unknown, so its parts count as itself.
    public bool IsOpaque { get; set; }
    // An interpolated string that was given a culture, or a Random that was given a seed.
    public bool IsSettled { get; set; }
    // Where a stackalloc made it, else -1.
    public int StackSite { get; set; } = -1;
    public Dictionary<string, int[]>? Fields { get; private set; }
    // Struct values copied into this object as a whole.
    public int[] Copied { get; set; } = [];
    public EffectMethodReference? Function { get; set; }
    public bool FunctionIsVirtual { get; set; }
    public int[] FunctionTarget { get; set; } = [];

    public int[] this[string field] => Fields is not null && Fields.TryGetValue(field, out var nodes) ? nodes : [];

    public bool Add(string field, int[] nodes)
    {
        if (nodes.Length == 0) return false;
        Fields ??= new(StringComparer.Ordinal);
        var before = this[field];
        var after = NodeSets.Union(before, nodes);
        if (ReferenceEquals(before, after)) return false;
        Fields[field] = after;
        return true;
    }
}

internal static class NodeSets
{
    // Sorted sets of node numbers. A large set keeps the first ones: the rest are of the same making.
    private const int Limit = 32;

    public static int[] Add(int[] set, int item)
    {
        if (set.Length == 0) return [item];
        if (set.Length >= Limit) return set;
        var index = Array.BinarySearch(set, item);
        if (index >= 0) return set;
        var insertAt = ~index;
        var result = new int[set.Length + 1];
        if (insertAt > 0) Array.Copy(set, 0, result, 0, insertAt);
        result[insertAt] = item;
        if (insertAt < set.Length) Array.Copy(set, insertAt, result, insertAt + 1, set.Length - insertAt);
        return result;
    }

    public static int[] Union(int[] left, int[] right)
    {
        if (right.Length == 0 || ReferenceEquals(left, right)) return left;
        if (left.Length == 0) return right;
        if (left.Length >= Limit) return left;
        var extra = 0;
        foreach (var item in right)
            if (Array.BinarySearch(left, item) < 0) extra++;
        if (extra == 0) return left;
        var result = new int[left.Length + extra];
        int l = 0, r = 0, n = 0;
        while (l < left.Length || r < right.Length)
        {
            if (r >= right.Length || l < left.Length && left[l] < right[r]) result[n++] = left[l++];
            else if (l >= left.Length || right[r] < left[l]) result[n++] = right[r++];
            else
            {
                result[n++] = left[l++];
                r++;
            }
        }
        return result;
    }
}

// Which declared or known types exclude that one object is both.
internal sealed class TypeRelations(EffectProgram program)
{
    public bool Excludes(EffectType? stored, bool isExact, EffectType? wanted)
    {
        if (stored is null || wanted is null || stored.IsParameter || wanted.IsParameter) return false;
        if (wanted.Name == "System.Object" && wanted.Kind == EffectTypeKind.Primitive || stored.Name == "System.Object" && stored.Kind == EffectTypeKind.Primitive) return false;
        if (stored.Kind == EffectTypeKind.Array && wanted.Kind == EffectTypeKind.Array) return ExcludesElement(stored.Arguments[0], wanted.Arguments[0]);
        if (stored.Kind == EffectTypeKind.Array || wanted.Kind == EffectTypeKind.Array)
        {
            var other = stored.Kind == EffectTypeKind.Array ? wanted : stored;
            return IsKnownClass(other) || program.FindType(other) is { IsInterface: false };
        }
        if (stored.Kind != EffectTypeKind.Named || wanted.Kind != EffectTypeKind.Named) return false;
        // A pair stands for its key and its value, as dictionary.Values hands them out without it.
        if (!string.Equals(stored.Name, wanted.Name, StringComparison.Ordinal))
        {
            if (ExternalCalls.IsTransparent(stored.Name)) return stored.Arguments.All(a => a.IsImmutableLeaf || Excludes(a, false, wanted));
            if (ExternalCalls.IsTransparent(wanted.Name)) return wanted.Arguments.All(a => a.IsImmutableLeaf || Excludes(stored, isExact, a));
        }
        // A struct is no class, and a class no struct; a generic struct such as KeyValuePair stands for what it holds.
        if (wanted is { IsValueType: true, Arguments.IsEmpty: true } && !stored.IsValueType && program.FindType(stored) is { IsInterface: false, IsValueType: false }) return true;
        if (stored.IsValueType && !wanted.IsValueType && program.FindType(wanted) is { IsInterface: false, IsValueType: false }) return true;
        if (string.Equals(stored.Name, wanted.Name, StringComparison.Ordinal))
            return !wanted.Arguments.IsEmpty && IsKnownClass(wanted) && !EffectType.CanBeSame(stored, wanted);
        var storedDefinition = program.FindType(stored);
        var wantedDefinition = program.FindType(wanted);
        if (storedDefinition is not null && wantedDefinition is not null)
        {
            if (program.IsSubtype(storedDefinition, wanted.Name) || !isExact && program.IsSubtype(wantedDefinition, stored.Name)) return false;
            return !storedDefinition.IsInterface && !wantedDefinition.IsInterface || isExact
                || storedDefinition.IsSealed || wantedDefinition.IsSealed;
        }
        if (storedDefinition is not null)
            return !program.IsSubtype(storedDefinition, wanted.Name) && !program.HasUnknownBase(storedDefinition)
                && (isExact || storedDefinition.IsSealed || IsKnownClass(wanted));
        if (wantedDefinition is not null)
            return !program.IsSubtype(wantedDefinition, stored.Name) && !program.HasUnknownBase(wantedDefinition) && IsKnownClass(stored);
        return IsKnownClass(stored) && IsKnownClass(wanted);
    }

    private bool ExcludesElement(EffectType stored, EffectType wanted)
        => stored.IsImmutableLeaf || wanted.IsImmutableLeaf
            ? !stored.IsParameter && !wanted.IsParameter
              && !IsCovariantStringElement(stored, wanted) && !IsCovariantStringElement(wanted, stored)
              && !string.Equals(stored.Name, wanted.Name, StringComparison.Ordinal)
            : Excludes(stored, false, wanted);

    private bool IsCovariantStringElement(EffectType candidate, EffectType other)
        => candidate.Name == "System.String"
           && (other.Name == "System.Object" && other.Kind == EffectTypeKind.Primitive
               || other.Kind == EffectTypeKind.Named && !other.IsValueType && !IsKnownClass(other) && program.FindType(other) is not { IsInterface: false });

    // Whether a value of this type is one that a function parameter of that type can have received.
    public bool Fits(EffectType? stored, EffectType wanted)
        => stored is not null && !stored.IsParameter && (string.Equals(stored.Display, wanted.Display, StringComparison.Ordinal)
            || program.FindType(stored) is { } definition && program.IsSubtype(definition, wanted.Name));

    // Classes whose place in the hierarchy is known without reading their assembly.
    private static bool IsKnownClass(EffectType type)
        => type.Name is "System.Collections.Generic.List`1" or "System.Collections.Generic.Dictionary`2" or "System.Collections.Generic.HashSet`1"
            or "System.Collections.Generic.Queue`1" or "System.Collections.Generic.Stack`1" or "System.Collections.Generic.LinkedList`1"
            or "System.Collections.Generic.SortedDictionary`2" or "System.Collections.Generic.SortedSet`1" or "System.Collections.Generic.SortedList`2"
            or "System.Collections.Generic.PriorityQueue`2" or "System.Collections.Concurrent.ConcurrentDictionary`2"
            or "System.Collections.Concurrent.ConcurrentQueue`1" or "System.Collections.Immutable.ImmutableArray`1"
            or "System.Collections.Immutable.ImmutableDictionary`2" or "System.Collections.Immutable.ImmutableList`1"
            or "System.Text.StringBuilder" or "System.Text.RegularExpressions.Regex" or "System.Type" or "System.Exception"
            or "System.Threading.CancellationTokenSource";
}
