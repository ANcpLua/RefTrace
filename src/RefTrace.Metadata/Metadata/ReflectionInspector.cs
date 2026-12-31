using System.Globalization;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using RefTrace.Core;

namespace RefTrace.Metadata;

public static class ReflectionInspector
{
    public static ReflectionReport Read(string path)
    {
        var fullPath = Path.GetFullPath(path);
        using var stream = File.OpenRead(fullPath);
        PeMetadata.RequireCode(stream, fullPath);
        return Read(stream, fullPath);
    }

    public static ReflectionReport Read(Stream stream, string sourcePath)
    {
        using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
        return Read(pe, sourcePath);
    }

    internal static ReflectionReport Read(PEReader pe, string sourcePath)
    {
        if (!pe.HasMetadata) throw new InspectionException("unsupported-artifact", "Reflection inspection requires a managed PE with IL; native code alone is not proof of reflection absence.");
        var reader = pe.GetMetadataReader();
        if (!reader.IsAssembly) throw new InspectionException("unsupported-artifact", "Expected an assembly manifest.");
        var names = new MetadataNames(reader);
        var declaredBy = MetadataOwners.StateMachineOwners(reader, names);
        var findings = new List<ReflectionFinding>();
        var (count, generated) = (0, 0);
        foreach (var handle in reader.MethodDefinitions)
        {
            var method = reader.GetMethodDefinition(handle);
            if (method.RelativeVirtualAddress == 0
                || (method.ImplAttributes & MethodImplAttributes.CodeTypeMask) != MethodImplAttributes.IL) continue;
            count++;
            var body = pe.GetMethodBody(method.RelativeVirtualAddress);
            var caller = names.Method(handle);
            var location = caller.Type + "." + caller.Member;
            var declared = declaredBy.GetValueOrDefault(caller.Type);
            foreach (var call in IlReader.Calls(body.GetILContent().AsSpan()))
            {
                var target = names.Method(MetadataTokens.EntityHandle(call.Token));
                var classification = Classify(target.Assembly, target.Type, target.Member);
                if (classification is null) continue;
                // The JSON source generator is there so that a program can be trimmed, and what it writes looks up its own properties.
                if (MetadataOwners.IsFromSourceGenerator(reader, names, method.GetDeclaringType()))
                {
                    generated++;
                    continue;
                }
                findings.Add(new(location, "0x" + MetadataTokens.GetToken(handle).ToString("x8", CultureInfo.InvariantCulture),
                    call.Offset, call.Instruction.ToString(), target.Assembly, target.Type, target.Member,
                    classification.Value.Category, classification.Value.Reason)
                {
                    DeclaredMethod = declared?.QualifiedMethod,
                    DeclaredMethodToken = declared is null ? null : "0x" + MetadataTokens.GetToken(declared.Handle).ToString("x8", CultureInfo.InvariantCulture)
                });
            }
        }
        return new(sourcePath, reader.GetString(reader.GetAssemblyDefinition().Name),
            reader.GetGuid(reader.GetModuleDefinition().Mvid).ToString(), count, "1", findings,
            ["Static IL method-reference catalog (calls and delegate targets); presence does not prove execution, reachability or AOT incompatibility.",
             "Absence does not exclude reflection behind dependencies, delegates, native code, or other APIs.",
             "Calls in types with [GeneratedCode] are counted and not listed; source-level dataflow is not analyzed."]) { GeneratedFindings = generated };
    }

    internal const string AssemblyLoadingCategory = "assembly-loading";

