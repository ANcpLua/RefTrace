using System.Collections.Immutable;
using System.Globalization;
using System.IO.Enumeration;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using RefTrace.Core;

namespace RefTrace.Metadata;

public static class ShapesInspector
{
    public static IReadOnlyList<string> PolicyKinds { get; } =
    [
        "captive-dependency",
        "ctor-cycle",
        "unreachable"
    ];

    private static readonly HashSet<string> ValidPolicyKinds = new(PolicyKinds, StringComparer.Ordinal);

    private static readonly HashSet<string> EntryAttributes = new(StringComparer.Ordinal)
    {
        "System.Runtime.CompilerServices.ModuleInitializerAttribute",
        "System.Runtime.InteropServices.UnmanagedCallersOnlyAttribute",
        "Microsoft.VisualStudio.TestTools.UnitTesting.TestMethodAttribute",
        "Microsoft.VisualStudio.TestTools.UnitTesting.TestInitializeAttribute",
        "Microsoft.VisualStudio.TestTools.UnitTesting.TestCleanupAttribute",
        "Microsoft.VisualStudio.TestTools.UnitTesting.ClassInitializeAttribute",
        "Microsoft.VisualStudio.TestTools.UnitTesting.ClassCleanupAttribute",
        "Microsoft.VisualStudio.TestTools.UnitTesting.AssemblyInitializeAttribute",
        "Microsoft.VisualStudio.TestTools.UnitTesting.AssemblyCleanupAttribute",
        "Microsoft.VisualStudio.TestTools.UnitTesting.DynamicDataAttribute",
        "Xunit.FactAttribute",
        "Xunit.TheoryAttribute",
        "NUnit.Framework.TestAttribute",
        "NUnit.Framework.TestCaseAttribute",
        "NUnit.Framework.SetUpAttribute",
        "NUnit.Framework.TearDownAttribute"
    };

    private static readonly string[] BuiltInGatePatterns =
    [
        "*.IFeatureManager.IsEnabledAsync",
        "*.IFeatureManagerSnapshot.IsEnabledAsync",
        "*.IVariantFeatureManager.*",
        "Microsoft.Extensions.Configuration.IConfiguration.get_Item",
        "Microsoft.Extensions.Configuration.IConfiguration.GetSection",
        "Microsoft.Extensions.Configuration.ConfigurationBinder.GetValue",
        "Microsoft.Extensions.Configuration.ConfigurationExtensions.GetConnectionString",
        "System.AppContext.TryGetSwitch",
        "System.Environment.GetEnvironmentVariable"
    ];

    public static ShapesReport Read(
        IReadOnlyList<string> paths,
        IReadOnlyList<string>? entryPatterns = null,
        IReadOnlyList<string>? gateCallPatterns = null,
        IReadOnlyList<string>? failOnKinds = null,
        string? typeFilter = null)
    {
        if (paths.Count == 0)
            throw new InspectionException("invalid-argument", "Specify at least one managed DLL or EXE.");
        var policies = ValidatePolicyKinds(failOnKinds);
        var opened = new List<(FileStream Stream, string Path)>(paths.Count);
        try
        {
            foreach (var path in paths)
            {
                var fullPath = Path.GetFullPath(path);
                opened.Add((File.OpenRead(fullPath), fullPath));
            }
            return ReadCore(opened.Select(item => ((Stream)item.Stream, item.Path)).ToArray(),
                entryPatterns ?? [], gateCallPatterns ?? [], policies, typeFilter);
        }
        finally
        {
            foreach (var item in opened) item.Stream.Dispose();
        }
    }

    public static ShapesReport Read(
        IReadOnlyList<(Stream Stream, string SourcePath)> inputs,
        IReadOnlyList<string>? entryPatterns = null,
        IReadOnlyList<string>? gateCallPatterns = null,
        IReadOnlyList<string>? failOnKinds = null,
        string? typeFilter = null)
    {
        if (inputs.Count == 0)
            throw new InspectionException("invalid-argument", "Specify at least one managed DLL or EXE.");
        return ReadCore(inputs, entryPatterns ?? [], gateCallPatterns ?? [], ValidatePolicyKinds(failOnKinds), typeFilter);
    }

    private static string[] ValidatePolicyKinds(IReadOnlyList<string>? failOnKinds)
    {
        if (failOnKinds is null || failOnKinds.Count == 0) return [];
        var list = new List<string>(failOnKinds.Count);
        foreach (var raw in failOnKinds)
        {
            var kind = raw.Trim();
            if (!ValidPolicyKinds.Contains(kind))
                throw new InspectionException("invalid-argument",
                    $"Unknown --fail-on kind '{raw}'. Valid kinds: {string.Join(", ", PolicyKinds)}.");
            if (!list.Contains(kind, StringComparer.Ordinal))
                list.Add(kind);
        }
        return [.. list.OrderBy(k => k, StringComparer.Ordinal)];
    }

    private sealed record TypeShapeInfo(
        string Assembly,
        bool IsPubliclyVisible,
        bool IsAbstractOrInterface,
        IReadOnlyList<string> BaseAndInterfaces,
        IReadOnlyList<(string Name, string FieldType, string? ElementType)> InstanceFields,
        IReadOnlyList<IReadOnlyList<(string ParamType, string? ElementType)>> Constructors);

