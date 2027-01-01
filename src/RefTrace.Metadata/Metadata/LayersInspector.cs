using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using RefTrace.Core;

namespace RefTrace.Metadata;

public static class LayersInspector
{
    private static readonly HashSet<string> ImplicitBaseTypes = new(StringComparer.Ordinal)
    {
        "System.Object",
        "System.ValueType",
        "System.Enum",
        "System.Delegate",
        "System.MulticastDelegate"
    };

    internal static readonly HashSet<string> CompilerAttributes = new(StringComparer.Ordinal)
    {
        "Microsoft.CodeAnalysis.EmbeddedAttribute",
        "System.Diagnostics.DebuggerBrowsableAttribute",
        "System.Diagnostics.DebuggerDisplayAttribute",
        "System.Diagnostics.DebuggerHiddenAttribute",
        "System.Diagnostics.DebuggerNonUserCodeAttribute",
        "System.Diagnostics.DebuggerStepThroughAttribute",
        "System.ParamArrayAttribute",
        "System.Runtime.CompilerServices.AsyncIteratorStateMachineAttribute",
        "System.Runtime.CompilerServices.AsyncStateMachineAttribute",
        "System.Runtime.CompilerServices.CompilerFeatureRequiredAttribute",
        "System.Runtime.CompilerServices.CompilerGeneratedAttribute",
        "System.Runtime.CompilerServices.DynamicAttribute",
        "System.Runtime.CompilerServices.ExtensionAttribute",
        "System.Runtime.CompilerServices.IsByRefLikeAttribute",
        "System.Runtime.CompilerServices.IsReadOnlyAttribute",
        "System.Runtime.CompilerServices.IteratorStateMachineAttribute",
        "System.Runtime.CompilerServices.MemorySafetyRulesAttribute",
        "System.Runtime.CompilerServices.NativeIntegerAttribute",
        "System.Runtime.CompilerServices.NullableAttribute",
        "System.Runtime.CompilerServices.NullableContextAttribute",
        "System.Runtime.CompilerServices.RefSafetyRulesAttribute",
        "System.Runtime.CompilerServices.RequiredMemberAttribute",
        "System.Runtime.CompilerServices.RuntimeAsyncMethodGenerationAttribute",
        "System.Runtime.CompilerServices.RuntimeCompatibilityAttribute",
        "System.Runtime.CompilerServices.ScopedRefAttribute",
        "System.Runtime.CompilerServices.TupleElementNamesAttribute"
    };

    public static LayerRule ParseRule(string pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
            throw new InspectionException("invalid-argument", "Layer rule cannot be empty. Use 'From=>To'.");
        var separator = pattern.IndexOf("=>", StringComparison.Ordinal);
        if (separator <= 0 || separator + 2 >= pattern.Length || pattern.IndexOf("=>", separator + 2, StringComparison.Ordinal) >= 0)
            throw new InspectionException("invalid-argument", $"Invalid layer rule '{pattern}'. Use 'From=>To', for example 'MyApp.Domain.*=>MyApp.Infrastructure.*'.");
        var from = pattern[..separator].Trim();
        var to = pattern[(separator + 2)..].Trim();
        if (from.Length == 0 || to.Length == 0)
            throw new InspectionException("invalid-argument", $"Invalid layer rule '{pattern}'. Both sides of '=>' must be non-empty.");
        return new(pattern.Trim(), from, to);
    }

    public static LayersReport Read(
        IReadOnlyList<string> paths,
        IReadOnlyList<string>? forbidRules = null,
        bool failOnCycles = false,
        bool includeTypeCycles = false,
        string? namespaceFilter = null)
    {
        if (paths.Count == 0)
            throw new InspectionException("invalid-argument", "Specify at least one managed DLL or EXE.");
        var rules = ParseRules(forbidRules);
        var opened = new List<(FileStream Stream, string Path)>(paths.Count);
        try
        {
            foreach (var path in paths)
            {
                var fullPath = Path.GetFullPath(path);
                opened.Add((PeMetadata.Open(fullPath), fullPath));
                PeMetadata.RequireCode(opened[^1].Stream, fullPath);
            }
            return ReadCore(opened.Select(item => ((Stream)item.Stream, item.Path)).ToArray(), rules, failOnCycles, includeTypeCycles, namespaceFilter);
        }
        finally
        {
            foreach (var item in opened) item.Stream.Dispose();
        }
    }

    public static LayersReport Read(
        IReadOnlyList<(Stream Stream, string SourcePath)> inputs,
        IReadOnlyList<string>? forbidRules = null,
        bool failOnCycles = false,
        bool includeTypeCycles = false,
        string? namespaceFilter = null)
    {
        if (inputs.Count == 0)
            throw new InspectionException("invalid-argument", "Specify at least one managed DLL or EXE.");
        return ReadCore(inputs, ParseRules(forbidRules), failOnCycles, includeTypeCycles, namespaceFilter);
    }

