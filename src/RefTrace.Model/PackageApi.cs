using System.Collections.Immutable;

namespace RefTrace.Core;

[Fprog.FunctionalCore]
public sealed class PackageIdentity(
    string package,
    string version,
    string source,
    string sha256,
    string framework,
    ImmutableArray<string> frameworks)
{
    public string Package { get; } = package;
    public string Version { get; } = version;
    public string Source { get; } = source;
    public string Sha256 { get; } = sha256;
    public string Framework { get; } = framework;
    public ImmutableArray<string> Frameworks { get; } = frameworks;
    public string? Published { get; init; }
    public bool? Listed { get; init; }
}

[Fprog.FunctionalCore]
public sealed class PackageAssembly(
    string path,
    AssemblyIdentity identity,
    string? targetFramework,
    string? informationalVersion,
    bool isReferenceAssembly,
    ImmutableArray<ApiType> types)
{
    public string Path { get; } = path;
    public AssemblyIdentity Identity { get; } = identity;
    public string? TargetFramework { get; } = targetFramework;
    public string? InformationalVersion { get; } = informationalVersion;
    public bool IsReferenceAssembly { get; } = isReferenceAssembly;
    public ImmutableArray<ApiType> Types { get; } = types;
    public string? ReferencedBy { get; init; }
}

[Fprog.FunctionalCore]
public sealed class PackageApiReport(PackageIdentity package, ImmutableArray<PackageAssembly> assemblies)
{
    public PackageIdentity Package { get; } = package;
    public ImmutableArray<PackageAssembly> Assemblies { get; } = assemblies;
}

[Fprog.FunctionalCore]
public sealed class ApiTypeChange(
    string name,
    string change,
    string? before,
    string? after,
    ImmutableArray<string> removed,
    ImmutableArray<string> added)
{
    public string Name { get; } = name;
    public string Change { get; } = change;
    public string? Before { get; } = before;
    public string? After { get; } = after;
    public ImmutableArray<string> Removed { get; } = removed;
    public ImmutableArray<string> Added { get; } = added;
}

[Fprog.FunctionalCore]
public sealed class PackageApiChangeReport(
    PackageIdentity before,
    PackageIdentity after,
    ImmutableArray<ApiTypeChange> types)
{
    public PackageIdentity Before { get; } = before;
    public PackageIdentity After { get; } = after;
    public ImmutableArray<ApiTypeChange> Types { get; } = types;
}

[Fprog.FunctionalCore]
public static class ApiText
{
    public static string Describe(ApiType type) => Head(type) + Facts(type);

    public static string Declaration(ApiType type)
    {
        var generics = type.GenericParameters.IsEmpty ? ""
            : "<" + string.Join(", ", type.GenericParameters.Select(static parameter => parameter.Name)) + ">";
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

[Fprog.FunctionalCore]
public static class ApiComparison
{
    public static ImmutableArray<ApiTypeChange> Compare(ImmutableArray<PackageAssembly> before, ImmutableArray<PackageAssembly> after)
    {
        var older = Index(before);
        var newer = Index(after);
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
                case (true, { } removedType, false, _):
                    changes.Add(new(name, "removed", ApiText.Declaration(removedType), null, Signatures(removedType), []));
                    break;
                case (true, { } beforeType, true, { } afterType):
                    var declaredBefore = ApiText.Declaration(beforeType);
                    var declaredAfter = ApiText.Declaration(afterType);
                    var membersBefore = Signatures(beforeType);
                    var membersAfter = Signatures(afterType);
                    var removed = membersBefore.Except(membersAfter, StringComparer.Ordinal).ToImmutableArray();
                    var added = membersAfter.Except(membersBefore, StringComparer.Ordinal).ToImmutableArray();
                    if (!removed.IsEmpty || !added.IsEmpty || !string.Equals(declaredBefore, declaredAfter, StringComparison.Ordinal))
                        changes.Add(new(name, "changed", declaredBefore, declaredAfter, removed, added));
                    break;
            }
        }
        return changes.ToImmutable();
    }

    private static ImmutableArray<string> Signatures(ApiType type) => type.Members.Select(member =>
    {
        var inheritedObsolete = member.Obsolete == type.Obsolete && member.ObsoleteIsError == type.ObsoleteIsError;
        return ApiText.Markers(member.Experimental == type.Experimental ? null : member.Experimental,
            inheritedObsolete ? null : member.Obsolete, inheritedObsolete ? null : member.ObsoleteIsError) + member.Signature;
    }).ToImmutableArray();

    private static ImmutableSortedDictionary<string, ApiType> Index(ImmutableArray<PackageAssembly> assemblies)
    {
        var all = assemblies.SelectMany(static assembly => assembly.Types.Select(type => (Assembly: assembly.Identity.Name, Type: type))).ToImmutableArray();
        var repeated = all.GroupBy(static item => item.Type.Name, StringComparer.Ordinal)
            .Where(static group => group.Count() > 1)
            .Select(static group => group.Key)
            .ToImmutableHashSet(StringComparer.Ordinal);
        var index = ImmutableSortedDictionary.Create<string, ApiType>(StringComparer.Ordinal);
        foreach (var (assembly, type) in all)
        {
            var key = repeated.Contains(type.Name) ? $"{type.Name} ({assembly})" : type.Name;
            if (!index.ContainsKey(key)) index = index.SetItem(key, type);
        }
        return index;
    }
}
