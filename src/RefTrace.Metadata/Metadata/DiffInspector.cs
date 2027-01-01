using System.Collections.Immutable;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Resources;
using System.Security.Cryptography;
using RefTrace.Core;

namespace RefTrace.Metadata;

public sealed record DiffAssemblyInput(byte[] Bytes, string SourcePath, string? TimestampUtc = null);

public sealed record DiffAssemblyComparison(
    DiffSide Before,
    DiffSide After,
    DiffAssemblyResult Result,
    Ward.EquatableArray<string> Notes = default);

/// <summary>
///     Compares two managed assemblies across identity, public API, static effects, shapes, layers, and what each
///     method does: <see cref="MethodBodyReader" /> brings the compiled bodies into a form that a rebuild of the same
///     source doesn't change.
/// </summary>
public static class DiffInspector
{
    public const string NormalizedIlStatus = "normalized-il";
    public const string NotComparedStatus = "not-compared";

    public static bool IsManaged(byte[] bytes)
    {
        using var pe = new PEReader(new MemoryStream(bytes, writable: false));
        try { return pe.HasMetadata; }
        catch (BadImageFormatException) { return false; }
    }

    // Also one that isn't public: what its methods do is compared as well.
    public static bool HasType(byte[] bytes, string typePattern)
    {
        using var pe = new PEReader(new MemoryStream(bytes, writable: false));
        var (reader, names) = PeMetadata.OpenMetadata(pe, "A comparison needs a managed assembly.");
        return reader.TypeDefinitions.Any(type => PeMetadata.MatchesType(names.Type(type), typePattern));
    }

    public static DiffReport CompareAssemblies(string oldPath, string newPath, string typePattern = "*")
    {
        var fullOld = Path.GetFullPath(oldPath);
        var fullNew = Path.GetFullPath(newPath);
        var oldBytes = File.ReadAllBytes(fullOld);
        var newBytes = File.ReadAllBytes(fullNew);
        if (!HasType(oldBytes, typePattern) && !HasType(newBytes, typePattern)) throw InspectionException.NoTypeMatches("type", typePattern);
        var oldTime = File.GetLastWriteTimeUtc(fullOld).ToString("O");
        var newTime = File.GetLastWriteTimeUtc(fullNew).ToString("O");
        var comparison = CompareAssemblyPair(
            new(oldBytes, fullOld, oldTime),
            new(newBytes, fullNew, newTime),
            typePattern);
        return new(
            "assembly",
            comparison.Before,
            comparison.After,
            MethodBodyStatus(comparison.Before, comparison.After),
            [comparison.Result],
            Notes: [.. BuildNotes(comparison.Before, comparison.After), .. comparison.Notes]);
    }