    internal static (string Category, string Reason)? Classify(string assembly, string type, string member)
    {
        if (!(assembly is "mscorlib" or "netstandard" or "System.Private.CoreLib" or "System.Runtime" or "System.Reflection"
            or "System.Reflection.Extensions" or "System.Reflection.TypeExtensions"
            or "System.Reflection.Emit" or "System.Reflection.Emit.ILGeneration" or "System.Reflection.Emit.Lightweight"
            or "System.Linq.Expressions" or "System.Runtime.Loader" or "System.Runtime.Serialization.Formatters")) return null;
        if (type == "System.Reflection.Assembly" && member is "Load" or "LoadFrom" or "LoadFile" or "UnsafeLoadFrom"
            or "ReflectionOnlyLoad" or "ReflectionOnlyLoadFrom")
            return (AssemblyLoadingCategory, "Loads an assembly dynamically; inspect the source and deployment assumptions.");
        if (type == "System.Runtime.Loader.AssemblyLoadContext"
            && member is "LoadFromAssemblyPath" or "LoadFromStream" or "LoadFromNativeImagePath" or "LoadFromAssemblyName")
            return (AssemblyLoadingCategory, "Loads an assembly through an AssemblyLoadContext.");
        if (type == "System.Reflection.Assembly" && member is "GetType" or "GetTypes" or "GetExportedTypes"
            or "GetForwardedTypes" or "get_DefinedTypes" or "get_ExportedTypes")
            return ("reflection-discovery", "Discovers types from an assembly at runtime.");
        if ((type == "System.Reflection.TypeInfo" && member.StartsWith("GetDeclared", StringComparison.Ordinal))
            || (type == "System.Reflection.RuntimeReflectionExtensions" && member.StartsWith("GetRuntime", StringComparison.Ordinal)))
            return ("reflection-discovery", "Discovers runtime members through reflection helper APIs.");
        if ((type is "System.Type" or "System.Reflection.TypeExtensions")
            && (member is "GetType" or "GetTypeFromProgID" or "GetTypeFromCLSID" or "MakeGenericType"
                or "MakeArrayType" or "MakeByRefType" or "MakePointerType" or "InvokeMember" or "GetDefaultMembers"
                || member.StartsWith("GetMethod", StringComparison.Ordinal)
                || member.StartsWith("GetPropert", StringComparison.Ordinal)
                || member.StartsWith("GetField", StringComparison.Ordinal)
                || member.StartsWith("GetMember", StringComparison.Ordinal)
                || member.StartsWith("GetConstructor", StringComparison.Ordinal)
                || member.StartsWith("GetEvent", StringComparison.Ordinal)
                || member.StartsWith("GetNestedType", StringComparison.Ordinal)
                || member.StartsWith("GetInterface", StringComparison.Ordinal)))
            return ("reflection-discovery", "Discovers runtime types or members; preservation depends on dataflow and annotations.");
        if ((type == "System.Activator" && member.StartsWith("CreateInstance", StringComparison.Ordinal))
            || (type == "System.Reflection.Assembly" && member == "CreateInstance")
            || (type == "System.Runtime.CompilerServices.RuntimeHelpers" && member == "GetUninitializedObject")
            || (type == "System.Runtime.Serialization.FormatterServices" && member is "GetUninitializedObject" or "GetSafeUninitializedObject"))
            return ("reflection-activation", "Creates an instance through runtime type information.");
        if ((type == "System.Delegate" && member is "CreateDelegate" or "DynamicInvoke")
            || (type.StartsWith("System.Reflection.", StringComparison.Ordinal)
                && member is "Invoke" or "GetValue" or "SetValue" or "GetValueDirect" or "SetValueDirect"
                    or "MakeGenericMethod" or "CreateDelegate" or "AddEventHandler" or "RemoveEventHandler"))
            return ("reflection-invocation", "Invokes or accesses reflected members; this is a review point, not a compatibility verdict.");
        if (type.StartsWith("System.Reflection.Emit.", StringComparison.Ordinal))
            return ("dynamic-code", "Uses Reflection.Emit APIs; native-code generation generally needs review for Native AOT.");
        if (type.StartsWith("System.Linq.Expressions.", StringComparison.Ordinal) && member is "Compile" or "CompileToMethod")
            return ("expression-compilation", "Compiles an expression; interpreter choices and runtime support require source-level review.");
        return null;
    }
}