    private static ShapesReport ReadCore(
        IReadOnlyList<(Stream Stream, string SourcePath)> inputs,
        IReadOnlyList<string> entryPatterns,
        IReadOnlyList<string> gateCallPatterns,
        string[] failOnKinds,
        string? typeFilter)
    {
        var graph = CallGraphBuilder.Build(inputs, captureUserStrings: false);
        var typeInfos = new Dictionary<string, TypeShapeInfo>(StringComparer.Ordinal);
        var typeInfosByKey = new Dictionary<(string Assembly, string Type), TypeShapeInfo>();
        var explicitOverrides = new List<(MethodId Declared, MethodId Body)>();
        var attributeConstructors = new HashSet<MethodId>();
        var generatedTypes = new HashSet<(string Assembly, string Type)>();
        var generatedAccessors = new HashSet<MethodId>();
        var registrations = new List<DiRegistration>();
        var gates = new List<GateCallSite>();
        var delegatedCallsByType = new Dictionary<string, Dictionary<string, HashSet<string>>>(StringComparer.Ordinal);
        var typesScanned = 0;

        string[] allGatePatterns = [.. BuiltInGatePatterns, .. gateCallPatterns];

        foreach (var (stream, _) in inputs)
        {
            if (stream.CanSeek) stream.Position = 0;
            using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
            var reader = pe.GetMetadataReader();
            var names = new MetadataNames(reader);
            var stateMachines = MetadataOwners.StateMachineOwners(reader, names);
            var sigTypes = new TypeArgSignatureProvider(names);

            foreach (var caHandle in reader.CustomAttributes)
            {
                var ca = reader.GetCustomAttribute(caHandle);
                if (CallGraphBuilder.TryResolveMethodId(reader, names, ca.Constructor, out var ctorId))
                    attributeConstructors.Add(ctorId);
            }

            foreach (var typeHandle in reader.TypeDefinitions)
            {
                var typeDef = reader.GetTypeDefinition(typeHandle);
                var rawName = names.Type(typeHandle);
                var logical = MetadataOwners.LogicalDeclaredType(reader, names, typeHandle, stateMachines);
                var isDeclared = logical == rawName;

                if (HasGeneratedCodeInTypeChain(reader, names, typeHandle))
                    generatedTypes.Add((names.AssemblyName, rawName));

                CollectGeneratedAccessors(reader, names, typeDef, generatedAccessors);

                if (isDeclared)
                {
                    typesScanned++;
                    var isPublic = IsExternallyAccessible(reader, typeHandle);
                    var isAbstractOrInterface = typeDef.Attributes.HasFlag(TypeAttributes.Interface)
                        || typeDef.Attributes.HasFlag(TypeAttributes.Abstract);

                    var parents = new List<string>();
                    if (!typeDef.BaseType.IsNil)
                    {
                        var baseName = names.Type(typeDef.BaseType);
                        if (baseName is not ("System.Object" or "System.ValueType" or "System.Enum" or "System.MulticastDelegate" or "System.Delegate"))
                            parents.Add(baseName);
                    }
                    foreach (var ifaceHandle in typeDef.GetInterfaceImplementations())
                        parents.Add(names.Type(reader.GetInterfaceImplementation(ifaceHandle).Interface));

                    var fields = new List<(string Name, string FieldType, string? ElementType)>();
                    foreach (var fieldHandle in typeDef.GetFields())
                    {
                        var field = reader.GetFieldDefinition(fieldHandle);
                        if (field.Attributes.HasFlag(FieldAttributes.Static)) continue;
                        var decoded = field.DecodeSignature(sigTypes, null);
                        fields.Add((reader.GetString(field.Name), decoded.Name, decoded.ElementName));
                    }

                    var ctors = new List<IReadOnlyList<(string ParamType, string? ElementType)>>();
                    var publicCtors = new List<IReadOnlyList<(string ParamType, string? ElementType)>>();
                    foreach (var methodHandle in typeDef.GetMethods())
                    {
                        var method = reader.GetMethodDefinition(methodHandle);
                        if (reader.GetString(method.Name) != ".ctor" || method.Attributes.HasFlag(MethodAttributes.Static))
                            continue;
                        var sig = method.DecodeSignature(sigTypes, null);
                        var paramList = sig.ParameterTypes.Select(p => (p.Name, p.ElementName)).ToArray();
                        ctors.Add(paramList);
                        if ((method.Attributes & MethodAttributes.MemberAccessMask) == MethodAttributes.Public)
                            publicCtors.Add(paramList);
                    }

                    var shapeInfo = new TypeShapeInfo(names.AssemblyName, isPublic, isAbstractOrInterface,
                        parents, fields, publicCtors.Count > 0 ? publicCtors : ctors);
                    typeInfos[rawName] = shapeInfo;
                    typeInfosByKey[(names.AssemblyName, rawName)] = shapeInfo;

                    foreach (var implHandle in typeDef.GetMethodImplementations())
                    {
                        var impl = reader.GetMethodImplementation(implHandle);
                        if (CallGraphBuilder.TryResolveMethodId(reader, names, impl.MethodDeclaration, out var declaredId)
                            && CallGraphBuilder.TryResolveMethodId(reader, names, impl.MethodBody, out var bodyId))
                        {
                            explicitOverrides.Add((declaredId, bodyId));
                        }
                    }
                }

                // Scan IL bodies for DI registrations, gate calls, and decorator delegations.
                foreach (var methodHandle in typeDef.GetMethods())
                {
                    var method = reader.GetMethodDefinition(methodHandle);
                    if (method.RelativeVirtualAddress == 0) continue;
                    var rawMethodName = reader.GetString(method.Name);
                    var ownerType = logical ?? rawName;
                    var callerLocation = rawMethodName == "MoveNext" && stateMachines.TryGetValue(rawName, out var sm)
                        ? sm.QualifiedMethod
                        : rawName + "." + rawMethodName;
                    var callerToken = "0x" + MetadataTokens.GetToken(methodHandle).ToString("x8", CultureInfo.InvariantCulture);

                    var body = pe.GetMethodBody(method.RelativeVirtualAddress);
                    var instructions = IlReader.Read(body.GetILContent().AsSpan());

                    var recentTypes = new List<(int Index, string TypeName)>();
                    var recentStrings = new List<(int Index, string Literal)>();

                    for (var i = 0; i < instructions.Count; i++)
                    {
                        var ins = instructions[i];
                        if (ins.Kind == IlOperandKind.String)
                        {
                            var strHandle = MetadataTokens.UserStringHandle(ins.Token);
                            if (!strHandle.IsNil)
                                recentStrings.Add((i, reader.GetUserString(strHandle)));
                            continue;
                        }
                        if (ins.Kind == IlOperandKind.Token)
                        {
                            var th = MetadataTokens.EntityHandle(ins.Token);
                            if (th.Kind == HandleKind.TypeSpecification)
                                recentTypes.Add((i, reader.GetTypeSpecification((TypeSpecificationHandle)th).DecodeSignature(sigTypes, null).Name));
                            else if (th.Kind is HandleKind.TypeDefinition or HandleKind.TypeReference)
                                recentTypes.Add((i, names.Type(th)));
                            continue;
                        }
                        if (ins.Kind != IlOperandKind.Method) continue;

                        var targetHandle = MetadataTokens.EntityHandle(ins.Token);
                        var target = names.Method(targetHandle);

                        // Decorator delegation tracking (non-.ctor methods calling a method on an implemented parent/interface).
                        if (rawMethodName != ".ctor" && rawMethodName != ".cctor" && target.Member != ".ctor")
                        {
                            if (!delegatedCallsByType.TryGetValue(ownerType, out var byTarget))
                            {
                                byTarget = new(StringComparer.Ordinal);
                                delegatedCallsByType[ownerType] = byTarget;
                            }
                            if (!byTarget.TryGetValue(target.Type, out var members))
                            {
                                members = new(StringComparer.Ordinal);
                                byTarget[target.Type] = members;
                            }
                            members.Add(target.Member);
                        }

                        // DI registration detection.
                        if (TryParseDiLifetime(target.Member) is { } lifetime)
                        {
                            if (targetHandle.Kind == HandleKind.MethodSpecification)
                            {
                                var spec = reader.GetMethodSpecification((MethodSpecificationHandle)targetHandle);
                                var typeArgs = spec.DecodeSignature(sigTypes, null);
                                if (typeArgs.Length == 1)
                                    registrations.Add(new(callerLocation, ins.Offset, lifetime, typeArgs[0].Name, typeArgs[0].Name));
                                else if (typeArgs.Length >= 2)
                                    registrations.Add(new(callerLocation, ins.Offset, lifetime, typeArgs[0].Name, typeArgs[1].Name));
                            }
                            else
                            {
                                var nearby = recentTypes.Where(t => i - t.Index <= 8).Select(t => t.TypeName).ToArray();
                                if (nearby.Length >= 2)
                                    registrations.Add(new(callerLocation, ins.Offset, lifetime, nearby[^2], nearby[^1]));
                                else if (nearby.Length == 1)
                                    registrations.Add(new(callerLocation, ins.Offset, lifetime, nearby[0], nearby[0]));
                            }
                            recentTypes.Clear();
                        }

                        // Gate / feature-flag call detection.
                        var fullTarget = target.Type + "." + target.Member;
                        if (MatchesAny(fullTarget, allGatePatterns))
                        {
                            var literal = recentStrings.LastOrDefault(s => i - s.Index <= 4).Literal;
                            if (literal is not null)
                                gates.Add(new(callerLocation, callerToken, ins.Offset, target.Type, target.Member, literal));
                            recentStrings.Clear();
                        }
                        else if (target.Type != "System.Type" || target.Member != "GetTypeFromHandle")
                        {
                            // Clear stale ldtoken/ldstr windows after unrelated calls so earlier literals do not bleed across calls.
                            recentTypes.RemoveAll(t => i - t.Index > 8);
                            recentStrings.Clear();
                        }
                    }
                }
            }
        }

        // 1. Reachability & Unreachable private/internal methods.
        var unreachable = ComputeUnreachable(graph, typeInfos, typeInfosByKey, explicitOverrides,
            attributeConstructors, generatedTypes, generatedAccessors, registrations, entryPatterns, typeFilter);

        // 2. DI Captive Dependencies & Constructor Cycles.
        var (captive, ctorCycles) = AnalyzeDiWiring(typeInfos, registrations, typeFilter);

        // 3. Decorators / Composites.
        var decorators = DetectDecorators(typeInfos, delegatedCallsByType, typeFilter);

        // 4. Filter and deterministically order gates & registrations.
        var filteredGates = gates
            .Where(g => MatchesTypeFilter(ExtractTypeFromCaller(g.Caller), typeFilter))
            .Distinct()
            .OrderBy(g => g.Caller, StringComparer.Ordinal)
            .ThenBy(g => g.IlOffset)
            .ThenBy(g => g.Key, StringComparer.Ordinal)
            .ToArray();

        var orderedRegistrations = registrations
            .Distinct()
            .OrderBy(r => r.ServiceType, StringComparer.Ordinal)
            .ThenBy(r => r.ImplementationType, StringComparer.Ordinal)
            .ThenBy(r => r.Lifetime, StringComparer.Ordinal)
            .ThenBy(r => r.Caller, StringComparer.Ordinal)
            .ThenBy(r => r.IlOffset)
            .ToArray();

        var failSet = new HashSet<string>(failOnKinds, StringComparer.Ordinal);
        var passed = (!failSet.Contains("captive-dependency") || captive.Count == 0)
            && (!failSet.Contains("ctor-cycle") || ctorCycles.Count == 0)
            && (!failSet.Contains("unreachable") || unreachable.Count == 0);

        return new(graph.SourcePaths, graph.Assemblies, typesScanned, graph.MethodBodiesScanned,
            passed, failOnKinds, unreachable, orderedRegistrations, captive, ctorCycles, decorators, filteredGates,
            ["Reachability traces static IL calls, delegate targets, static constructors, custom attribute constructors, and virtual/interface overrides from entry points and externally accessible APIs; reflection or dynamic invocation is not proven absent.",
             "DI lifetime analysis inspects static constructor parameters and Add*/TryAdd* registrations present in the scanned assemblies; factory delegates and external registration assemblies are not resolved.",
             "Gate detection reports string literals (ldstr) loaded directly ahead of matching gate calls; dynamically computed keys are not evaluated."]);
    }