    private static IReadOnlyList<LayerRule> ParseRules(IReadOnlyList<string>? forbidRules)
        => forbidRules is null ? [] : forbidRules.Select(ParseRule).ToArray();

    private static LayersReport ReadCore(
        IReadOnlyList<(Stream Stream, string SourcePath)> inputs,
        IReadOnlyList<LayerRule> rules,
        bool failOnCycles,
        bool includeTypeCycles,
        string? namespaceFilter)
    {
        var sourcePaths = new List<string>(inputs.Count);
        var assemblies = new List<string>(inputs.Count);
        var edgeSet = new HashSet<LayerEdge>();
        var definedNamespaces = new HashSet<string>(StringComparer.Ordinal);
        var definedTypes = new HashSet<(string Assembly, string Type)>();
        var typesScanned = 0;
        var methodsScanned = 0;

        foreach (var (stream, sourcePath) in inputs)
        {
            sourcePaths.Add(sourcePath);
            using var pe = OpenPeReader(stream);
            if (!pe.HasMetadata)
                throw new InspectionException("unsupported-artifact", $"Layer inspection requires a managed PE with metadata: {sourcePath}");
            var reader = pe.GetMetadataReader();
            if (!reader.IsAssembly)
                throw new InspectionException("unsupported-artifact", $"Expected an assembly manifest: {sourcePath}");

            var names = new MetadataNames(reader);
            assemblies.Add(names.AssemblyName);
            var collector = new TypeCollector(reader, names);
            var attributeTypes = new AttributeTypeProvider(reader, names);
            var stateMachines = MetadataOwners.StateMachineOwners(reader, names);

            // Map every TypeDefinition in this assembly to its logical declared type (folding nested closures/state machines).
            var logicalTypeByName = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var typeHandle in reader.TypeDefinitions)
            {
                var rawName = names.Type(typeHandle);
                var logical = MetadataOwners.LogicalDeclaredType(reader, names, typeHandle, stateMachines);
                logicalTypeByName[rawName] = logical;
                if (logical == rawName)
                {
                    var ns = MetadataNames.NamespaceOf(logical);
                    if (MatchesNamespaceFilter(ns, namespaceFilter))
                    {
                        typesScanned++;
                        definedNamespaces.Add(ns);
                        definedTypes.Add((names.AssemblyName, logical));
                    }
                }
            }

            void Record(string sourceType, string? sourceMember, string targetAssembly, string targetType, string kind)
            {
                var sourceNs = MetadataNames.NamespaceOf(sourceType);
                if (!MatchesNamespaceFilter(sourceNs, namespaceFilter)) return;

                var resolvedTarget = targetType;
                if (targetAssembly == names.AssemblyName && logicalTypeByName.TryGetValue(targetType, out var logicalTarget))
                {
                    if (logicalTarget is null) return;
                    resolvedTarget = logicalTarget;
                }
                if (targetAssembly == names.AssemblyName && resolvedTarget == sourceType) return;
                if (resolvedTarget is "<Module>" or "<PrivateImplementationDetails>") return;
                if (kind == "inheritance" && ImplicitBaseTypes.Contains(resolvedTarget)) return;
                if (kind == "attribute" && CompilerAttributes.Contains(resolvedTarget)) return;

                var targetNs = MetadataNames.NamespaceOf(resolvedTarget);
                edgeSet.Add(new(names.AssemblyName, sourceNs, sourceType, sourceMember,
                    targetAssembly, targetNs, resolvedTarget, kind));
            }

            foreach (var typeHandle in reader.TypeDefinitions)
            {
                var rawTypeName = names.Type(typeHandle);
                var sourceType = logicalTypeByName[rawTypeName];
                if (sourceType is null) continue;
                var sourceNs = MetadataNames.NamespaceOf(sourceType);
                if (!MatchesNamespaceFilter(sourceNs, namespaceFilter)) continue;

                var isDeclaredType = sourceType == rawTypeName;
                var typeDef = reader.GetTypeDefinition(typeHandle);

                if (isDeclaredType)
                {
                    if (!typeDef.BaseType.IsNil)
                    {
                        foreach (var (asm, tgt) in collector.CollectFromHandle(typeDef.BaseType))
                            Record(sourceType, null, asm, tgt, "inheritance");
                    }

                    foreach (var ifaceHandle in typeDef.GetInterfaceImplementations())
                    {
                        var iface = reader.GetInterfaceImplementation(ifaceHandle);
                        foreach (var (asm, tgt) in collector.CollectFromHandle(iface.Interface))
                            Record(sourceType, null, asm, tgt, "interface");
                    }

                    foreach (var gpHandle in typeDef.GetGenericParameters())
                    {
                        var gp = reader.GetGenericParameter(gpHandle);
                        foreach (var constraintHandle in gp.GetConstraints())
                        {
                            var constraint = reader.GetGenericParameterConstraint(constraintHandle);
                            foreach (var (asm, tgt) in collector.CollectFromHandle(constraint.Type))
                                Record(sourceType, null, asm, tgt, "signature");
                        }
                        RecordAttributes(reader, names, collector, attributeTypes, gp.GetCustomAttributes(), sourceType, null, Record);
                    }

                    RecordAttributes(reader, names, collector, attributeTypes, typeDef.GetCustomAttributes(), sourceType, null, Record);
                }

                foreach (var fieldHandle in typeDef.GetFields())
                {
                    var field = reader.GetFieldDefinition(fieldHandle);
                    var fieldName = isDeclaredType ? reader.GetString(field.Name) : null;
                    foreach (var (asm, tgt) in collector.CollectFromField(field))
                        Record(sourceType, fieldName, asm, tgt, "field");
                    if (isDeclaredType)
                        RecordAttributes(reader, names, collector, attributeTypes, field.GetCustomAttributes(), sourceType, fieldName, Record);
                }

                if (isDeclaredType)
                {
                    foreach (var propHandle in typeDef.GetProperties())
                    {
                        var prop = reader.GetPropertyDefinition(propHandle);
                        RecordAttributes(reader, names, collector, attributeTypes, prop.GetCustomAttributes(), sourceType, reader.GetString(prop.Name), Record);
                    }
                    foreach (var eventHandle in typeDef.GetEvents())
                    {
                        var evt = reader.GetEventDefinition(eventHandle);
                        RecordAttributes(reader, names, collector, attributeTypes, evt.GetCustomAttributes(), sourceType, reader.GetString(evt.Name), Record);
                    }
                }

                foreach (var methodHandle in typeDef.GetMethods())
                {
                    var method = reader.GetMethodDefinition(methodHandle);
                    var rawMethodName = reader.GetString(method.Name);
                    var memberName = rawMethodName == "MoveNext" && stateMachines.TryGetValue(rawTypeName, out var smOwner)
                        ? smOwner.MethodName
                        : isDeclaredType ? rawMethodName : rawTypeName[(rawTypeName.LastIndexOf('+') + 1)..] + "." + rawMethodName;

                    if (isDeclaredType)
                    {
                        foreach (var (asm, tgt) in collector.CollectFromMethodSignature(method))
                            Record(sourceType, memberName, asm, tgt, "signature");
                        foreach (var gpHandle in method.GetGenericParameters())
                        {
                            var gp = reader.GetGenericParameter(gpHandle);
                            foreach (var constraintHandle in gp.GetConstraints())
                            {
                                var constraint = reader.GetGenericParameterConstraint(constraintHandle);
                                foreach (var (asm, tgt) in collector.CollectFromHandle(constraint.Type))
                                    Record(sourceType, memberName, asm, tgt, "signature");
                            }
                            RecordAttributes(reader, names, collector, attributeTypes, gp.GetCustomAttributes(), sourceType, memberName, Record);
                        }
                        foreach (var paramHandle in method.GetParameters())
                        {
                            var param = reader.GetParameter(paramHandle);
                            RecordAttributes(reader, names, collector, attributeTypes, param.GetCustomAttributes(), sourceType, memberName, Record);
                        }
                        RecordAttributes(reader, names, collector, attributeTypes, method.GetCustomAttributes(), sourceType, memberName, Record);
                    }

                    if (method.RelativeVirtualAddress == 0
                        || (method.ImplAttributes & MethodImplAttributes.CodeTypeMask) != MethodImplAttributes.IL)
                        continue;
                    methodsScanned++;
                    var body = pe.GetMethodBody(method.RelativeVirtualAddress);

                    foreach (var (asm, tgt) in collector.CollectFromLocalSignature(body.LocalSignature))
                        Record(sourceType, memberName, asm, tgt, "local");

                    foreach (var region in body.ExceptionRegions)
                    {
                        if (region.Kind == ExceptionRegionKind.Catch && !region.CatchType.IsNil)
                        {
                            foreach (var (asm, tgt) in collector.CollectFromHandle(region.CatchType))
                                Record(sourceType, memberName, asm, tgt, "il-type");
                        }
                    }

                    foreach (var instruction in IlReader.Read(body.GetILContent().AsSpan()))
                    {
                        if (instruction.Kind is IlOperandKind.String or IlOperandKind.Unsafe or IlOperandKind.None)
                            continue;
                        var tokenHandle = MetadataTokens.EntityHandle(instruction.Token);
                        if (tokenHandle.IsNil) continue;

                        switch (instruction.Kind)
                        {
                            case IlOperandKind.Method:
                                RecordMethodToken(reader, names, collector, tokenHandle, sourceType, memberName, "il-call", Record);
                                break;
                            case IlOperandKind.Field:
                                RecordFieldToken(reader, collector, tokenHandle, sourceType, memberName, Record);
                                break;
                            case IlOperandKind.Type:
                                foreach (var (asm, tgt) in collector.CollectFromHandle(tokenHandle))
                                    Record(sourceType, memberName, asm, tgt, "il-type");
                                break;
                            case IlOperandKind.Token:
                                if (tokenHandle.Kind is HandleKind.TypeDefinition or HandleKind.TypeReference or HandleKind.TypeSpecification)
                                {
                                    foreach (var (asm, tgt) in collector.CollectFromHandle(tokenHandle))
                                        Record(sourceType, memberName, asm, tgt, "il-type");
                                }
                                else if (tokenHandle.Kind is HandleKind.MethodDefinition or HandleKind.MethodSpecification)
                                {
                                    RecordMethodToken(reader, names, collector, tokenHandle, sourceType, memberName, "il-call", Record);
                                }
                                else if (tokenHandle.Kind == HandleKind.MemberReference)
                                {
                                    if (reader.GetMemberReference((MemberReferenceHandle)tokenHandle).GetKind() == MemberReferenceKind.Field)
                                        RecordFieldToken(reader, collector, tokenHandle, sourceType, memberName, Record);
                                    else
                                        RecordMethodToken(reader, names, collector, tokenHandle, sourceType, memberName, "il-call", Record);
                                }
                                else if (tokenHandle.Kind == HandleKind.FieldDefinition)
                                {
                                    RecordFieldToken(reader, collector, tokenHandle, sourceType, memberName, Record);
                                }
                                break;
                        }
                    }
                }
            }
        }

