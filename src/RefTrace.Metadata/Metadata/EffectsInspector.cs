using System.IO.Enumeration;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using RefTrace.Core;

namespace RefTrace.Metadata;

public static class EffectsInspector
{
    public const string CatalogVersion = "1";

    public static IReadOnlyList<string> Categories { get; } =
    [
        "async-void",
        "environment",
        "filesystem",
        "locking",
        "mutable-static",
        "network",
        "non-determinism",
        "process",
        "reflection",
        "sync-over-async",
        "unsafe"
    ];

    private static readonly HashSet<string> ValidCategories = new(Categories, StringComparer.Ordinal);

    public static EffectsReport Read(
        IReadOnlyList<string> paths,
        string? typeFilter = null,
        string? methodFilter = null,
        IReadOnlyList<string>? forbidCategories = null,
        bool directOnly = false)
    {
        if (paths.Count == 0)
            throw new InspectionException("invalid-argument", "Specify at least one managed DLL or EXE.");
        var forbidden = ValidateCategories(forbidCategories);
        var opened = new List<(FileStream Stream, string Path)>(paths.Count);
        try
        {
            foreach (var path in paths)
            {
                var fullPath = Path.GetFullPath(path);
                opened.Add((File.OpenRead(fullPath), fullPath));
            }
            return ReadCore(opened.Select(item => ((Stream)item.Stream, item.Path)).ToArray(),
                typeFilter, methodFilter, forbidden, directOnly);
        }
        finally
        {
            foreach (var item in opened) item.Stream.Dispose();
        }
    }

    public static EffectsReport Read(
        IReadOnlyList<(Stream Stream, string SourcePath)> inputs,
        string? typeFilter = null,
        string? methodFilter = null,
        IReadOnlyList<string>? forbidCategories = null,
        bool directOnly = false)
    {
        if (inputs.Count == 0)
            throw new InspectionException("invalid-argument", "Specify at least one managed DLL or EXE.");
        return ReadCore(inputs, typeFilter, methodFilter, ValidateCategories(forbidCategories), directOnly);
    }

    private static string[] ValidateCategories(IReadOnlyList<string>? forbidCategories)
    {
        if (forbidCategories is null || forbidCategories.Count == 0) return [];
        var normalized = new List<string>(forbidCategories.Count);
        foreach (var raw in forbidCategories)
        {
            var category = raw.Trim();
            if (!ValidCategories.Contains(category))
                throw new InspectionException("invalid-argument",
                    $"Unknown effect category '{raw}'. Valid categories: {string.Join(", ", Categories)}.");
            if (!normalized.Contains(category, StringComparer.Ordinal))
                normalized.Add(category);
        }
        return [.. normalized.OrderBy(c => c, StringComparer.Ordinal)];
    }