    private static IReadOnlyList<UnreachableMethod> ComputeUnreachable(
        StaticCallGraph graph,
        Dictionary<string, TypeShapeInfo> typeInfos,
        Dictionary<(string Assembly, string Type), TypeShapeInfo> typeInfosByKey,
        IReadOnlyList<(MethodId Declared, MethodId Body)> explicitOverrides,
        HashSet<MethodId> attributeConstructors,
        HashSet<(string Assembly, string Type)> generatedTypes,
        HashSet<MethodId> generatedAccessors,
        IReadOnlyList<DiRegistration> registrations,
        IReadOnlyList<string> entryPatterns,
        string? typeFilter)
    {
        var reachable = new HashSet<MethodId>();
        var reachableTypes = new HashSet<(string Assembly, string Type)>();
        var queue = new Queue<MethodId>();
        var registeredImpls = registrations.Select(r => StripGenericArgs(r.ImplementationType)).ToHashSet(StringComparer.Ordinal);

        var methodsByType = graph.Methods.Values.GroupBy(m => (m.Id.Assembly, m.Id.Type))
            .ToDictionary(g => g.Key, g => g.ToArray());

        void Enqueue(MethodId id)
        {
            if (!reachable.Add(id)) return;
            queue.Enqueue(id);
            if (reachableTypes.Add((id.Assembly, id.Type)) && methodsByType.TryGetValue((id.Assembly, id.Type), out var typeMethods))
            {
                foreach (var sibling in typeMethods)
                {
                    if (sibling.Id.Name == ".cctor"
                        || sibling.Attributes.HasFlag(MethodAttributes.Virtual))
                        Enqueue(sibling.Id);
                }
            }
        }

        // Seed roots: entry points, externally accessible methods on public types, DI-registered ctors, test/initializer attributes, and --entry globs.
        foreach (var node in graph.Methods.Values)
        {
            if (graph.EntryPoints.Contains(node.Id))
            {
                Enqueue(node.Id);
                continue;
            }
            if (attributeConstructors.Contains(node.Id))
            {
                Enqueue(node.Id);
                continue;
            }
            if (node.Id.Name == ".ctor" && registeredImpls.Contains(node.Id.Type))
            {
                Enqueue(node.Id);
                continue;
            }
            if (node.CustomAttributes.Any(a => EntryAttributes.Contains(a)))
            {
                Enqueue(node.Id);
                continue;
            }
            if (entryPatterns.Count > 0 && (MatchesAny(node.Id.DisplayName, entryPatterns) || MatchesAny(node.Id.Type, entryPatterns)))
            {
                Enqueue(node.Id);
                continue;
            }
            var access = node.Attributes & MethodAttributes.MemberAccessMask;
            var methodExposed = access is MethodAttributes.Public or MethodAttributes.Family or MethodAttributes.FamORAssem;
            if (methodExposed && typeInfosByKey.TryGetValue((node.Id.Assembly, node.Id.Type), out var info) && info.IsPubliclyVisible)
            {
                Enqueue(node.Id);
            }
        }

        // Index virtual/interface implementations by (BaseOrInterface, Name, ParamSig) across transitive ancestors
        // and explicit MethodImpl declarations so calling a base/interface method reaches concrete overrides.
        // Also index by (BaseOrInterface, Name) so generic interface/base signatures containing `!n` match
        // concrete closed-type implementations (e.g. IHandler<T>.Handle(Envelope<T>) -> OrderHandler.Handle(Envelope<Order>)).
        var overridesByBaseMethod = new Dictionary<(string ParentType, string Name, string ParamSig), List<MethodId>>();
        var overridesByBaseName = new Dictionary<(string ParentType, string Name), List<MethodId>>();
        void AddOverride(string parentType, string name, string paramSig, MethodId implId)
        {
            var key = (parentType, name, paramSig);
            if (!overridesByBaseMethod.TryGetValue(key, out var list))
            {
                list = [];
                overridesByBaseMethod[key] = list;
            }
            list.Add(implId);

            var nameKey = (parentType, name);
            if (!overridesByBaseName.TryGetValue(nameKey, out var byName))
            {
                byName = [];
                overridesByBaseName[nameKey] = byName;
            }
            byName.Add(implId);
        }

        foreach (var (key, info) in typeInfosByKey)
        {
            if (!methodsByType.TryGetValue(key, out var implMethods)) continue;
            var ancestors = new HashSet<string>(StringComparer.Ordinal);
            var walk = new Queue<string>();
            foreach (var p in info.BaseAndInterfaces)
                if (ancestors.Add(p)) walk.Enqueue(p);
            while (walk.Count > 0)
            {
                var current = walk.Dequeue();
                if (!typeInfos.TryGetValue(current, out var parentInfo)) continue;
                foreach (var next in parentInfo.BaseAndInterfaces)
                    if (ancestors.Add(next)) walk.Enqueue(next);
            }
            foreach (var parent in ancestors)
            {
                foreach (var method in implMethods)
                {
                    if (!method.Attributes.HasFlag(MethodAttributes.Virtual)) continue;
                    AddOverride(parent, method.Id.Name, method.Id.ParameterSignature, method.Id);
                }
            }
        }
        foreach (var (declared, body) in explicitOverrides)
            AddOverride(declared.Type, declared.Name, declared.ParameterSignature, body);

        while (queue.Count > 0)
        {
            var currentId = queue.Dequeue();
            if (!graph.Methods.TryGetValue(currentId, out var node)) continue;

            foreach (var callee in node.Callees)
                Enqueue(callee);

            if (overridesByBaseMethod.TryGetValue((currentId.Type, currentId.Name, currentId.ParameterSignature), out var impls))
            {
                foreach (var impl in impls)
                    Enqueue(impl);
            }

            if (currentId.ParameterSignature.Contains('!', StringComparison.Ordinal)
                && overridesByBaseName.TryGetValue((currentId.Type, currentId.Name), out var genericImpls))
            {
                foreach (var impl in genericImpls)
                    if (GenericSignatureMatches(currentId.ParameterSignature, impl.ParameterSignature))
                        Enqueue(impl);
            }
        }

        var results = new List<UnreachableMethod>();
        foreach (var node in graph.Methods.Values
            .Where(m => !m.IsCompilerGenerated && m.HasBody && !reachable.Contains(m.Id))
            .Where(m => !generatedTypes.Contains((m.Id.Assembly, m.Id.Type))
                && !generatedAccessors.Contains(m.Id)
                && !m.CustomAttributes.Contains("System.Runtime.CompilerServices.CompilerGeneratedAttribute")
                && !m.CustomAttributes.Contains("System.CodeDom.Compiler.GeneratedCodeAttribute"))
            .Where(m => m.Id.Name is not (".cctor" or "Finalize" or "<Clone>$"))
            .Where(m => !m.Attributes.HasFlag(MethodAttributes.Virtual))
            .Where(m => MatchesTypeFilter(m.Id.Type, typeFilter))
            .OrderBy(m => m.Id.Assembly, StringComparer.Ordinal)
            .ThenBy(m => m.Id.Type, StringComparer.Ordinal)
            .ThenBy(m => m.Id.Name, StringComparer.Ordinal)
            .ThenBy(m => m.Id.ParameterSignature, StringComparer.Ordinal))
        {
            var access = node.Attributes & MethodAttributes.MemberAccessMask;
            var visibility = access switch
            {
                MethodAttributes.Private => "private",
                MethodAttributes.Assembly => "internal",
                MethodAttributes.FamANDAssem => "private-protected",
                MethodAttributes.Family => "protected",
                MethodAttributes.FamORAssem => "protected-internal",
                MethodAttributes.Public => "public-in-nonpublic-type",
                _ => "non-public"
            };
            results.Add(new(node.Id.Assembly, node.Id.Type, node.Id.Name, node.Id.FullDisplayName, node.Token, visibility));
        }

        return results;
    }