        if (typesScanned == 0 && namespaceFilter is not null)
            throw new InspectionException("invalid-argument", $"No scanned namespace matches --namespace '{namespaceFilter}'. A namespace covers those below it, '*' stands for the rest, and case counts.");

        var edges = edgeSet
            .OrderBy(e => e.SourceAssembly, StringComparer.Ordinal)
            .ThenBy(e => e.SourceType, StringComparer.Ordinal)
            .ThenBy(e => e.SourceMember ?? "", StringComparer.Ordinal)
            .ThenBy(e => e.TargetAssembly, StringComparer.Ordinal)
            .ThenBy(e => e.TargetType, StringComparer.Ordinal)
            .ThenBy(e => e.Kind, StringComparer.Ordinal)
            .ToArray();

        var namespaceDeps = edges
            .Where(e => !string.Equals(e.SourceNamespace, e.TargetNamespace, StringComparison.Ordinal))
            .GroupBy(e => (e.SourceNamespace, e.TargetNamespace))
            .Select(g => new NamespaceDependency(
                g.Key.SourceNamespace,
                g.Key.TargetNamespace,
                g.Count(),
                g.Select(e => e.Kind).Distinct(StringComparer.Ordinal).OrderBy(k => k, StringComparer.Ordinal).ToArray()))
            // How the scanned namespaces depend on each other comes before what they use of .NET.
            .OrderBy(d => !definedNamespaces.Contains(d.TargetNamespace))
            .ThenBy(d => d.SourceNamespace, StringComparer.Ordinal)
            .ThenBy(d => d.TargetNamespace, StringComparer.Ordinal)
            .ToArray();

