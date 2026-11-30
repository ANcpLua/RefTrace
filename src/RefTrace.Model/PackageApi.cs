namespace RefTrace.Core;

// Where a package file came from and which of its framework folders was read.
// Published and Listed come from the feed's registration; both are null for a local .nupkg file.
public sealed record PackageIdentity(string Package, string Version, string Source, string Sha256,
    string Framework, IReadOnlyList<string> Frameworks)
{
    public string? Published { get; init; }
    public bool? Listed { get; init; }
}

// One assembly of the selected framework folder and its declared public and protected API.
public sealed record PackageAssembly(string Path, AssemblyIdentity Identity, string? TargetFramework,
    string? InformationalVersion, bool IsReferenceAssembly, IReadOnlyList<ApiType> Types)
{
    // The package's build file whose <Reference> item brings this assembly in; null for lib/ and ref/.
    public string? ReferencedBy { get; init; }
}

public sealed record PackageApiReport(PackageIdentity Package, IReadOnlyList<PackageAssembly> Assemblies);

// Change is "added", "removed" or "changed". Before and After hold the type's declaration line on the side
// where the type exists; Removed and Added hold member signatures.
public sealed record ApiTypeChange(string Name, string Change, string? Before, string? After,
    IReadOnlyList<string> Removed, IReadOnlyList<string> Added);

public sealed record PackageApiChangeReport(PackageIdentity Before, PackageIdentity After,
    IReadOnlyList<ApiTypeChange> Types);

public static class ApiText
{
    // Kind, modifiers and the C# 15 / .NET 11 type facts that metadata records beyond the members.
    public static string Describe(ApiType type) => Head(type) + Facts(type);

    // The whole declaration on one line: type parameters, base type, interfaces and constraints included.
    public static string Declaration(ApiType type)
    {
        var generics = type.GenericParameters.Count == 0 ? ""
            : "<" + string.Join(", ", type.GenericParameters.Select(parameter => parameter.Name)) + ">";
        // The kind already says what these base types say.
        string[] bases =
        [
            .. type.BaseType is null or "System.Object" or "System.ValueType" or "System.Enum" or "System.MulticastDelegate"
                ? Array.Empty<string>() : [type.BaseType],
            .. type.Interfaces
        ];
        var constraints = string.Concat(type.GenericParameters.Where(parameter => parameter.Constraints.Count != 0)
            .Select(parameter => " where " + parameter.Name + " : " + string.Join(", ", parameter.Constraints)));
        return Head(type) + generics + (bases.Length == 0 ? "" : " : " + string.Join(", ", bases)) + constraints + Facts(type);
    }

    // A member's signature with its stability markers in front, as the listings print it.
    public static string Line(ApiMember member)
        => Markers(member.Experimental, member.Obsolete, member.ObsoleteIsError) + member.Signature;

    // [experimental ID] and [obsolete: message]; a use of such an API is a compiler diagnostic.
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
        if (type.UnionCases is { } cases) text += "; union of " + (cases.Count == 0 ? "no public single-parameter constructors" : string.Join(", ", cases));
        if (type.ClosedDerivedTypes is { } derived) text += "; direct subtypes: " + string.Join(", ", derived);
        if (type.Layout is { } layout && (type.Kind, layout) is not (("class", "auto") or ("struct", "sequential"))) text += "; layout: " + layout;
        return text;
    }
}

public static class ApiComparison
{
    // Types are matched by name across all assemblies of a package version, so a type that moves to another
    // assembly of the same package is not reported. Members are matched by their signature and their own
    // markers: a changed signature, or a member that stops being experimental, is one removed and one added line.
    public static IReadOnlyList<ApiTypeChange> Compare(IReadOnlyList<PackageAssembly> before, IReadOnlyList<PackageAssembly> after)
    {
        var older = Index(before);
        var newer = Index(after);
        var changes = new List<ApiTypeChange>();
        foreach (var name in older.Keys.Union(newer.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            older.TryGetValue(name, out var was);
            newer.TryGetValue(name, out var now);
            if (was is null) changes.Add(new(name, "added", null, ApiText.Declaration(now!), [], Signatures(now!)));
            else if (now is null) changes.Add(new(name, "removed", ApiText.Declaration(was), null, Signatures(was), []));
            else
            {
                var (declaredBefore, declaredAfter) = (ApiText.Declaration(was), ApiText.Declaration(now));
                var (membersBefore, membersAfter) = (Signatures(was), Signatures(now));
                var removed = membersBefore.Except(membersAfter, StringComparer.Ordinal).ToArray();
                var added = membersAfter.Except(membersBefore, StringComparer.Ordinal).ToArray();
                if (removed.Length != 0 || added.Length != 0 || !string.Equals(declaredBefore, declaredAfter, StringComparison.Ordinal))
                    changes.Add(new(name, "changed", declaredBefore, declaredAfter, removed, added));
            }
        }
        return changes;
    }

    // A marker a member only has through its type stays on the type's declaration line, so a type that
    // stops being experimental is one changed line and not one per member.
    private static string[] Signatures(ApiType type) => type.Members.Select(member =>
    {
        var inheritedObsolete = member.Obsolete == type.Obsolete && member.ObsoleteIsError == type.ObsoleteIsError;
        return ApiText.Markers(member.Experimental == type.Experimental ? null : member.Experimental,
            inheritedObsolete ? null : member.Obsolete, inheritedObsolete ? null : member.ObsoleteIsError) + member.Signature;
    }).ToArray();

    private static Dictionary<string, ApiType> Index(IReadOnlyList<PackageAssembly> assemblies)
    {
        var all = assemblies.SelectMany(assembly => assembly.Types.Select(type => (Assembly: assembly.Identity.Name, Type: type))).ToArray();
        var repeated = all.GroupBy(item => item.Type.Name, StringComparer.Ordinal).Where(group => group.Count() > 1)
            .Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        Dictionary<string, ApiType> index = new(StringComparer.Ordinal);
        // A type name that several assemblies of one version declare is told apart by its assembly.
        foreach (var (assembly, type) in all)
            index.TryAdd(repeated.Contains(type.Name) ? $"{type.Name} ({assembly})" : type.Name, type);
        return index;
    }
}
