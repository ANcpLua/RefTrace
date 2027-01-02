using System.Collections.Immutable;
using Ward;

namespace RefTrace.Core;

[Ward.FunctionalCore]
public sealed record PackageIdentity(string Package, string Version, string Source, string Sha256,
    string Framework, EquatableArray<string> Frameworks)
{
    public string? Published { get; init; }
    public bool? Listed { get; init; }
}

[Ward.FunctionalCore]
public sealed record PackageAssembly(string Path, AssemblyIdentity Identity, string? TargetFramework,
    string? InformationalVersion, bool IsReferenceAssembly, EquatableArray<ApiType> Types)
{
    public string? ReferencedBy { get; init; }
    public EquatableArray<ForwardedType> Forwards { get; init; } = [];
}

[Ward.FunctionalCore]
public sealed record PackageApiReport(PackageIdentity Package, EquatableArray<PackageAssembly> Assemblies);

[Ward.FunctionalCore]
public sealed record ApiTypeChange(string Name, string Change, string? Before, string? After,
    EquatableArray<string> Removed, EquatableArray<string> Added)
{
    // The assembly that a type is in now, when Change is "moved".
    public string? MovedTo { get; init; }
}

[Ward.FunctionalCore]
public sealed record PackageApiChangeReport(PackageIdentity Before, PackageIdentity After, EquatableArray<ApiTypeChange> Types);

[Ward.FunctionalCore]
public static class ApiText
{
    public static string Declaration(ApiType type)
    {
        var generics = type.GenericParameters.IsEmpty ? ""
            : "<" + string.Join(", ", type.GenericParameters.Select(static parameter =>
                parameter.Variance is null ? parameter.Name : parameter.Variance + " " + parameter.Name)) + ">";
        string[] bases =
        [
            .. type.BaseType is null or "System.Object" or "System.ValueType" or "System.Enum" or "System.MulticastDelegate"
                ? Array.Empty<string>() : [type.BaseType],
            .. type.Interfaces
        ];
        var constraints = string.Concat(type.GenericParameters.Where(static parameter => !parameter.Constraints.IsEmpty)
            .Select(static parameter => " where " + parameter.Name + " : " + string.Join(", ", parameter.Constraints)));
        return Head(type) + generics + (bases.Length == 0 ? "" : " : " + string.Join(", ", bases)) + constraints + Facts(type);
    }

    public static string Line(ApiMember member)
        => Markers(member.Experimental, member.Obsolete, member.ObsoleteIsError) + member.Signature;