        var cycles = new List<DependencyCycle>();
        cycles.AddRange(FindCycles("namespace", definedNamespaces,
            namespaceDeps.Where(d => definedNamespaces.Contains(d.SourceNamespace) && definedNamespaces.Contains(d.TargetNamespace))
                .Select(d => (d.SourceNamespace, d.TargetNamespace))));
        if (includeTypeCycles)
        {
            var collidingTypes = definedTypes
                .GroupBy(t => t.Type, StringComparer.Ordinal)
                .Where(g => g.Count() > 1)
                .Select(g => g.Key)
                .ToHashSet(StringComparer.Ordinal);
            string FormatTypeNode((string Assembly, string Type) key)
                => collidingTypes.Contains(key.Type) ? $"{key.Type} ({key.Assembly})" : key.Type;

            var typeNodeSet = definedTypes.Select(FormatTypeNode).ToHashSet(StringComparer.Ordinal);
            cycles.AddRange(FindCycles("type", typeNodeSet,
                edges.Where(e => definedTypes.Contains((e.SourceAssembly, e.SourceType))
                        && definedTypes.Contains((e.TargetAssembly, e.TargetType))
                        && !(string.Equals(e.SourceAssembly, e.TargetAssembly, StringComparison.Ordinal)
                            && string.Equals(e.SourceType, e.TargetType, StringComparison.Ordinal)))
                    .Select(e => (FormatTypeNode((e.SourceAssembly, e.SourceType)), FormatTypeNode((e.TargetAssembly, e.TargetType))))));
        }

