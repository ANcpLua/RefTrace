using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using RefTrace.Core;

namespace RefTrace.Metadata;

public sealed record ConditionalAttributeType(
    string Namespace,
    string FullName,
    string SimpleName,
    string ShortName,
    IReadOnlyList<string> Conditions);

public sealed record PackageAssemblyMetadata(
    string AssemblyName,
    IReadOnlyList<ConditionalAttributeType> ConditionalAttributes);

public sealed record AssemblyUsageInfo(
    string SourcePath,
    string AssemblyName,
    IReadOnlySet<string> ReferencedAssemblies,
    IReadOnlySet<string> ModuleInitializerTypes,
    IReadOnlyList<ReflectionFinding> DynamicLoadingFindings);

// Reads compiled project assemblies and package assemblies via System.Reflection.Metadata without loading them.
public static class AssemblyUsageInspector
{
    public static AssemblyUsageInfo ReadAssembly(string path)
    {
        var fullPath = Path.GetFullPath(path);
        using var stream = File.OpenRead(fullPath);
        return ReadAssembly(stream, fullPath);
    }

    public static AssemblyUsageInfo ReadAssembly(Stream stream, string sourcePath)
    {
        using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
        if (!pe.HasMetadata)
            throw new InspectionException("unsupported-artifact", $"Expected a managed assembly with metadata: {sourcePath}");
        var reader = pe.GetMetadataReader();
        if (!reader.IsAssembly)
            throw new InspectionException("unsupported-artifact", $"Expected an assembly manifest: {sourcePath}");

        var names = new MetadataNames(reader);
        HashSet<string> referenced = [with(StringComparer.OrdinalIgnoreCase)];

        foreach (var handle in reader.AssemblyReferences)
        {
            var reference = reader.GetAssemblyReference(handle);
            referenced.Add(reader.GetString(reference.Name));
        }

        // Assembly- and module-level custom attributes and TypeForwardedTo forwarders can reference assemblies
        // outside type bodies.
        foreach (var handle in reader.GetAssemblyDefinition().GetCustomAttributes())
        {
            var ctor = names.Method(reader.GetCustomAttribute(handle).Constructor);
            if (!string.Equals(ctor.Assembly, names.AssemblyName, StringComparison.OrdinalIgnoreCase))
                referenced.Add(ctor.Assembly);
        }
        foreach (var handle in reader.GetModuleDefinition().GetCustomAttributes())
        {
            var ctor = names.Method(reader.GetCustomAttribute(handle).Constructor);
            if (!string.Equals(ctor.Assembly, names.AssemblyName, StringComparison.OrdinalIgnoreCase))
                referenced.Add(ctor.Assembly);
        }
        foreach (var handle in reader.ExportedTypes)
        {
            var exported = reader.GetExportedType(handle);
            if (exported.Implementation.Kind == HandleKind.AssemblyReference)
                referenced.Add(reader.GetString(reader.GetAssemblyReference((AssemblyReferenceHandle)exported.Implementation).Name));
        }

        HashSet<string> moduleInitializers = [with(StringComparer.Ordinal)];
        foreach (var typeHandle in reader.TypeDefinitions)
        {
            var typeDef = reader.GetTypeDefinition(typeHandle);
            foreach (var methodHandle in typeDef.GetMethods())
            {
                var method = reader.GetMethodDefinition(methodHandle);
                foreach (var attributeHandle in method.GetCustomAttributes())
                {
                    if (names.Method(reader.GetCustomAttribute(attributeHandle).Constructor).Type
                        == "System.Runtime.CompilerServices.ModuleInitializerAttribute")
                    {
                        moduleInitializers.Add(names.Type(typeHandle));
                        break;
                    }
                }
            }
        }

        // Rewind to scan for dynamic loading / reflection calls so reports can surface honest caveats.
        stream.Position = 0;
        var reflection = ReflectionInspector.Read(stream, sourcePath);
        var dynamicLoading = reflection.Findings
            .Where(finding => finding.Category is "dynamic-loading" or "reflection")
            .ToArray();

        return new(sourcePath, names.AssemblyName, referenced, moduleInitializers, dynamicLoading);
    }