    private static EffectsReport ReadCore(
        IReadOnlyList<(Stream Stream, string SourcePath)> inputs,
        string? typeFilter,
        string? methodFilter,
        string[] forbidden,
        bool directOnly)
    {
        // Rewind seekable streams after building the call graph so direct-effect scanning can resolve tokens per PE.
        var graph = CallGraphBuilder.Build(inputs);
        var directByMethod = new Dictionary<MethodId, List<DirectEffect>>();

        foreach (var (id, node) in graph.Methods)
        {
            var list = new List<DirectEffect>();
            if (node.IsAsyncVoid)
            {
                list.Add(new("async-void", id.DisplayName, node.Token, 0, "MethodSignature",
                    id.Assembly, id.Type, id.Name, "Async method returns void; unhandled exceptions cannot be awaited by callers."));
            }
            if (node.Attributes.HasFlag(MethodAttributes.PinvokeImpl))
            {
                list.Add(new("unsafe", id.DisplayName, node.Token, 0, "PInvoke",
                    id.Assembly, id.Type, id.Name, "Declares a P/Invoke native call."));
            }
            else if (node.HasPointerSignature)
            {
                list.Add(new("unsafe", id.DisplayName, node.Token, 0, "MethodSignature",
                    id.Assembly, id.Type, id.Name, "Method signature uses an unmanaged pointer type."));
            }
            foreach (var body in node.Bodies)
            {
                if (body.HasPointerLocals)
                {
                    list.Add(new("unsafe", body.CallerLocation, body.CallerToken, 0, "LocalSignature",
                        id.Assembly, id.Type, id.Name, "Method declares an unmanaged pointer local variable."));
                }
            }
            if (list.Count > 0) directByMethod[id] = list;
        }

        // Second pass over each PE's metadata tables to classify IL tokens from already-decoded CallGraphMethod.Bodies.
        var byAssembly = graph.Methods.Values.GroupBy(m => m.Id.Assembly, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal);

        foreach (var (stream, _) in inputs)
        {
            if (stream.CanSeek) stream.Position = 0;
            using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
            var reader = pe.GetMetadataReader();
            var names = new MetadataNames(reader);
            if (!byAssembly.TryGetValue(names.AssemblyName, out var assemblyMethods)) continue;

            foreach (var node in assemblyMethods)
            {
                foreach (var body in node.Bodies)
                {
                    foreach (var ins in body.Instructions)
                    {
                        if (ins.Kind == IlOperandKind.Unsafe)
                        {
                            AddDirect(directByMethod, node.Id, new("unsafe", body.CallerLocation, body.CallerToken,
                                ins.Offset, ins.Instruction.ToString(), node.Id.Assembly, node.Id.Type, node.Id.Name,
                                $"Executes unmanaged memory opcode {ins.Instruction}."));
                            continue;
                        }
                        if (ins.Kind == IlOperandKind.Field && ins.Instruction is ILOpCode.Stsfld or ILOpCode.Ldsflda)
                        {
                            var fieldHandle = MetadataTokens.EntityHandle(ins.Token);
                            var field = names.Field(fieldHandle);
                            if (!field.IsInitOnly && !IsCompilerGeneratedStaticCache(field.Type, field.Name))
                            {
                                AddDirect(directByMethod, node.Id, new("mutable-static", body.CallerLocation, body.CallerToken,
                                    ins.Offset, ins.Instruction.ToString(), field.Assembly, field.Type, field.Name,
                                    ins.Instruction == ILOpCode.Stsfld
                                        ? "Writes to a non-initonly static field."
                                        : "Takes the address of a non-initonly static field."));
                            }
                            continue;
                        }
                        if (ins.Kind != IlOperandKind.Method) continue;

                        var target = names.Method(MetadataTokens.EntityHandle(ins.Token));
                        var classified = ClassifyCall(target.Assembly, target.Type, target.Member, body.IsStateMachineBody);
                        if (classified is null) continue;
                        AddDirect(directByMethod, node.Id, new(classified.Value.Category, body.CallerLocation, body.CallerToken,
                            ins.Offset, ins.Instruction.ToString(), target.Assembly, target.Type, target.Member, classified.Value.Reason));
                    }
                }
            }
        }

        // Propagate effects via reverse BFS from direct-effect methods to compute shortest witness paths.
        var findingsByMethod = new Dictionary<MethodId, Dictionary<string, MethodEffectFinding>>();
        foreach (var (methodId, directs) in directByMethod)
        {
            var perCategory = new Dictionary<string, MethodEffectFinding>(StringComparer.Ordinal);
            foreach (var direct in directs
                .OrderBy(d => d.Category, StringComparer.Ordinal)
                .ThenBy(d => d.IlOffset)
                .ThenBy(d => d.TargetType, StringComparer.Ordinal)
                .ThenBy(d => d.TargetMember, StringComparer.Ordinal))
            {
                perCategory.TryAdd(direct.Category, new(direct.Category, true, [methodId.DisplayName], direct));
            }
            findingsByMethod[methodId] = perCategory;
        }

        if (!directOnly)
        {
            foreach (var category in Categories)
            {
                var queue = new Queue<(MethodId Node, MethodEffectFinding Finding)>();
                foreach (var (methodId, map) in findingsByMethod.OrderBy(kv => kv.Key.FullDisplayName, StringComparer.Ordinal))
                {
                    if (map.TryGetValue(category, out var directFinding))
                        queue.Enqueue((methodId, directFinding));
                }

                while (queue.Count > 0)
                {
                    var (currentId, currentFinding) = queue.Dequeue();
                    if (!graph.Methods.TryGetValue(currentId, out var currentNode)) continue;

                    foreach (var callerId in currentNode.Callers.OrderBy(c => c.FullDisplayName, StringComparer.Ordinal))
                    {
                        if (!findingsByMethod.TryGetValue(callerId, out var callerMap))
                        {
                            callerMap = new(StringComparer.Ordinal);
                            findingsByMethod[callerId] = callerMap;
                        }
                        if (callerMap.ContainsKey(category)) continue;

                        string[] witness = [callerId.DisplayName, .. currentFinding.WitnessPath];
                        var propagated = new MethodEffectFinding(category, false, witness, currentFinding.Evidence);
                        callerMap[category] = propagated;
                        queue.Enqueue((callerId, propagated));
                    }
                }
            }
        }

        var forbiddenSet = new HashSet<string>(forbidden, StringComparer.Ordinal);
        var summaries = new List<MethodEffectSummary>();
        var violations = new List<EffectViolation>();

        foreach (var node in graph.Methods.Values
            .Where(m => !m.IsCompilerGenerated && (m.Bodies.Count > 0 || m.IsAsyncVoid || m.Attributes.HasFlag(MethodAttributes.PinvokeImpl)))
            .Where(m => MatchesFilter(m.Id.Type, typeFilter) && MatchesFilter(m.Id.Name, methodFilter))
            .OrderBy(m => m.Id.Assembly, StringComparer.Ordinal)
            .ThenBy(m => m.Id.Type, StringComparer.Ordinal)
            .ThenBy(m => m.Id.Name, StringComparer.Ordinal)
            .ThenBy(m => m.Id.ParameterSignature, StringComparer.Ordinal))
        {
            var findings = findingsByMethod.TryGetValue(node.Id, out var map)
                ? map.Values.OrderBy(f => f.Category, StringComparer.Ordinal).ToArray()
                : [];
            var directCats = findings.Where(f => f.IsDirect).Select(f => f.Category).ToArray();
            var transitiveCats = findings.Where(f => !f.IsDirect).Select(f => f.Category).ToArray();
            var pure = findings.Length == 0;

            summaries.Add(new(node.Id.Assembly, node.Id.Type, node.Id.Name, node.Id.FullDisplayName,
                node.Token, pure, directCats, transitiveCats, findings));

            foreach (var finding in findings)
            {
                if (!forbiddenSet.Contains(finding.Category)) continue;
                violations.Add(new(finding.Category, node.Id.Assembly, node.Id.Type, node.Id.Name,
                    node.Id.FullDisplayName, finding.IsDirect, finding.WitnessPath, finding.Evidence));
            }
        }

        return new(graph.SourcePaths, graph.Assemblies, summaries.Count, graph.MethodBodiesScanned,
            CatalogVersion, directOnly, violations.Count == 0, forbidden, summaries, violations,
            ["Static IL call-graph effect catalog across the scanned assemblies only; presence does not prove runtime execution.",
             "No catalogued effects observed ('pureInScannedAssemblies: true') does not exclude side effects behind virtual/interface dispatch, delegates to external assemblies, or reflection.",
             "Compiler-generated async/iterator state machines are folded into their declaring methods; Roslyn's awaiter GetResult() glue inside MoveNext is excluded from sync-over-async."]);
    }