    public static string Markers(string? experimental, string? obsolete, bool? obsoleteIsError)
    {
        var text = "";
        if (experimental is not null) text += experimental.Length == 0 ? "[experimental] " : $"[experimental {experimental}] ";
        if (obsolete is not null)
        {
            var message = string.Join(' ', obsolete.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
            text += "[obsolete" + (obsoleteIsError == true ? " error" : "") + (message.Length == 0 ? "" : ": " + message) + "] ";
        }
        return text;
    }

    private static string Head(ApiType type)
        => Markers(type.Experimental, type.Obsolete, type.ObsoleteIsError) + string.Join(" ", [.. type.Modifiers, type.Kind, type.Name]);

    private static string Facts(ApiType type)
    {
        var text = "";
        if (type.UnionCases is { } cases) text += "; union of " + (cases.IsEmpty ? "no public single-parameter constructors" : string.Join(", ", cases));
        if (type.ClosedDerivedTypes is { } derived) text += "; direct subtypes: " + string.Join(", ", derived);
        if (type.Layout is { } layout && (type.Kind, layout) is not (("class", "auto") or ("struct", "sequential"))) text += "; layout: " + layout;
        return text;
    }
}

[Ward.FunctionalCore]
public static class ApiComparison
{
    public static EquatableArray<ApiTypeChange> Compare(EquatableArray<PackageAssembly> before, EquatableArray<PackageAssembly> after)
    {
        var repeated = RepeatedNames(before).Union(RepeatedNames(after));
        var repeatedByAssembly = RepeatedAssemblyKeys(before).Union(RepeatedAssemblyKeys(after));
        var older = Index(before, repeated, repeatedByAssembly);
        var newer = Index(after, repeated, repeatedByAssembly);
        var changes = ImmutableArray.CreateBuilder<ApiTypeChange>();
        foreach (var name in older.Keys.Union(newer.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            var hasBefore = older.TryGetValue(name, out var was);
            var hasAfter = newer.TryGetValue(name, out var now);
            switch ((hasBefore, was, hasAfter, now))
            {
                case (false, _, true, { } addedType):
                    changes.Add(new(name, "added", null, ApiText.Declaration(addedType), [], Signatures(addedType)));
                    break;
                case (true, { } goneType, false, _):
                    changes.Add(after.SelectMany(static assembly => assembly.Forwards).FirstOrDefault(type => type.Name == goneType.Name) is { } moved
                        ? new(name, "moved", ApiText.Declaration(goneType), null, [], []) { MovedTo = moved.Assembly }
                        : new(name, "removed", ApiText.Declaration(goneType), null, Signatures(goneType), []));
                    break;
                case (true, { } beforeType, true, { } afterType):
                    var declaredBefore = ApiText.Declaration(beforeType);
                    var declaredAfter = ApiText.Declaration(afterType);
                    var membersBefore = Signatures(beforeType);
                    var membersAfter = Signatures(afterType);
                    var removed = Difference(membersBefore, membersAfter);
                    var added = Difference(membersAfter, membersBefore);
                    if (!removed.IsEmpty || !added.IsEmpty || !string.Equals(declaredBefore, declaredAfter, StringComparison.Ordinal))
                        changes.Add(new(name, "changed", declaredBefore, declaredAfter, removed, added));
                    break;
            }
        }
        return changes.ToImmutable();
    }

    private static ImmutableArray<string> Difference(ImmutableArray<string> left, ImmutableArray<string> right)
    {
        var counts = ImmutableSortedDictionary.Create<string, int>(StringComparer.Ordinal);
        foreach (var item in right) counts = counts.SetItem(item, counts.GetValueOrDefault(item) + 1);
        var result = ImmutableArray.CreateBuilder<string>();
        foreach (var item in left)
        {
            if (counts.TryGetValue(item, out var remaining) && remaining > 0) counts = counts.SetItem(item, remaining - 1);
            else result.Add(item);
        }
        return result.ToImmutable();
    }

    private static ImmutableArray<string> Signatures(ApiType type) => type.Members.Select(member =>
    {
        var inheritedObsolete = member.Obsolete == type.Obsolete && member.ObsoleteIsError == type.ObsoleteIsError;
        return ApiText.Markers(member.Experimental == type.Experimental ? null : member.Experimental,
            inheritedObsolete ? null : member.Obsolete, inheritedObsolete ? null : member.ObsoleteIsError) + member.Signature;
    }).ToImmutableArray();

    private static ImmutableHashSet<string> RepeatedNames(EquatableArray<PackageAssembly> assemblies)
        => assemblies.SelectMany(static assembly => assembly.Types)
            .GroupBy(static type => type.Name, StringComparer.Ordinal)
            .Where(static group => group.Count() > 1)
            .Select(static group => group.Key)
            .ToImmutableHashSet(StringComparer.Ordinal);

    private static ImmutableHashSet<(string TypeName, string AssemblyName)> RepeatedAssemblyKeys(EquatableArray<PackageAssembly> assemblies)
        => assemblies.SelectMany(static assembly => assembly.Types.Select(type => (type.Name, assembly.Identity.Name)))
            .GroupBy(static pair => pair)
            .Where(static group => group.Count() > 1)
            .Select(static group => group.Key)
            .ToImmutableHashSet();

    private static ImmutableSortedDictionary<string, ApiType> Index(
        EquatableArray<PackageAssembly> assemblies,
        ImmutableHashSet<string> repeated,
        ImmutableHashSet<(string TypeName, string AssemblyName)> repeatedByAssembly)
    {
        var index = ImmutableSortedDictionary.Create<string, ApiType>(StringComparer.Ordinal);
        foreach (var assembly in assemblies)
            foreach (var type in assembly.Types)
            {
                var key = repeatedByAssembly.Contains((type.Name, assembly.Identity.Name))
                    ? $"{type.Name} ({assembly.Identity.Name}, {assembly.Path})"
                    : repeated.Contains(type.Name)
                        ? $"{type.Name} ({assembly.Identity.Name})"
                        : type.Name;
                if (!index.ContainsKey(key)) index = index.SetItem(key, type);
            }
        return index;
    }
}