    public static DiffAssemblyComparison CompareAssemblyPair(
        DiffAssemblyInput before,
        DiffAssemblyInput after,
        string typePattern = "*")
    {
        var oldSha = Convert.ToHexStringLower(SHA256.HashData(before.Bytes));
        var newSha = Convert.ToHexStringLower(SHA256.HashData(after.Bytes));
        var identical = string.Equals(oldSha, newSha, StringComparison.Ordinal);
        var oldReport = ReadAssembly(before.Bytes, before.SourcePath, typePattern);
        var newReport = identical ? oldReport : ReadAssembly(after.Bytes, after.SourcePath, typePattern);
        var oldDebug = IsDebugBuild(before.Bytes);
        var newDebug = IsDebugBuild(after.Bytes);

        var beforeSide = new DiffSide(
            before.SourcePath,
            "assembly",
            oldReport.Identity.Name,
            oldReport.Identity.Version,
            oldReport.InformationalVersion,
            oldReport.TargetFramework,
            oldReport.ModuleVersionId,
            before.TimestampUtc,
            oldSha,
            oldReport.IsReferenceAssembly,
            oldDebug);
        var afterSide = new DiffSide(
            after.SourcePath,
            "assembly",
            newReport.Identity.Name,
            newReport.Identity.Version,
            newReport.InformationalVersion,
            newReport.TargetFramework,
            newReport.ModuleVersionId,
            after.TimestampUtc,
            newSha,
            newReport.IsReferenceAssembly,
            newDebug);

        if (identical)
        {
            return new(
                beforeSide,
                afterSide,
                new(newReport.Identity.Name, true, [], [], [], []));
        }

        var oldPkgAsm = new PackageAssembly(before.SourcePath, oldReport.Identity, oldReport.TargetFramework,
            oldReport.InformationalVersion, oldReport.IsReferenceAssembly, oldReport.Types) { Forwards = oldReport.Forwards };
        var newPkgAsm = new PackageAssembly(after.SourcePath, newReport.Identity, newReport.TargetFramework,
            newReport.InformationalVersion, newReport.IsReferenceAssembly, newReport.Types) { Forwards = newReport.Forwards };
        var isReference = beforeSide.IsReferenceAssembly == true || afterSide.IsReferenceAssembly == true;
        var apiChanges = ApiComparison.Compare([oldPkgAsm], [newPkgAsm]);
        var effectChanges = isReference ? [] : CompareEffects(before.Bytes, before.SourcePath, after.Bytes, after.SourcePath, typePattern);
        var shapeChanges = isReference ? [] : CompareShapes(before.Bytes, before.SourcePath, after.Bytes, after.SourcePath, typePattern);
        // A layer is about namespaces, so it says nothing about the types that were asked for.
        var layerChanges = isReference || typePattern != "*" ? [] : CompareLayers(before.Bytes, before.SourcePath, after.Bytes, after.SourcePath);

        var methods = CompareMethods(before.Bytes, after.Bytes, typePattern, MethodBodyStatus(beforeSide, afterSide) == NormalizedIlStatus);
        return new(
            beforeSide,
            afterSide,
            new(newReport.Identity.Name, false, apiChanges, effectChanges, shapeChanges, layerChanges, methods.Added, methods.Removed, methods.Changed,
                CompareAttributes(before.Bytes, after.Bytes, typePattern),
                // A struct that is new or gone has a line of its own already.
                [.. CompareTexts(HiddenDeclarations(before.Bytes, typePattern), HiddenDeclarations(after.Bytes, typePattern)).Where(static c => c is not { Kind: "struct", Change: not "changed" })],
                typePattern == "*" ? CompareResources(before.Bytes, after.Bytes) : []),
            methods.Notes);
    }

    // Debug and Release write other IL for the same source, nine methods in ten, and a reference assembly has no bodies.
    // A list of changed methods would then name nearly all of them.
    public static string MethodBodyStatus(DiffSide before, DiffSide after)
        => before.IsDebugBuild != after.IsDebugBuild || before.IsReferenceAssembly == true || after.IsReferenceAssembly == true ? NotComparedStatus : NormalizedIlStatus;

    public static Ward.EquatableArray<string> BuildNotes(DiffSide before, DiffSide after)
    {
        var notes = ImmutableArray.CreateBuilder<string>();
        if (before.IsDebugBuild.HasValue && after.IsDebugBuild.HasValue && before.IsDebugBuild != after.IsDebugBuild)
        {
            var left = before.IsDebugBuild.Value ? "Debug" : "Release";
            var right = after.IsDebugBuild.Value ? "Debug" : "Release";
            notes.Add($"Debug vs Release ({left} vs {right}): the compiler writes other IL for the same source, so changed method bodies are not listed.");
        }
        if (before.IsReferenceAssembly == true || after.IsReferenceAssembly == true)
            notes.Add("A reference assembly has no method bodies, so changed method bodies, effects, shapes and layers are not compared.");
        return notes.ToImmutable();
    }

    private static (ImmutableArray<string> Added, ImmutableArray<string> Removed, ImmutableArray<string> Changed, ImmutableArray<string> Notes) CompareMethods(
        byte[] oldBytes,
        byte[] newBytes,
        string typePattern,
        bool compareBodies)
    {
        var before = MethodBodyReader.Read(oldBytes, typePattern);
        var after = MethodBodyReader.Read(newBytes, typePattern);
        (MethodBody Old, MethodBody New)[] differing = compareBodies
            ? [.. after.Values.Where(m => before.TryGetValue(m.Signature, out var old) && old.Text != m.Text).Select(m => (before[m.Signature], m))]
            : [];
        var otherwiseCompiled = differing.Count(static pair => !pair.Old.IsComparableTo(pair.New));
        var generated = differing.Count(static pair => pair.New.InGeneratedType && pair.Old.IsComparableTo(pair.New));
        var notes = ImmutableArray.CreateBuilder<string>();
        if (otherwiseCompiled > 0)
            notes.Add($"Not compared: {otherwiseCompiled} async method(s) that one build compiles to state machines and the other with runtime-async.");
        if (generated > 0)
            notes.Add($"Not listed: {generated} changed method(s) in types that a source generator wrote.");
        return (Missing(after, before), Missing(before, after),
            [.. differing.Where(static pair => !(pair.Old.IsGenerated && pair.New.IsGenerated) && !pair.New.InGeneratedType && pair.Old.IsComparableTo(pair.New))
                .Select(static pair => pair.New.Signature).Order(StringComparer.Ordinal)],
            notes.ToImmutable());

        static ImmutableArray<string> Missing(Dictionary<string, MethodBody> these, Dictionary<string, MethodBody> others)
            => [.. these.Values.Where(m => m is { IsGenerated: false, InGeneratedType: false } && !others.ContainsKey(m.Signature)).Select(static m => m.Signature).Order(StringComparer.Ordinal)];
    }