    private static void AddDirect(Dictionary<MethodId, List<DirectEffect>> map, MethodId id, DirectEffect effect)
    {
        if (!map.TryGetValue(id, out var list))
        {
            list = [];
            map[id] = list;
        }
        list.Add(effect);
    }

    private static bool MatchesFilter(string value, string? pattern)
        => pattern is null || FileSystemName.MatchesSimpleExpression(pattern, value, ignoreCase: false);

    private static bool IsCompilerGeneratedStaticCache(string declaringType, string fieldName)
        => declaringType.Contains("+<>", StringComparison.Ordinal)
           || declaringType.StartsWith("<>", StringComparison.Ordinal)
           || declaringType.StartsWith("<PrivateImplementationDetails>", StringComparison.Ordinal)
           || fieldName.StartsWith("<>", StringComparison.Ordinal);

    internal static (string Category, string Reason)? ClassifyCall(string assembly, string type, string member, bool isStateMachineBody)
    {
        if (ReflectionInspector.Classify(assembly, type, member) is { } reflection)
            return ("reflection", reflection.Reason);

        if (type is "System.IO.File" or "System.IO.Directory" or "System.IO.FileStream" or "System.IO.FileInfo"
                or "System.IO.DirectoryInfo" or "System.IO.FileSystemWatcher" or "System.IO.DriveInfo" or "System.IO.RandomAccess"
            || (type == "System.IO.Path" && member == "GetTempFileName"))
            return ("filesystem", $"Calls filesystem API {type}.{member}.");

        if (type is "System.Net.Http.HttpClient" or "System.Net.Http.SocketsHttpHandler" or "System.Net.Http.HttpMessageInvoker"
                or "System.Net.Dns" or "System.Net.HttpListener" or "System.Net.Mail.SmtpClient"
                or "System.Net.NetworkInformation.Ping" or "System.Net.NetworkInformation.NetworkInterface"
            || type.StartsWith("System.Net.Sockets.", StringComparison.Ordinal)
            || type.StartsWith("System.Net.WebSockets.", StringComparison.Ordinal))
            return ("network", $"Calls network API {type}.{member}.");

        if ((type == "System.Diagnostics.Process" && member is "Start" or "Kill" or "GetProcesses" or "GetProcessesByName" or "GetCurrentProcess")
            || (type == "System.Environment" && member is "Exit" or "FailFast" or "SetEnvironmentVariable"))
            return ("process", $"Calls process-control API {type}.{member}.");

        if (type == "System.Console"
            || (type == "System.Environment" && member is "GetEnvironmentVariable" or "GetEnvironmentVariables"
                or "ExpandEnvironmentVariables" or "GetFolderPath" or "get_CurrentDirectory" or "set_CurrentDirectory"
                or "get_CommandLine" or "GetCommandLineArgs" or "get_MachineName" or "get_UserName")
            || (type == "System.IO.Path" && member == "GetTempPath"))
            return ("environment", $"Reads or writes host environment/console via {type}.{member}.");

        if ((type == "System.DateTime" && member is "get_Now" or "get_UtcNow" or "get_Today")
            || (type == "System.DateTimeOffset" && member is "get_Now" or "get_UtcNow")
            || (type == "System.TimeProvider" && member == "get_System")
            || (type == "System.Guid" && member is "NewGuid" or "CreateVersion7")
            || type == "System.Random"
            || type == "System.Security.Cryptography.RandomNumberGenerator"
            || (type == "System.Diagnostics.Stopwatch" && member == "GetTimestamp")
            || (type == "System.Environment" && member is "get_TickCount" or "get_TickCount64"))
            return ("non-determinism", $"Reads wall clock or randomness via {type}.{member}.");

        if ((type == "System.Threading.Monitor" && member is "Enter" or "TryEnter" or "Wait" or "Pulse" or "PulseAll")
            || (type == "System.Threading.Lock" && member is "Enter" or "TryEnter" or "EnterScope")
            || (type == "System.Threading.SemaphoreSlim" && member is "Wait" or "WaitAsync")
            || type is "System.Threading.ReaderWriterLockSlim" or "System.Threading.Mutex" or "System.Threading.SpinLock" or "System.Threading.Interlocked")
            return ("locking", $"Uses synchronization primitive {type}.{member}.");

        if (!isStateMachineBody && (
            (type == "System.Threading.Tasks.Task" && member is "Wait" or "WaitAll" or "WaitAny")
            || (type is "System.Threading.Tasks.Task`1" or "System.Threading.Tasks.ValueTask`1" && member == "get_Result")
            || (type is "System.Runtime.CompilerServices.TaskAwaiter"
                    or "System.Runtime.CompilerServices.TaskAwaiter`1"
                    or "System.Runtime.CompilerServices.ValueTaskAwaiter"
                    or "System.Runtime.CompilerServices.ValueTaskAwaiter`1"
                    or "System.Runtime.CompilerServices.ConfiguredTaskAwaitable+ConfiguredTaskAwaiter"
                    or "System.Runtime.CompilerServices.ConfiguredTaskAwaitable`1+ConfiguredTaskAwaiter"
                    or "System.Runtime.CompilerServices.ConfiguredValueTaskAwaitable+ConfiguredValueTaskAwaiter"
                    or "System.Runtime.CompilerServices.ConfiguredValueTaskAwaitable`1+ConfiguredValueTaskAwaiter"
                && member == "GetResult")))
            return ("sync-over-async", $"Blocks synchronously on an async operation via {type}.{member}.");

        if (type is "System.Runtime.CompilerServices.Unsafe" or "System.Runtime.InteropServices.Marshal"
            or "System.Runtime.InteropServices.NativeMemory")
            return ("unsafe", $"Uses low-level unmanaged/unsafe API {type}.{member}.");

        return null;
    }
}