    // Reads a NuGet package's compile assembly to obtain its PE assembly name and any public attribute types
    // annotated with [System.Diagnostics.ConditionalAttribute] (which the compiler strips from IL when the
    // condition symbol is undefined, leaving 0 AssemblyRef and 0 CustomAttribute in consuming assemblies).
    public static PackageAssemblyMetadata? TryReadPackageAssembly(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            using var stream = File.OpenRead(path);
            using var pe = new PEReader(stream);
            if (!pe.HasMetadata) return null;
            var reader = pe.GetMetadataReader();
            if (!reader.IsAssembly) return null;
            var names = new MetadataNames(reader);
            var conditional = ReadConditionalAttributes(reader, names);
            return new(names.AssemblyName, conditional);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or BadImageFormatException)
        {
            return null;
        }
    }

    public static PackageAssemblyMetadata ReadPackageAssembly(Stream stream)
    {
        using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
        if (!pe.HasMetadata)
            throw new InspectionException("unsupported-artifact", "Expected a managed package assembly with metadata.");
        var reader = pe.GetMetadataReader();
        if (!reader.IsAssembly)
            throw new InspectionException("unsupported-artifact", "Expected an assembly manifest.");
        var names = new MetadataNames(reader);
        return new(names.AssemblyName, ReadConditionalAttributes(reader, names));
    }

    private static IReadOnlyList<ConditionalAttributeType> ReadConditionalAttributes(MetadataReader reader, MetadataNames names)
    {
        // Map every TypeDefinition in this assembly so we can walk intra-assembly base chains (e.g. CustomAttr : BaseAttr : System.Attribute).
        var typesByHandle = new Dictionary<TypeDefinitionHandle, TypeDefinition>();
        foreach (var handle in reader.TypeDefinitions)
            typesByHandle[handle] = reader.GetTypeDefinition(handle);

        var isAttributeCache = new Dictionary<TypeDefinitionHandle, bool>();
        var conditionsCache = new Dictionary<TypeDefinitionHandle, IReadOnlyList<string>>();

        bool DerivesFromAttribute(TypeDefinitionHandle handle, int depth)
        {
            if (depth > 32) return false;
            if (isAttributeCache.TryGetValue(handle, out var cached)) return cached;
            var def = typesByHandle[handle];
            var result = false;
            if (!def.BaseType.IsNil)
            {
                result = def.BaseType.Kind switch
                {
                    HandleKind.TypeReference => names.Type(def.BaseType) == "System.Attribute",
                    HandleKind.TypeDefinition => DerivesFromAttribute((TypeDefinitionHandle)def.BaseType, depth + 1),
                    _ => false
                };
            }
            isAttributeCache[handle] = result;
            return result;
        }

        IReadOnlyList<string> ConditionsOf(TypeDefinitionHandle handle, int depth)
        {
            if (depth > 32) return [];
            if (conditionsCache.TryGetValue(handle, out var cached)) return cached;
            var def = typesByHandle[handle];
            List<string> conditions = [];
            foreach (var attrHandle in def.GetCustomAttributes())
            {
                var attr = reader.GetCustomAttribute(attrHandle);
                if (names.Method(attr.Constructor).Type != "System.Diagnostics.ConditionalAttribute") continue;
                try
                {
                    var blob = reader.GetBlobReader(attr.Value);
                    if (blob.Length >= 2 && blob.ReadUInt16() == 1 && blob.ReadSerializedString() is { Length: > 0 } symbol)
                        conditions.Add(symbol);
                }
                catch (BadImageFormatException) { }
            }
            if (def.BaseType.Kind == HandleKind.TypeDefinition)
                conditions.AddRange(ConditionsOf((TypeDefinitionHandle)def.BaseType, depth + 1));
            var unique = conditions.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            conditionsCache[handle] = unique;
            return unique;
        }

        bool IsPubliclyAccessible(TypeDefinitionHandle handle)
        {
            var current = handle;
            while (!current.IsNil)
            {
                var def = typesByHandle[current];
                var visibility = def.Attributes & TypeAttributes.VisibilityMask;
                var declaring = def.GetDeclaringType();
                if (declaring.IsNil)
                    return visibility == TypeAttributes.Public;
                if (visibility != TypeAttributes.NestedPublic)
                    return false;
                current = declaring;
            }
            return false;
        }

        List<ConditionalAttributeType> found = [];
        foreach (var handle in reader.TypeDefinitions)
        {
            var def = typesByHandle[handle];
            if ((def.Attributes & TypeAttributes.Abstract) != 0) continue;
            if (!IsPubliclyAccessible(handle)) continue;
            if (!DerivesFromAttribute(handle, 0)) continue;
            var conditions = ConditionsOf(handle, 0);
            if (conditions.Count == 0) continue;

            var fullName = names.Type(handle);
            var ns = MetadataNames.NamespaceOf(fullName);
            var rawName = reader.GetString(def.Name);
            // Strip generic arity suffix (`1) for C# source matching.
            var tick = rawName.IndexOf('`');
            var simpleName = tick >= 0 ? rawName[..tick] : rawName;
            var shortName = simpleName.EndsWith("Attribute", StringComparison.Ordinal) && simpleName.Length > "Attribute".Length
                ? simpleName[..^"Attribute".Length]
                : simpleName;
            found.Add(new(ns, fullName, simpleName, shortName, conditions));
        }
        return found.OrderBy(item => item.FullName, StringComparer.Ordinal).ToArray();
    }
}