    // Only for what both builds have: a new method and a method that is gone are listed as such.
    private static Ward.EquatableArray<DiffItemChange> CompareAttributes(byte[] oldBytes, byte[] newBytes, string typePattern)
    {
        var before = AttributeReader.Read(oldBytes, typePattern);
        var after = AttributeReader.Read(newBytes, typePattern);
        var changes = ImmutableArray.CreateBuilder<DiffItemChange>();
        foreach (var target in after.Keys.Where(before.ContainsKey).OrderBy(static t => t.Name, StringComparer.Ordinal).ThenBy(static t => t.Kind, StringComparer.Ordinal))
        {
            foreach (var type in before[target].Concat(after[target]).Select(static a => a.Type).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
            {
                var gone = Texts(before[target], type);
                var added = Texts(after[target], type);
                foreach (var same in gone.Where(added.Remove).ToArray()) gone.Remove(same);
                if (gone is [var then] && added is [var now])
                {
                    changes.Add(new(target.Kind, "changed", target.Name, then, now));
                    continue;
                }
                changes.AddRange(gone.Select(text => new DiffItemChange(target.Kind, "removed", target.Name, Before: text)));
                changes.AddRange(added.Select(text => new DiffItemChange(target.Kind, "added", target.Name, After: text)));
            }
        }
        return changes.ToImmutable();

        static List<string> Texts(ImmutableArray<AttributeText> attributes, string type) => [.. attributes.Where(a => a.Type == type).Select(static a => a.Text)];
    }

    private static ImmutableArray<DiffItemChange> CompareTexts((string Kind, string Name, string Text)[] before, (string Kind, string Name, string Text)[] after)
    {
        var (old, current) = (ByName(before), ByName(after));
        return
        [
            .. old.Keys.Union(current.Keys).OrderBy(static key => key.Name, StringComparer.Ordinal).ThenBy(static key => key.Kind, StringComparer.Ordinal)
                .Select(key => (Key: key, Then: old.GetValueOrDefault(key), Now: current.GetValueOrDefault(key)))
                .Where(static item => item.Then != item.Now)
                .Select(static item => new DiffItemChange(item.Key.Kind, item.Then is null ? "added" : item.Now is null ? "removed" : "changed", item.Key.Name, item.Then, item.Now))
        ];

        // Two files can each have a file-local type of the same name, and their order says nothing.
        static Dictionary<(string Kind, string Name), string> ByName((string Kind, string Name, string Text)[] items)
            => items.GroupBy(static item => (item.Kind, item.Name), static item => item.Text)
                .ToDictionary(static same => same.Key, static same => string.Join("; ", same.Order(StringComparer.Ordinal)));
    }

    // What stands in no body and counts when the program runs. Base class and interfaces decide which code runs. A constant
    // is copied into the methods that use it, and whoever parses an enum reads it here. The API has a line for each of
    // these that is public, but it doesn't say in which order a struct has its fields, and that is what a native call sees.
    private static (string Kind, string Name, string Text)[] HiddenDeclarations(byte[] bytes, string typePattern)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        using var pe = new PEReader(stream);
        var (reader, names) = PeMetadata.OpenMetadata(pe, "A type comparison needs a managed assembly.");
        var signatures = new CallGraphBuilder.SignatureProvider(names);
        var stateMachines = MetadataOwners.StateMachineOwners(reader, names);
        TypeDefinitionHandle[] written =
        [
            .. reader.TypeDefinitions.Where(type => PeMetadata.MatchesType(names.Type(type), typePattern)
                && MetadataOwners.IsWritten(reader, names, type, stateMachines) && !MetadataOwners.IsFromSourceGenerator(reader, names, type))
        ];
        return
        [
            .. written.Where(type => !MetadataOwners.IsVisible(reader, type)).Select(type => ("type", Name(type), Bases(reader.GetTypeDefinition(type)))),
            .. written.SelectMany(type => reader.GetTypeDefinition(type).GetFields().Select(reader.GetFieldDefinition)
                .Where(field => field.Attributes.HasFlag(FieldAttributes.Literal) && !(MetadataOwners.IsVisible(reader, type) && IsVisible(field)))
                .Select(field => ("constant", $"{Name(type)}.{reader.GetString(field.Name)}", ApiSurface.Constant(reader, field.GetDefaultValue()) ?? ""))),
            .. written.Select(type => (Handle: type, Definition: reader.GetTypeDefinition(type)))
                .Where(type => (type.Definition.Attributes & TypeAttributes.LayoutMask) == TypeAttributes.SequentialLayout)
                .Select(type => ("struct", Name(type.Handle), Fields(type.Definition)))
        ];

        static bool IsVisible(FieldDefinition field)
            => (field.Attributes & FieldAttributes.FieldAccessMask) is FieldAttributes.Public or FieldAttributes.Family or FieldAttributes.FamORAssem;

        string Bases(TypeDefinition type)
        {
            var interfaces = type.GetInterfaceImplementations().Select(i => Name(reader.GetInterfaceImplementation(i).Interface)).Order(StringComparer.Ordinal);
            return string.Join(", ", type.BaseType.IsNil ? interfaces : interfaces.Prepend(Name(type.BaseType)));
        }

        string Fields(TypeDefinition type)
            => string.Join(", ", type.GetFields().Select(reader.GetFieldDefinition).Where(static field => !field.Attributes.HasFlag(FieldAttributes.Static))
                .Select(field => $"{EffectMethod.WithoutFileHash(field.DecodeSignature(signatures, null))} {reader.GetString(field.Name)}"));

        string Name(EntityHandle type) => EffectMethod.WithoutFileHash(type.Kind == HandleKind.TypeSpecification
            ? signatures.GetTypeFromSpecification(reader, null, (TypeSpecificationHandle)type, 0)
            : names.Type(type));
    }