        var violations = new List<LayerViolation>();
        foreach (var rule in rules)
        {
            // A rule for a misspelled layer would pass. That nothing matches the right side is what a kept rule looks like.
            if (!definedTypes.Any(type => MatchesLayer(rule.FromPattern, type.Type)))
                throw new InspectionException("invalid-argument", $"No scanned type is in '{rule.FromPattern}', the left side of --forbid '{rule.Pattern}'. A side is a namespace, which covers those below it, or a full type name, with '*' for the rest; case counts.");
            foreach (var edge in edges)
            {
                if (MatchesLayer(rule.FromPattern, edge.SourceType) && MatchesLayer(rule.ToPattern, edge.TargetType))
                {
                    violations.Add(new(rule.Pattern, edge.SourceAssembly, edge.SourceNamespace, edge.SourceType,
                        edge.SourceMember, edge.TargetAssembly, edge.TargetNamespace, edge.TargetType, edge.Kind));
                }
            }
        }

        var passed = violations.Count == 0 && (!failOnCycles || cycles.Count == 0);
        return new(sourcePaths, assemblies, typesScanned, methodsScanned, passed, namespaceDeps, edges, cycles, violations,
            ["Static metadata and IL references from the scanned assemblies only; reflection, dynamic loading, and string-based DI resolution are not tracked.",
             "Compiler-generated state machines and closure classes are attributed to their enclosing declared types.",
             "Implicit CLR root base types (Object, ValueType, Enum, Delegate) and compiler-infrastructure attributes are omitted."]);
    }

    private static void RecordAttributes(
        MetadataReader reader,
        MetadataNames names,
        TypeCollector collector,
        AttributeTypeProvider attributeTypes,
        CustomAttributeHandleCollection attributes,
        string sourceType,
        string? sourceMember,
        Action<string, string?, string, string, string> record)
    {
        foreach (var handle in attributes)
        {
            var attribute = reader.GetCustomAttribute(handle);
            var ctor = names.Method(attribute.Constructor);
            if (CompilerAttributes.Contains(ctor.Type)) continue;
            record(sourceType, sourceMember, ctor.Assembly, ctor.Type, "attribute");

            // Collect generic attribute type arguments (e.g. [MyAttr<Infra.SqlClient>]) and constructor signature types.
            if (attribute.Constructor.Kind == HandleKind.MemberReference)
            {
                foreach (var (asm, tgt) in collector.CollectFromMemberReference(reader.GetMemberReference((MemberReferenceHandle)attribute.Constructor)))
                    record(sourceType, sourceMember, asm, tgt, "attribute");
            }
            else if (attribute.Constructor.Kind == HandleKind.MethodDefinition)
            {
                var def = reader.GetMethodDefinition((MethodDefinitionHandle)attribute.Constructor);
                foreach (var (asm, tgt) in collector.CollectFromMethodSignature(def))
                    record(sourceType, sourceMember, asm, tgt, "attribute");
            }

            try
            {
                var decoded = attribute.DecodeValue(attributeTypes);
                foreach (var arg in decoded.FixedArguments)
                    RecordAttributeValue(arg, sourceType, sourceMember, record);
                foreach (var arg in decoded.NamedArguments)
                    RecordAttributeValue(new(arg.Type, arg.Value), sourceType, sourceMember, record);
            }
            catch (BadImageFormatException)
            {
                // An external enum whose underlying type is not Int32 cannot be decoded without its defining assembly.
            }
        }
    }

    private static void RecordAttributeValue(
        CustomAttributeTypedArgument<AttributeArgType> arg,
        string sourceType,
        string? sourceMember,
        Action<string, string?, string, string, string> record)
    {
        if (!arg.Type.IsSystemType && !arg.Type.Types.IsDefaultOrEmpty)
        {
            foreach (var (asm, tgt) in arg.Type.Types)
                record(sourceType, sourceMember, asm, tgt, "attribute");
        }

        switch (arg.Value)
        {
            case AttributeArgType typeArg when !typeArg.Types.IsDefaultOrEmpty:
                foreach (var (asm, tgt) in typeArg.Types)
                    record(sourceType, sourceMember, asm, tgt, "attribute");
                break;
            case ImmutableArray<CustomAttributeTypedArgument<AttributeArgType>> items:
                foreach (var item in items)
                    RecordAttributeValue(item, sourceType, sourceMember, record);
                break;
        }
    }

    private readonly struct AttributeArgType(ImmutableArray<(string Assembly, string Type)> types, bool isSystemType = false)
    {
        public ImmutableArray<(string Assembly, string Type)> Types { get; } = types;
        public bool IsSystemType { get; } = isSystemType;
    }

    private sealed class AttributeTypeProvider(MetadataReader reader, MetadataNames names) : ICustomAttributeTypeProvider<AttributeArgType>
    {
        private Dictionary<string, PrimitiveTypeCode>? _enums;

        public AttributeArgType GetPrimitiveType(PrimitiveTypeCode typeCode) => new([]);
        public AttributeArgType GetSystemType() => new([], isSystemType: true);
        public bool IsSystemType(AttributeArgType type) => type.IsSystemType;
        public AttributeArgType GetSZArrayType(AttributeArgType elementType) => elementType;

        public AttributeArgType GetTypeFromDefinition(MetadataReader metadataReader, TypeDefinitionHandle handle, byte rawTypeKind)
        {
            var typeName = names.GetTypeFromDefinition(metadataReader, handle, rawTypeKind);
            return new([(names.AssemblyName, typeName)], isSystemType: typeName == "System.Type");
        }

        public AttributeArgType GetTypeFromReference(MetadataReader metadataReader, TypeReferenceHandle handle, byte rawTypeKind)
        {
            var typeName = names.GetTypeFromReference(metadataReader, handle, rawTypeKind);
            return new([(names.Scope(handle), typeName)], isSystemType: typeName == "System.Type");
        }

        public AttributeArgType GetTypeFromSerializedName(string name)
        {
            var collected = ImmutableArray.CreateBuilder<(string Assembly, string Type)>();
            CollectSerializedType(name.AsSpan().Trim(), collected);
            return new(collected.ToImmutable());
        }

        public PrimitiveTypeCode GetUnderlyingEnumType(AttributeArgType type)
        {
            if (type.Types.IsDefaultOrEmpty || !string.Equals(type.Types[0].Assembly, names.AssemblyName, StringComparison.Ordinal))
                return PrimitiveTypeCode.Int32;
            var target = type.Types[0].Type;
            if (_enums is null)
            {
                _enums = new(StringComparer.Ordinal);
                foreach (var handle in reader.TypeDefinitions)
                {
                    var def = reader.GetTypeDefinition(handle);
                    if (def.BaseType.IsNil || names.Type(def.BaseType) != "System.Enum") continue;
                    foreach (var fieldHandle in def.GetFields())
                    {
                        var field = reader.GetFieldDefinition(fieldHandle);
                        if (field.Attributes.HasFlag(FieldAttributes.Static) || !reader.StringComparer.Equals(field.Name, "value__")) continue;
                        if (Enum.TryParse<PrimitiveTypeCode>(field.DecodeSignature(names, null), ignoreCase: false, out var code))
                            _enums[names.Type(handle)] = code;
                        break;
                    }
                }
            }
            return _enums.GetValueOrDefault(target, PrimitiveTypeCode.Int32);
        }

        private void CollectSerializedType(ReadOnlySpan<char> spec, ImmutableArray<(string Assembly, string Type)>.Builder collected)
        {
            if (spec.IsEmpty) return;
            var bracketStart = spec.IndexOf('[');
            ReadOnlySpan<char> typePart;
            ReadOnlySpan<char> tail;
            if (bracketStart >= 0 && bracketStart + 1 < spec.Length && spec[bracketStart + 1] == '[')
            {
                typePart = spec[..bracketStart].Trim();
                var depth = 0;
                var bracketEnd = -1;
                for (var i = bracketStart; i < spec.Length; i++)
                {
                    if (spec[i] == '[') depth++;
                    else if (spec[i] == ']' && --depth == 0)
                    {
                        bracketEnd = i;
                        break;
                    }
                }
                if (bracketEnd > bracketStart)
                {
                    var argsSpan = spec[(bracketStart + 1)..bracketEnd];
                    var argDepth = 0;
                    var argStart = -1;
                    for (var i = 0; i < argsSpan.Length; i++)
                    {
                        if (argsSpan[i] == '[')
                        {
                            if (argDepth++ == 0) argStart = i + 1;
                        }
                        else if (argsSpan[i] == ']' && --argDepth == 0 && argStart >= 0)
                        {
                            CollectSerializedType(argsSpan[argStart..i].Trim(), collected);
                            argStart = -1;
                        }
                    }
                    tail = spec[(bracketEnd + 1)..];
                }
                else
                {
                    tail = [];
                }
            }
            else
            {
                var comma = TopLevelComma(spec);
                typePart = (comma >= 0 ? spec[..comma] : spec).Trim();
                tail = comma >= 0 ? spec[comma..] : [];
            }

            while (typePart.EndsWith("[]", StringComparison.Ordinal) || typePart.EndsWith("*", StringComparison.Ordinal) || typePart.EndsWith("&", StringComparison.Ordinal))
            {
                typePart = typePart.EndsWith("[]", StringComparison.Ordinal) ? typePart[..^2] : typePart[..^1];
            }
            var arrayRank = typePart.IndexOf('[');
            if (arrayRank >= 0) typePart = typePart[..arrayRank];
            typePart = typePart.Trim();
            if (typePart.IsEmpty) return;

            var asmName = names.AssemblyName;
            var asmComma = TopLevelComma(tail);
            if (asmComma >= 0)
            {
                var afterComma = tail[(asmComma + 1)..];
                var nextComma = afterComma.IndexOf(',');
                var candidate = (nextComma >= 0 ? afterComma[..nextComma] : afterComma).Trim();
                if (!candidate.IsEmpty) asmName = candidate.ToString();
            }
            collected.Add((asmName, typePart.ToString()));
        }

        private static int TopLevelComma(ReadOnlySpan<char> span)
        {
            var depth = 0;
            for (var i = 0; i < span.Length; i++)
            {
                if (span[i] == '[') depth++;
                else if (span[i] == ']' && depth > 0) depth--;
                else if (span[i] == ',' && depth == 0) return i;
            }
            return -1;
        }
    }

    private static void RecordMethodToken(
        MetadataReader reader,
        MetadataNames names,
        TypeCollector collector,
        EntityHandle handle,
        string sourceType,
        string? sourceMember,
        string kind,
        Action<string, string?, string, string, string> record)
    {
        if (handle.Kind is HandleKind.MethodDefinition or HandleKind.MemberReference or HandleKind.MethodSpecification)
        {
            var called = names.Method(handle);
            if (called.Member == ".ctor" && ImplicitBaseTypes.Contains(called.Type))
                return;
        }
        if (handle.Kind == HandleKind.MethodDefinition)
        {
            var def = reader.GetMethodDefinition((MethodDefinitionHandle)handle);
            foreach (var (asm, tgt) in collector.CollectFromHandle(def.GetDeclaringType()))
                record(sourceType, sourceMember, asm, tgt, kind);
            foreach (var (asm, tgt) in collector.CollectFromMethodSignature(def))
                record(sourceType, sourceMember, asm, tgt, kind);
            return;
        }
        IReadOnlyList<(string Assembly, string Type)> targets = handle.Kind switch
        {
            HandleKind.MethodSpecification => collector.CollectFromMethodSpecification(reader.GetMethodSpecification((MethodSpecificationHandle)handle)),
            HandleKind.MemberReference => collector.CollectFromMemberReference(reader.GetMemberReference((MemberReferenceHandle)handle)),
            _ => []
        };
        foreach (var (asm, tgt) in targets)
            record(sourceType, sourceMember, asm, tgt, kind);
    }

    private static void RecordFieldToken(
        MetadataReader reader,
        TypeCollector collector,
        EntityHandle handle,
        string sourceType,
        string? sourceMember,
        Action<string, string?, string, string, string> record)
    {
        if (handle.Kind == HandleKind.FieldDefinition)
        {
            var def = reader.GetFieldDefinition((FieldDefinitionHandle)handle);
            foreach (var (asm, tgt) in collector.CollectFromHandle(def.GetDeclaringType()))
                record(sourceType, sourceMember, asm, tgt, "il-field");
            foreach (var (asm, tgt) in collector.CollectFromField(def))
                record(sourceType, sourceMember, asm, tgt, "il-field");
            return;
        }
        IReadOnlyList<(string Assembly, string Type)> targets = handle.Kind switch
        {
            HandleKind.MemberReference => collector.CollectFromMemberReference(reader.GetMemberReference((MemberReferenceHandle)handle)),
            _ => []
        };
        foreach (var (asm, tgt) in targets)
            record(sourceType, sourceMember, asm, tgt, "il-field");
    }

    internal static PEReader OpenPeReader(Stream stream)
    {
        if (stream.CanSeek)
            return new PEReader(stream, PEStreamOptions.LeaveOpen);
        var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        buffer.Position = 0;
        return new PEReader(buffer);
    }

    // A depth of 2 takes Shop.Domain.Orders and Shop.Domain.Stock for Shop.Domain. The arrows of a cycle come first.
    public static NamespaceGraph Graph(LayersReport report, int depth = int.MaxValue)
    {
        string Fold(string ns) => string.Join('.', ns.Split('.').Take(depth));

        var counts = report.Edges.Where(e => report.Assemblies.Contains(e.TargetAssembly))
            .CountBy(e => (From: Fold(e.SourceNamespace), To: Fold(e.TargetNamespace))).ToDictionary();
        string[] namespaces = [.. report.Edges.Select(e => Fold(e.SourceNamespace)).Concat(counts.Keys.Select(static arrow => arrow.To)).Distinct().Order(StringComparer.Ordinal)];
        var cycles = FindCycles("namespace", namespaces, counts.Keys);
        return new(namespaces,
        [
            .. counts.Where(static count => count.Key.From != count.Key.To)
                .Select(count => new NamespaceArrow(count.Key.From, count.Key.To, count.Value, cycles.Any(cycle => cycle.Nodes.Contains(count.Key.From) && cycle.Nodes.Contains(count.Key.To))))
                .OrderBy(static arrow => !arrow.IsInCycle).ThenBy(static arrow => arrow.From, StringComparer.Ordinal).ThenBy(static arrow => arrow.To, StringComparer.Ordinal)
        ]);
    }

    // "Domain" is the namespace and all that lies below it, and a type covers those inside it.
    private static bool MatchesNamespaceFilter(string ns, string? filter)
        => PeMetadata.MatchesGlob(ns, filter) || PeMetadata.MatchesGlob(ns, filter + ".*") || (ns.Length == 0 && filter == "(global)");

    private static bool MatchesLayer(string pattern, string type)
        => PeMetadata.MatchesGlob(type, pattern) || PeMetadata.MatchesGlob(type, pattern + ".*") || PeMetadata.MatchesGlob(type, pattern + "+*") || (pattern == "(global)" && !type.Contains('.', StringComparison.Ordinal));

    // Iterative Tarjan SCC so deep graphs never overflow the call stack.
    internal static IReadOnlyList<DependencyCycle> FindCycles(
        string scope,
        IReadOnlyCollection<string> nodes,
        IEnumerable<(string From, string To)> edges,
        bool includeSelfLoops = false)
    {
        var adjacency = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var node in nodes) adjacency[node] = [];
        var selfLoops = includeSelfLoops ? new HashSet<string>(StringComparer.Ordinal) : null;
        foreach (var (from, to) in edges)
        {
            if (from == to)
            {
                if (selfLoops is not null && adjacency.ContainsKey(from))
                    selfLoops.Add(from);
                continue;
            }
            if (adjacency.TryGetValue(from, out var list) && adjacency.ContainsKey(to))
                list.Add(to);
        }
        var sortedNodes = adjacency.Keys.OrderBy(n => n, StringComparer.Ordinal).ToArray();
        foreach (var node in sortedNodes)
            adjacency[node] = adjacency[node].Distinct(StringComparer.Ordinal).OrderBy(n => n, StringComparer.Ordinal).ToList();

        var indexByNode = new Dictionary<string, int>(StringComparer.Ordinal);
        var lowlink = new Dictionary<string, int>(StringComparer.Ordinal);
        var onStack = new HashSet<string>(StringComparer.Ordinal);
        var tarjanStack = new Stack<string>();
        var callStack = new Stack<(string Node, int EdgeIndex)>();
        var nextIndex = 0;
        var cycles = new List<DependencyCycle>();

        foreach (var start in sortedNodes)
        {
            if (indexByNode.ContainsKey(start)) continue;
            indexByNode[start] = lowlink[start] = nextIndex++;
            tarjanStack.Push(start);
            onStack.Add(start);
            callStack.Push((start, 0));

            while (callStack.Count > 0)
            {
                var (current, edgeIndex) = callStack.Pop();
                var neighbors = adjacency[current];
                if (edgeIndex < neighbors.Count)
                {
                    callStack.Push((current, edgeIndex + 1));
                    var next = neighbors[edgeIndex];
                    if (!indexByNode.TryGetValue(next, out var nextNodeIndex))
                    {
                        indexByNode[next] = lowlink[next] = nextIndex++;
                        tarjanStack.Push(next);
                        onStack.Add(next);
                        callStack.Push((next, 0));
                    }
                    else if (onStack.Contains(next))
                    {
                        lowlink[current] = Math.Min(lowlink[current], nextNodeIndex);
                    }
                }
                else
                {
                    if (callStack.Count > 0)
                    {
                        var parent = callStack.Peek().Node;
                        lowlink[parent] = Math.Min(lowlink[parent], lowlink[current]);
                    }
                    if (lowlink[current] == indexByNode[current])
                    {
                        var component = new List<string>();
                        while (true)
                        {
                            var popped = tarjanStack.Pop();
                            onStack.Remove(popped);
                            component.Add(popped);
                            if (popped == current) break;
                        }
                        if (component.Count >= 2 || (selfLoops is not null && component.Count == 1 && selfLoops.Contains(component[0])))
                        {
                            component.Sort(StringComparer.Ordinal);
                            cycles.Add(new(scope, component));
                        }
                    }
                }
            }
        }

        return cycles.OrderBy(c => c.Nodes[0], StringComparer.Ordinal).ToArray();
    }
}