    internal static bool GenericSignatureMatches(string templateSig, string concreteSig)
    {
        if (string.Equals(templateSig, concreteSig, StringComparison.Ordinal)) return true;
        var (templatePrefix, templateArgs) = SplitGenericArityPrefix(templateSig);
        var (concretePrefix, concreteArgs) = SplitGenericArityPrefix(concreteSig);
        if (!string.Equals(templatePrefix, concretePrefix, StringComparison.Ordinal)) return false;

        var tParams = SplitTopLevel(templateArgs);
        var cParams = SplitTopLevel(concreteArgs);
        if (tParams.Count != cParams.Count) return false;

        var bindings = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < tParams.Count; i++)
            if (!TypeMatches(tParams[i], cParams[i], bindings))
                return false;
        return true;
    }

    private static (string Prefix, string Args) SplitGenericArityPrefix(string sig)
    {
        if (sig.StartsWith('<') && sig.IndexOf(">:", StringComparison.Ordinal) is var end and > 0)
            return (sig[..(end + 2)], sig[(end + 2)..]);
        return ("", sig);
    }

    private static List<string> SplitTopLevel(string text)
    {
        if (text.Length == 0) return [];
        List<string> parts = [];
        var depth = 0;
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            switch (text[i])
            {
                case '<': depth++; break;
                case '>': depth--; break;
                case ',' when depth == 0:
                    parts.Add(text[start..i]);
                    start = i + 1;
                    break;
            }
        }
        parts.Add(text[start..]);
        return parts;
    }

    private static bool TypeMatches(string template, string concrete, Dictionary<string, string> bindings)
    {
        if (string.Equals(template, concrete, StringComparison.Ordinal)) return true;
        if (template.Length >= 2 && template[0] == '!' && template[1] != '!')
        {
            if (bindings.TryGetValue(template, out var bound))
                return string.Equals(bound, concrete, StringComparison.Ordinal);
            bindings[template] = concrete;
            return true;
        }
        foreach (var suffix in (ReadOnlySpan<string>)["[]", "&", "*"])
        {
            if (template.EndsWith(suffix, StringComparison.Ordinal))
                return concrete.EndsWith(suffix, StringComparison.Ordinal)
                    && TypeMatches(template[..^suffix.Length], concrete[..^suffix.Length], bindings);
        }
        var tOpen = template.IndexOf('<');
        if (tOpen > 0 && template.EndsWith('>'))
        {
            var cOpen = concrete.IndexOf('<');
            if (cOpen != tOpen || !concrete.EndsWith('>')
                || !template.AsSpan(0, tOpen).SequenceEqual(concrete.AsSpan(0, cOpen)))
                return false;
            var tArgs = SplitTopLevel(template[(tOpen + 1)..^1]);
            var cArgs = SplitTopLevel(concrete[(cOpen + 1)..^1]);
            if (tArgs.Count != cArgs.Count) return false;
            for (var i = 0; i < tArgs.Count; i++)
                if (!TypeMatches(tArgs[i], cArgs[i], bindings))
                    return false;
            return true;
        }
        return false;
    }

    private static (IReadOnlyList<CaptiveDependency> Captive, IReadOnlyList<DependencyCycle> Cycles) AnalyzeDiWiring(
        Dictionary<string, TypeShapeInfo> typeInfos,
        IReadOnlyList<DiRegistration> registrations,
        string? typeFilter)
    {
        // Map service type -> registered implementations & lifetimes.
        var regsByService = new Dictionary<string, List<DiRegistration>>(StringComparer.Ordinal);
        foreach (var reg in registrations)
        {
            if (!regsByService.TryGetValue(reg.ServiceType, out var list))
            {
                list = [];
                regsByService[reg.ServiceType] = list;
            }
            if (!list.Any(r => r.ImplementationType == reg.ImplementationType && r.Lifetime == reg.Lifetime))
                list.Add(reg);
        }

        // Constructor graph over concrete types (resolving service parameters via DI registrations when known).
        var ctorEdges = new List<(string From, string To)>();
        var ctorNodes = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (typeName, info) in typeInfos)
        {
            if (info.IsAbstractOrInterface || info.Constructors.Count == 0) continue;
            ctorNodes.Add(typeName);
            // Select the constructor with the most parameters (standard DI greedy constructor selection).
            var selectedCtor = info.Constructors.OrderByDescending(c => c.Count).First();
            foreach (var (paramType, elementType) in selectedCtor)
            {
                var dep = elementType ?? paramType;
                if (regsByService.TryGetValue(dep, out var impls)
                    || regsByService.TryGetValue(StripGenericArgs(dep), out impls))
                {
                    foreach (var impl in impls)
                    {
                        var implNode = ResolveTypeNode(typeInfos, impl.ImplementationType);
                        ctorNodes.Add(implNode);
                        ctorEdges.Add((typeName, implNode));
                    }
                }
                else if (TryGetTypeInfo(typeInfos, dep, out _))
                {
                    var depNode = ResolveTypeNode(typeInfos, dep);
                    ctorNodes.Add(depNode);
                    ctorEdges.Add((typeName, depNode));
                }
            }
        }

        var cycles = LayersInspector.FindCycles("constructor", ctorNodes, ctorEdges)
            .Where(c => c.Nodes.Any(n => MatchesTypeFilter(n, typeFilter)))
            .ToArray();

        // Captive dependency BFS from each registered Singleton.
        var captives = new List<CaptiveDependency>();
        var seenCaptives = new HashSet<(string SingletonImpl, string CapturedService, string CapturedLifetime)>();

        foreach (var singleton in registrations
            .Where(r => r.Lifetime == "singleton")
            .Where(r => MatchesTypeFilter(r.ImplementationType, typeFilter) || MatchesTypeFilter(r.ServiceType, typeFilter))
            .OrderBy(r => r.ServiceType, StringComparer.Ordinal)
            .ThenBy(r => r.ImplementationType, StringComparer.Ordinal))
        {
            var visited = new HashSet<string>(StringComparer.Ordinal) { singleton.ImplementationType };
            var queue = new Queue<(string ImplType, IReadOnlyList<string> Chain)>();
            queue.Enqueue((singleton.ImplementationType, [singleton.ImplementationType]));

            while (queue.Count > 0)
            {
                var (currentImpl, chain) = queue.Dequeue();
                if (!TryGetTypeInfo(typeInfos, currentImpl, out var info) || info.Constructors.Count == 0) continue;
                var selectedCtor = info.Constructors.OrderByDescending(c => c.Count).First();

                foreach (var (paramType, elementType) in selectedCtor)
                {
                    var depService = elementType ?? paramType;
                    if (regsByService.TryGetValue(depService, out var depRegs)
                        || regsByService.TryGetValue(StripGenericArgs(depService), out depRegs))
                    {
                        foreach (var depReg in depRegs)
                        {
                            string[] nextChain = [.. chain, depReg.ServiceType == depReg.ImplementationType
                                ? depReg.ImplementationType
                                : $"{depReg.ServiceType} ({depReg.ImplementationType})"];

                            if (depReg.Lifetime is "scoped" or "transient")
                            {
                                if (seenCaptives.Add((singleton.ImplementationType, depReg.ServiceType, depReg.Lifetime)))
                                {
                                    captives.Add(new(singleton.ServiceType, singleton.ImplementationType,
                                        depReg.ServiceType, depReg.Lifetime, nextChain));
                                }
                            }
                            else if (visited.Add(depReg.ImplementationType))
                            {
                                queue.Enqueue((depReg.ImplementationType, nextChain));
                            }
                        }
                    }
                    else if (TryGetTypeInfo(typeInfos, depService, out _) && visited.Add(depService))
                    {
                        queue.Enqueue((depService, [.. chain, depService]));
                    }
                }
            }
        }

        return (captives.OrderBy(c => c.SingletonImplementation, StringComparer.Ordinal)
            .ThenBy(c => c.CapturedService, StringComparer.Ordinal).ToArray(), cycles);
    }

    private static IReadOnlyList<DecoratorShape> DetectDecorators(
        Dictionary<string, TypeShapeInfo> typeInfos,
        Dictionary<string, Dictionary<string, HashSet<string>>> delegatedCallsByType,
        string? typeFilter)
    {
        var decorators = new List<DecoratorShape>();
        foreach (var (typeName, info) in typeInfos.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            if (info.IsAbstractOrInterface || !MatchesTypeFilter(typeName, typeFilter)) continue;
            if (!delegatedCallsByType.TryGetValue(typeName, out var callsByTarget)) continue;

            foreach (var parent in info.BaseAndInterfaces.Distinct(StringComparer.Ordinal).OrderBy(p => p, StringComparer.Ordinal))
            {
                if (!callsByTarget.TryGetValue(parent, out var delegated) || delegated.Count == 0) continue;

                // Match direct field (decorator) or collection field (composite) of the same parent/interface type.
                var directField = info.InstanceFields.FirstOrDefault(f => StripGenericArgs(f.FieldType) == parent);
                var compositeField = directField.Name is null
                    ? info.InstanceFields.FirstOrDefault(f => f.ElementType is not null && StripGenericArgs(f.ElementType) == parent)
                    : default;

                var matchedField = directField.Name is not null ? directField : compositeField;
                if (matchedField.Name is null) continue;

                var kind = directField.Name is not null ? "decorator" : "composite";
                var acceptedInCtor = info.Constructors.Any(ctor => ctor.Any(p =>
                    kind == "decorator"
                        ? StripGenericArgs(p.ParamType) == parent
                        : p.ElementType is not null && StripGenericArgs(p.ElementType) == parent));
                if (!acceptedInCtor) continue;

                decorators.Add(new(info.Assembly, typeName, parent, kind, matchedField.Name,
                    delegated.OrderBy(m => m, StringComparer.Ordinal).ToArray()));
            }
        }
        return decorators;
    }

    private static string? TryParseDiLifetime(string methodName)
    {
        if (methodName.StartsWith("AddSingleton", StringComparison.Ordinal) || methodName.StartsWith("TryAddSingleton", StringComparison.Ordinal))
            return "singleton";
        if (methodName.StartsWith("AddScoped", StringComparison.Ordinal) || methodName.StartsWith("TryAddScoped", StringComparison.Ordinal))
            return "scoped";
        if (methodName.StartsWith("AddTransient", StringComparison.Ordinal) || methodName.StartsWith("TryAddTransient", StringComparison.Ordinal))
            return "transient";
        return null;
    }

    private static bool IsExternallyAccessible(MetadataReader reader, TypeDefinitionHandle handle)
    {
        var current = handle;
        while (!current.IsNil)
        {
            var def = reader.GetTypeDefinition(current);
            var visibility = def.Attributes & TypeAttributes.VisibilityMask;
            if (visibility is not (TypeAttributes.Public or TypeAttributes.NestedPublic or TypeAttributes.NestedFamily or TypeAttributes.NestedFamORAssem))
                return false;
            current = def.GetDeclaringType();
        }
        return true;
    }

    private static bool MatchesTypeFilter(string typeName, string? filter)
        => filter is null || FileSystemName.MatchesSimpleExpression(filter, typeName, ignoreCase: false);

    private static bool MatchesAny(string value, IReadOnlyList<string> patterns)
        => patterns.Any(p => FileSystemName.MatchesSimpleExpression(p, value, ignoreCase: false));

    private static bool TryGetTypeInfo(
        Dictionary<string, TypeShapeInfo> typeInfos,
        string typeName,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out TypeShapeInfo? info)
        => typeInfos.TryGetValue(typeName, out info) || typeInfos.TryGetValue(StripGenericArgs(typeName), out info);

    private static string ResolveTypeNode(Dictionary<string, TypeShapeInfo> typeInfos, string typeName)
    {
        if (typeInfos.ContainsKey(typeName)) return typeName;
        var bare = StripGenericArgs(typeName);
        return typeInfos.ContainsKey(bare) ? bare : typeName;
    }

    private static string StripGenericArgs(string name)
    {
        if (!name.EndsWith('>')) return name;
        var depth = 0;
        for (var i = name.Length - 1; i >= 0; i--)
        {
            if (name[i] == '>') depth++;
            else if (name[i] == '<' && --depth == 0) return name[..i];
        }
        return name;
    }

    private static string ExtractTypeFromCaller(string caller)
    {
        var dot = caller.LastIndexOf('.');
        return dot > 0 ? caller[..dot] : caller;
    }

    private static bool HasGeneratedCodeInTypeChain(MetadataReader reader, MetadataNames names, TypeDefinitionHandle handle)
    {
        var current = handle;
        while (!current.IsNil)
        {
            var def = reader.GetTypeDefinition(current);
            if (HasGeneratedAttribute(reader, names, def.GetCustomAttributes()))
                return true;
            current = def.GetDeclaringType();
        }
        return false;
    }

    private static void CollectGeneratedAccessors(
        MetadataReader reader,
        MetadataNames names,
        TypeDefinition typeDef,
        HashSet<MethodId> generatedAccessors)
    {
        foreach (var propHandle in typeDef.GetProperties())
        {
            var prop = reader.GetPropertyDefinition(propHandle);
            if (!HasGeneratedAttribute(reader, names, prop.GetCustomAttributes())) continue;
            var accessors = prop.GetAccessors();
            if (!accessors.Getter.IsNil && CallGraphBuilder.TryResolveMethodId(reader, names, accessors.Getter, out var getterId))
                generatedAccessors.Add(getterId);
            if (!accessors.Setter.IsNil && CallGraphBuilder.TryResolveMethodId(reader, names, accessors.Setter, out var setterId))
                generatedAccessors.Add(setterId);
        }

        foreach (var eventHandle in typeDef.GetEvents())
        {
            var ev = reader.GetEventDefinition(eventHandle);
            if (!HasGeneratedAttribute(reader, names, ev.GetCustomAttributes())) continue;
            var accessors = ev.GetAccessors();
            if (!accessors.Adder.IsNil && CallGraphBuilder.TryResolveMethodId(reader, names, accessors.Adder, out var adderId))
                generatedAccessors.Add(adderId);
            if (!accessors.Remover.IsNil && CallGraphBuilder.TryResolveMethodId(reader, names, accessors.Remover, out var removerId))
                generatedAccessors.Add(removerId);
            if (!accessors.Raiser.IsNil && CallGraphBuilder.TryResolveMethodId(reader, names, accessors.Raiser, out var raiserId))
                generatedAccessors.Add(raiserId);
        }
    }

    private static bool HasGeneratedAttribute(MetadataReader reader, MetadataNames names, CustomAttributeHandleCollection attributes)
    {
        foreach (var handle in attributes)
        {
            var typeName = names.Method(reader.GetCustomAttribute(handle).Constructor).Type;
            if (typeName is "System.CodeDom.Compiler.GeneratedCodeAttribute"
                or "System.Runtime.CompilerServices.CompilerGeneratedAttribute")
            {
                return true;
            }
        }
        return false;
    }

    private readonly record struct DecodedType(string Name, string? ElementName);

    private sealed class TypeArgSignatureProvider(MetadataNames names) : ISignatureTypeProvider<DecodedType, object?>
    {
        private static readonly HashSet<string> CollectionWrappers = new(StringComparer.Ordinal)
        {
            "System.Collections.Generic.IEnumerable`1",
            "System.Collections.Generic.IReadOnlyList`1",
            "System.Collections.Generic.IReadOnlyCollection`1",
            "System.Collections.Generic.IList`1",
            "System.Collections.Generic.ICollection`1",
            "System.Collections.Generic.List`1",
            "System.Collections.Immutable.ImmutableArray`1"
        };

        public DecodedType GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind)
            => new(names.GetTypeFromDefinition(reader, handle, rawTypeKind), null);

        public DecodedType GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind)
            => new(names.GetTypeFromReference(reader, handle, rawTypeKind), null);

        public DecodedType GetTypeFromSpecification(MetadataReader reader, object? genericContext, TypeSpecificationHandle handle, byte rawTypeKind)
            => reader.GetTypeSpecification(handle).DecodeSignature(this, genericContext);

        public DecodedType GetGenericInstantiation(DecodedType genericType, ImmutableArray<DecodedType> typeArguments)
        {
            var formatted = $"{genericType.Name}<{string.Join(",", typeArguments.Select(a => a.Name))}>";
            return CollectionWrappers.Contains(genericType.Name) && typeArguments.Length == 1
                ? new(formatted, typeArguments[0].Name)
                : new(formatted, null);
        }

        public DecodedType GetSZArrayType(DecodedType elementType) => new(elementType.Name + "[]", elementType.Name);
        public DecodedType GetArrayType(DecodedType elementType, ArrayShape shape)
            => new($"{elementType.Name}[{new string(',', Math.Max(0, shape.Rank - 1))}]", elementType.Name);
        public DecodedType GetByReferenceType(DecodedType elementType) => new(elementType.Name + "&", elementType.ElementName);
        public DecodedType GetFunctionPointerType(MethodSignature<DecodedType> signature) => new("method-pointer", null);
        public DecodedType GetGenericMethodParameter(object? genericContext, int index) => new("!!" + index, null);
        public DecodedType GetGenericTypeParameter(object? genericContext, int index) => new("!" + index, null);
        public DecodedType GetModifiedType(DecodedType modifier, DecodedType unmodifiedType, bool isRequired) => unmodifiedType;
        public DecodedType GetPinnedType(DecodedType elementType) => elementType;
        public DecodedType GetPointerType(DecodedType elementType) => new(elementType.Name + "*", null);
        public DecodedType GetPrimitiveType(PrimitiveTypeCode typeCode) => new(typeCode.ToString(), null);
    }
}