    // A .resources file is a list of its own: the texts of a .resx, and in App.g.resources the XAML of each window. When
    // both builds have it, its entries are compared.
    private static ImmutableArray<DiffItemChange> CompareResources(byte[] oldBytes, byte[] newBytes)
    {
        var (before, after) = (Resources(oldBytes), Resources(newBytes));
        var pairs = before.Keys.Union(after.Keys).Select(name => (Name: name, Then: before.GetValueOrDefault(name), Now: after.GetValueOrDefault(name)))
            .Where(static file => file.Then is null || file.Now is null || !file.Then.AsSpan().SequenceEqual(file.Now))
            .Select(static file => file is { Then: { } then, Now: { } now } && Entries(file.Name, then) is { } old && Entries(file.Name, now) is { } current ? (old, current) : (Whole(file.Name, file.Then), Whole(file.Name, file.Now)))
            .ToArray();
        return CompareTexts([.. pairs.SelectMany(static pair => pair.Item1)], [.. pairs.SelectMany(static pair => pair.Item2)]);

        static (string Kind, string Name, string Text)[] Whole(string name, byte[]? content) => content is null ? [] : [("resource", name, Describe(content))];
    }

    private static string Describe(byte[] content) => $"{content.Length} bytes, sha256:{Convert.ToHexStringLower(SHA256.HashData(content))[..12]}";

    private static (string Kind, string Name, string Text)[]? Entries(string name, byte[] content)
    {
        if (!name.EndsWith(".resources", StringComparison.Ordinal)) return null;
        try
        {
            using var reader = new ResourceReader(new MemoryStream(content, writable: false));
            var entries = new List<(string, string, string)>();
            // foreach would unpack each value on the way, and an image needs a reader of another assembly for that.
            var entry = reader.GetEnumerator();
            using var disposable = entry as IDisposable;
            while (entry.MoveNext())
            {
                reader.GetResourceData((string)entry.Key, out var type, out var data);
                entries.Add(("resource", $"{name}/{entry.Key}", type == "ResourceTypeCode.String" && data.Length <= 500 ? Text(data) : Describe(data)));
            }
            return [.. entries];
        }
        // Images in a WinForms .resx ask for a reader of another assembly.
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or BadImageFormatException or FormatException or IOException or InvalidOperationException)
        {
            return null;
        }

        static string Text(byte[] data)
        {
            using var reader = new BinaryReader(new MemoryStream(data, writable: false));
            return $"\"{reader.ReadString().Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal)}\"";
        }
    }

    // The files inside the assembly: texts, templates, a list as JSON.
    private static Dictionary<string, byte[]> Resources(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        using var pe = new PEReader(stream);
        var reader = pe.GetMetadataReader();
        return reader.ManifestResources.Select(reader.GetManifestResource).Where(static resource => resource.Implementation.IsNil)
            .ToDictionary(resource => reader.GetString(resource.Name), Content, StringComparer.Ordinal);

        byte[] Content(ManifestResource resource)
        {
            var content = pe.GetSectionData(pe.PEHeaders.CorHeader!.ResourcesDirectory.RelativeVirtualAddress + (int)resource.Offset).GetReader();
            return content.ReadBytes(content.ReadInt32());
        }
    }

    private static AssemblyReport ReadAssembly(byte[] bytes, string sourcePath, string typePattern)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        return AssemblyInspector.Read(stream, sourcePath, typePattern);
    }

    private static bool IsDebugBuild(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        using var pe = new PEReader(stream);
        if (!pe.HasMetadata) return false;
        var reader = pe.GetMetadataReader();
        if (!reader.IsAssembly) return false;
        var names = new MetadataNames(reader);
        foreach (var handle in reader.GetAssemblyDefinition().GetCustomAttributes())
        {
            var attribute = reader.GetCustomAttribute(handle);
            if (names.Method(attribute.Constructor).Type != "System.Diagnostics.DebuggableAttribute") continue;
            var blob = reader.GetBlobReader(attribute.Value);
            if (blob.Length < 4 || blob.ReadUInt16() != 1) return false;
            var modes = (DebuggableAttribute.DebuggingModes)blob.ReadInt32();
            return (modes & DebuggableAttribute.DebuggingModes.DisableOptimizations) != 0;
        }
        return false;
    }

    private static Ward.EquatableArray<DiffEffectChange> CompareEffects(
        byte[] oldBytes,
        string oldPath,
        byte[] newBytes,
        string newPath,
        string typePattern)
    {
        using var oldStream = new MemoryStream(oldBytes, writable: false);
        using var newStream = new MemoryStream(newBytes, writable: false);
        var oldEffects = EffectsInspector.Read([(oldStream, oldPath)], new());
        var newEffects = EffectsInspector.Read([(newStream, newPath)], new());
        var beforeMap = IndexEffects(oldEffects.Methods);
        var afterMap = IndexEffects(newEffects.Methods);
        // A serializer context has a method for each type it knows, and nobody wrote them.
        var generated = GeneratedTypes(oldBytes).Concat(GeneratedTypes(newBytes)).ToHashSet(StringComparer.Ordinal);

        var changes = ImmutableArray.CreateBuilder<DiffEffectChange>();
        foreach (var key in beforeMap.Keys.Union(afterMap.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            var hasBefore = beforeMap.TryGetValue(key, out var before);
            var hasAfter = afterMap.TryGetValue(key, out var after);
            var (oldCats, newCats) = (before.Categories ?? [], after.Categories ?? []);
            var gained = newCats.Except(oldCats, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToImmutableArray();
            var lost = oldCats.Except(newCats, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToImmutableArray();
            var sample = hasAfter ? after.Method : before.Method;
            if ((gained.IsEmpty && lost.IsEmpty) || generated.Contains(sample.Type) || !PeMetadata.MatchesType(sample.Type, typePattern)) continue;
            var change = !hasBefore ? "added" : !hasAfter ? "removed" : "changed";
            changes.Add(new(sample.Assembly, EffectMethod.WithoutFileHash(sample.Type), sample.Method, EffectMethod.WithoutFileHash(sample.Signature), change, gained, lost));
        }

        return changes.ToImmutable();
    }

    private static string[] GeneratedTypes(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        using var pe = new PEReader(stream);
        var (reader, names) = PeMetadata.OpenMetadata(pe, "An effect comparison needs a managed assembly.");
        return [.. reader.TypeDefinitions.Where(type => MetadataOwners.IsFromSourceGenerator(reader, names, type)).Select(type => names.Type(type))];
    }

    // Two files can each have a `file class` of the same name; their methods count together.
    private static Dictionary<string, (MethodEffectSummary Method, HashSet<string> Categories)> IndexEffects(IReadOnlyList<MethodEffectSummary> methods)
        => methods.GroupBy(static method => EffectMethod.WithoutFileHash($"{method.Assembly}|{method.Signature}"), StringComparer.Ordinal)
            .ToDictionary(static same => same.Key,
                static same => (same.First(), same.SelectMany(static method => method.DirectCategories.Concat(method.TransitiveCategories)).ToHashSet(StringComparer.Ordinal)), StringComparer.Ordinal);

    private static Ward.EquatableArray<DiffItemChange> CompareShapes(
        byte[] oldBytes,
        string oldPath,
        byte[] newBytes,
        string newPath,
        string typePattern)
    {
        using var oldStream = new MemoryStream(oldBytes, writable: false);
        using var newStream = new MemoryStream(newBytes, writable: false);
        var before = ShapesInspector.Read([(oldStream, oldPath)], typeFilter: typePattern);
        var after = ShapesInspector.Read([(newStream, newPath)], typeFilter: typePattern);

        var changes = ImmutableArray.CreateBuilder<DiffItemChange>();
        DiffSets(changes, "unreachable",
            before.UnreachableMethods.Select(static m => m.Signature),
            after.UnreachableMethods.Select(static m => m.Signature));
        DiffSets(changes, "captive-dependency",
            before.CaptiveDependencies.Select(static c => $"{c.SingletonImplementation} -> {c.CapturedService} ({c.CapturedLifetime})"),
            after.CaptiveDependencies.Select(static c => $"{c.SingletonImplementation} -> {c.CapturedService} ({c.CapturedLifetime})"));
        DiffSets(changes, "ctor-cycle",
            before.ConstructorCycles.Select(static c => $"{c.Scope}: {string.Join(" <-> ", c.Nodes)}"),
            after.ConstructorCycles.Select(static c => $"{c.Scope}: {string.Join(" <-> ", c.Nodes)}"));
        DiffSets(changes, "decorator",
            before.Decorators.Select(static d => $"{d.Type} : {d.ServiceType} ({d.Kind})"),
            after.Decorators.Select(static d => $"{d.Type} : {d.ServiceType} ({d.Kind})"));
        DiffSets(changes, "gate",
            before.Gates.Select(static g => $"{g.Caller} -> {g.GateType}.{g.GateMethod} [{g.Key}]"),
            after.Gates.Select(static g => $"{g.Caller} -> {g.GateType}.{g.GateMethod} [{g.Key}]"));
        return changes.ToImmutable();
    }

    private static Ward.EquatableArray<DiffItemChange> CompareLayers(
        byte[] oldBytes,
        string oldPath,
        byte[] newBytes,
        string newPath)
    {
        using var oldStream = new MemoryStream(oldBytes, writable: false);
        using var newStream = new MemoryStream(newBytes, writable: false);
        var before = LayersInspector.Read([(oldStream, oldPath)]);
        var after = LayersInspector.Read([(newStream, newPath)]);

        var changes = ImmutableArray.CreateBuilder<DiffItemChange>();
        DiffSets(changes, "namespace-dependency",
            before.NamespaceDependencies.Select(static d => $"{d.SourceNamespace} => {d.TargetNamespace}"),
            after.NamespaceDependencies.Select(static d => $"{d.SourceNamespace} => {d.TargetNamespace}"));
        DiffSets(changes, "cycle",
            before.Cycles.Select(static c => $"{c.Scope}: {string.Join(" <-> ", c.Nodes)}"),
            after.Cycles.Select(static c => $"{c.Scope}: {string.Join(" <-> ", c.Nodes)}"));
        return changes.ToImmutable();
    }

    private static void DiffSets(
        ImmutableArray<DiffItemChange>.Builder changes,
        string kind,
        IEnumerable<string> before,
        IEnumerable<string> after)
    {
        var oldSet = new HashSet<string>(before.Select(EffectMethod.WithoutFileHash), StringComparer.Ordinal);
        var newSet = new HashSet<string>(after.Select(EffectMethod.WithoutFileHash), StringComparer.Ordinal);
        foreach (var removed in oldSet.Except(newSet, StringComparer.Ordinal).Order(StringComparer.Ordinal))
            changes.Add(new(kind, "removed", removed));
        foreach (var added in newSet.Except(oldSet, StringComparer.Ordinal).Order(StringComparer.Ordinal))
            changes.Add(new(kind, "added", added));
    }
}
