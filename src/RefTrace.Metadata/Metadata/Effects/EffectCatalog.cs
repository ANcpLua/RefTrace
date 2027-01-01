using System.Collections.Immutable;

namespace RefTrace.Metadata;

// What a method touches besides the memory it is handed. CultureRead and HashSeed are reported as environment and
// non-determinism; they are kept apart because a GetHashCode or a record's own ToString answers for them only once
// something calls it.
internal enum EffectKind
{
    AsyncVoid,
    CultureRead,
    Database,
    Environment,
    Filesystem,
    HashSeed,
    Locking,
    MutableStatic,
    Network,
    NonDeterminism,
    Process,
    Reflection,
    SyncOverAsync,
    Unsafe
}

// A null comparison stored in a boolean value: whether a truthy (non-zero) result means Variable is null.
internal readonly record struct NullCheck(int Variable, bool TrueWhenNull);

// An awaiter IsCompleted check stored in a boolean value: whether a truthy result means Variable completed.
internal readonly record struct AwaitedCheck(int Variable, bool TrueWhenCompleted);

// A value on the evaluation stack: which objects it can be, its declared type, and the constant or function it holds.
internal readonly record struct EffectValue(
    int[] Nodes,
    EffectType? Type,
    string? Literal = null,
    EffectMethodReference? Function = null,
    bool FunctionIsVirtual = false,
    bool MayBeNull = false,
    bool IsNullLiteral = false,
    int SourceVariable = -1,
    NullCheck? NullTest = null,
    bool IsAwaited = false,
    AwaitedCheck? AwaitedTest = null)
{
    public static EffectValue None { get; } = new([], null);
    public static EffectValue Of(EffectType? type) => new([], type);
}

internal static class EffectCatalog
{
    public static string CategoryOf(EffectKind kind) => kind switch
    {
        EffectKind.AsyncVoid => "async-void",
        EffectKind.CultureRead or EffectKind.Environment => "environment",
        EffectKind.Database => "database",
        EffectKind.Filesystem => "filesystem",
        EffectKind.HashSeed or EffectKind.NonDeterminism => "non-determinism",
        EffectKind.Locking => "locking",
        EffectKind.MutableStatic => EffectsInspector.MutableStatic,
        EffectKind.Network => "network",
        EffectKind.Process => "process",
        EffectKind.Reflection => "reflection",
        EffectKind.SyncOverAsync => "sync-over-async",
        EffectKind.Unsafe => "unsafe",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown effect kind.")
    };

    // `on` is the type the call is made on: the constrained type of a call on a type argument, else the declaring type.
    public static (EffectKind Kind, string Reason)? Classify(EffectMethodReference called, EffectType on, bool isStateMachineBody)
    {
        var type = on.Name;
        var member = called.Name;
        if (ReflectionInspector.Classify(called.Assembly, type, member) is { } reflection) return (EffectKind.Reflection, reflection.Reason);
        if (IsFilesystem(type, member, called.Parameters)) return (EffectKind.Filesystem, $"Calls filesystem API {type}.{member}.");
        if (IsNetwork(type)) return (EffectKind.Network, $"Calls network API {type}.{member}.");
        if (IsDatabase(type, member)) return (EffectKind.Database, $"Runs against a database via {type}.{member}.");
        if (type == "System.Diagnostics.Process" && member is "Start" or "Kill" or "GetProcesses" or "GetProcessesByName" or "GetCurrentProcess" or "GetProcessById"
            || type == "System.Environment" && member is "Exit" or "FailFast" or "SetEnvironmentVariable" or "set_ExitCode")
            return (EffectKind.Process, $"Calls process-control API {type}.{member}.");
        if (IsEnvironment(type, member, called.Parameters)) return (EffectKind.Environment, $"Reads or writes the host environment, console, log or ambient context via {type}.{member}.");
        if (IsNonDeterministic(type, member, called.Parameters)) return (EffectKind.NonDeterminism, $"Reads the clock, randomness or a timer via {type}.{member}.");
        if (IsLocking(type, member)) return (EffectKind.Locking, $"Uses synchronization primitive {type}.{member}.");
        if (IsExplicitBlockingWait(type, member) || !isStateMachineBody && IsAwaiterGetResult(type, member))
            return (EffectKind.SyncOverAsync, $"Blocks synchronously on an async operation via {type}.{member}.");
        if (type is "System.Runtime.CompilerServices.Unsafe" or "System.Runtime.InteropServices.Marshal" or "System.Runtime.InteropServices.NativeMemory")
            return (EffectKind.Unsafe, $"Uses low-level unmanaged/unsafe API {type}.{member}.");
        if (IsSeededHash(called, on)) return (EffectKind.HashSeed, $"{type}.{member} gives another value in each process.");
        return null;
    }

    // Calls already classified as non-determinism (clock reads) that also read the local time zone.
    public static bool ReadsLocalTimeZone(string type, string member)
        => type == "System.DateTime" && member is "get_Now" or "get_Today"
           || type == "System.DateTimeOffset" && member == "get_Now"
           || type == "System.TimeProvider" && member == "GetLocalNow";

    // Decided at each call: a format, a culture or a comparison among the arguments settles it.
    public static (EffectKind Kind, string Reason)? ClassifyCulture(EffectMethodReference called, EffectType on, IReadOnlyList<EffectValue> arguments)
        => ReadsCulture(called, on, arguments)
            ? (EffectKind.CultureRead, $"{on.Name}.{called.Name} depends on the current culture; pass one, for example CultureInfo.InvariantCulture or an ordinal comparison.")
            : null;

    private static bool IsFilesystem(string type, string member, ImmutableArray<EffectType> parameters)
        => type is "System.IO.File" or "System.IO.Directory" or "System.IO.FileStream" or "System.IO.FileInfo" or "System.IO.FileSystemInfo"
               or "System.IO.DirectoryInfo" or "System.IO.FileSystemWatcher" or "System.IO.DriveInfo" or "System.IO.RandomAccess"
               or "System.IO.Compression.ZipFile" or "System.IO.Compression.ZipFileExtensions" or "System.IO.MemoryMappedFiles.MemoryMappedFile"
           || type == "System.IO.Path" && member is "GetTempFileName" or "Exists"
           || type is "System.IO.StreamReader" or "System.IO.StreamWriter" && member == ".ctor" && parameters is [{ Name: "System.String" }, ..];

    private static bool IsNetwork(string type)
        => type is "System.Net.Http.HttpClient" or "System.Net.Http.SocketsHttpHandler" or "System.Net.Http.HttpMessageInvoker"
               or "System.Net.Http.Json.HttpClientJsonExtensions" or "System.Net.Dns" or "System.Net.HttpListener" or "System.Net.Mail.SmtpClient"
               or "System.Net.NetworkInformation.Ping" or "System.Net.NetworkInformation.NetworkInterface"
           || type.StartsWith("System.Net.Sockets.", StringComparison.Ordinal)
           || type.StartsWith("System.Net.WebSockets.", StringComparison.Ordinal);

    // ADO.NET by its member names, so that a provider's own command and connection types count too.
    private static bool IsDatabase(string type, string member)
        => type.EndsWith("Command", StringComparison.Ordinal) && member is "ExecuteNonQuery" or "ExecuteNonQueryAsync" or "ExecuteReader" or "ExecuteReaderAsync"
               or "ExecuteScalar" or "ExecuteScalarAsync" or "Prepare" or "PrepareAsync"
           || type.EndsWith("Connection", StringComparison.Ordinal) && member is "Open" or "OpenAsync" or "Close" or "CloseAsync" or "BeginTransaction"
               or "BeginTransactionAsync" or "ChangeDatabase" or "CreateAppender"
           || type.EndsWith("DataReader", StringComparison.Ordinal) && member is "Read" or "ReadAsync" or "NextResult" or "NextResultAsync"
           || type.EndsWith("Transaction", StringComparison.Ordinal) && member is "Commit" or "CommitAsync" or "Rollback" or "RollbackAsync"
           || type.StartsWith("DuckDB.", StringComparison.Ordinal) && type.EndsWith("Appender", StringComparison.Ordinal);

    private static bool IsEnvironment(string type, string member, ImmutableArray<EffectType> parameters)
        => type is "System.Console" or "System.Diagnostics.Trace" or "Microsoft.Extensions.Logging.LoggerExtensions" or "System.Runtime.InteropServices.RuntimeInformation"
           || type is "Microsoft.Extensions.Logging.ILogger" or "Microsoft.Extensions.Logging.ILogger`1" && member is "Log" or "IsEnabled" or "BeginScope"
           || type == "System.Diagnostics.Debug" && member.StartsWith("Write", StringComparison.Ordinal)
           || type == "System.Environment" && member is "GetEnvironmentVariable" or "GetEnvironmentVariables" or "ExpandEnvironmentVariables"
               or "GetFolderPath" or "get_CurrentDirectory" or "set_CurrentDirectory" or "get_CommandLine" or "GetCommandLineArgs" or "get_MachineName"
               or "get_UserName" or "get_ProcessId" or "get_ProcessPath" or "get_ProcessorCount" or "get_WorkingSet"
           || type == "System.IO.Path" && (member == "GetTempPath" || member == "GetFullPath" && parameters.Length == 1)
           || type == "System.AppContext" && member is "get_BaseDirectory" or "TryGetSwitch" or "GetData"
           || type == "System.TimeZoneInfo" && (member is "get_Local" or "FindSystemTimeZoneById" or "TryFindSystemTimeZoneById"
                   or "GetSystemTimeZones" or "ConvertTimeBySystemTimeZoneId"
               || member == "ConvertTimeToUtc" && parameters is [{ Name: "System.DateTime" }]
               || member == "ConvertTime" && parameters is [{ Name: "System.DateTime" }, { Name: "System.TimeZoneInfo" }]
               || member is "IsDaylightSavingTime" or "IsAmbiguousTime" or "GetAmbiguousTimeOffsets"
                   or "GetUtcOffset" or "IsInvalidTime" && parameters is [{ Name: "System.DateTime" }])
           || type == "System.TimeProvider" && member == "get_LocalTimeZone"
           || type == "System.DateTime" && member is "ToLocalTime" or "ToUniversalTime" or "ToFileTime" or "ToFileTimeUtc"
               or "FromFileTime" or "ToBinary" or "FromBinary" or "IsDaylightSavingTime"
           || type == "System.DateTimeOffset" && (member is "ToLocalTime" or "get_LocalDateTime" or "FromFileTime"
               || member == ".ctor" && parameters is [{ Name: "System.DateTime" }] or [{ Name: "System.DateTime" }, { Name: "System.TimeSpan" }]
               || member == "op_Implicit" && parameters is [{ Name: "System.DateTime" }])
           || type is "System.Globalization.CultureInfo" or "System.Threading.Thread" && member is "get_CurrentCulture" or "get_CurrentUICulture" or "set_CurrentCulture" or "set_CurrentUICulture"
               or "get_DefaultThreadCurrentCulture" or "get_DefaultThreadCurrentUICulture" or "set_DefaultThreadCurrentCulture" or "set_DefaultThreadCurrentUICulture"
           || type == "System.StringComparer" && member.StartsWith("get_CurrentCulture", StringComparison.Ordinal)
           || type == "System.Diagnostics.Activity" && member is "get_Current" or "set_Current" or "Start" or "Stop"
           || type == "System.Diagnostics.ActivitySource" && member is "StartActivity" or "CreateActivity" or "HasListeners"
           || type.StartsWith("System.Diagnostics.Tracing.EventSource", StringComparison.Ordinal) && member is "WriteEvent" or "WriteEventCore" or "IsEnabled" or "Write";

    private static bool IsNonDeterministic(string type, string member, ImmutableArray<EffectType> parameters)
        => type == "System.DateTime" && member is "get_Now" or "get_UtcNow" or "get_Today"
           || type == "System.DateTimeOffset" && member is "get_Now" or "get_UtcNow"
           || type == "System.TimeProvider" && (member is "get_System" or "GetUtcNow" or "GetLocalNow" or "GetTimestamp" or "CreateTimer"
               || member == "GetElapsedTime" && parameters.Length == 1)
           || type == "System.Guid" && (member == "NewGuid" && parameters.IsEmpty || member == "CreateVersion7")
           || type == "System.IO.Path" && member == "GetRandomFileName"
           || type == "System.Random" && !(member == ".ctor" && parameters.Length == 1)
           || type == "System.Security.Cryptography.RandomNumberGenerator"
           || type == "System.Diagnostics.Stopwatch" && member is "GetTimestamp" or "StartNew" or "Start" or "Restart" or "Stop" or "get_Elapsed"
               or "get_ElapsedMilliseconds" or "get_ElapsedTicks" || type == "System.Diagnostics.Stopwatch" && member == "GetElapsedTime" && parameters.Length == 1
           || type == "System.Environment" && member is "get_TickCount" or "get_TickCount64"
           || type == "System.Threading.Thread" && member == "Sleep"
           || type == "System.Threading.Tasks.Task" && member is "Delay" or "Run"
           || type is "System.Threading.Timer" or "System.Threading.PeriodicTimer" && member == ".ctor"
           || type == "System.Threading.ThreadPool" && member.EndsWith("QueueUserWorkItem", StringComparison.Ordinal);

    private static bool IsLocking(string type, string member)
        => type == "System.Threading.Monitor" && member is "Enter" or "TryEnter" or "Wait" or "Pulse" or "PulseAll"
           || type == "System.Threading.Lock" && member is "Enter" or "TryEnter" or "EnterScope"
           || type == "System.Threading.SemaphoreSlim" && member is "Wait" or "WaitAsync"
           || type is "System.Threading.ReaderWriterLockSlim" or "System.Threading.Mutex" or "System.Threading.SpinLock" or "System.Threading.Interlocked";

    private static bool IsExplicitBlockingWait(string type, string member)
        => type == "System.Threading.Tasks.Task" && member is "Wait" or "WaitAll" or "WaitAny"
           || type is "System.Threading.Tasks.Task`1" or "System.Threading.Tasks.ValueTask`1" && member == "get_Result";

    private static bool IsAwaiterType(string type)
        => type is "System.Runtime.CompilerServices.TaskAwaiter"
               or "System.Runtime.CompilerServices.TaskAwaiter`1"
               or "System.Runtime.CompilerServices.ValueTaskAwaiter"
               or "System.Runtime.CompilerServices.ValueTaskAwaiter`1"
               or "System.Runtime.CompilerServices.ConfiguredTaskAwaitable+ConfiguredTaskAwaiter"
               or "System.Runtime.CompilerServices.ConfiguredTaskAwaitable`1+ConfiguredTaskAwaiter"
               or "System.Runtime.CompilerServices.ConfiguredValueTaskAwaitable+ConfiguredValueTaskAwaiter"
               or "System.Runtime.CompilerServices.ConfiguredValueTaskAwaitable`1+ConfiguredValueTaskAwaiter";

    private static bool IsAwaiterGetResult(string type, string member)
        => member == "GetResult" && IsAwaiterType(type);

    public static bool IsAwaiterIsCompleted(string type, string member)
        => member == "get_IsCompleted" && IsAwaiterType(type);

    // String hashes are seeded per process, and the identity hash of an object is too.
    private static bool IsSeededHash(EffectMethodReference called, EffectType on)
    {
        if (on.Name == "System.HashCode") return called.Name is "Combine" or "ToHashCode";
        if (on.Name == "System.Runtime.CompilerServices.RuntimeHelpers") return called.Name == "GetHashCode";
        if (called.Name != "GetHashCode") return false;
        if (on.Name is "System.Collections.Generic.EqualityComparer`1" or "System.Collections.Generic.IEqualityComparer`1")
            return on.Arguments is [var hashed] && HasSeededHash(hashed);
        return on.Name == "System.StringComparer" || HasSeededHash(on);
    }

    private static bool HasSeededHash(EffectType type)
        => type.Name is "System.String" or "System.Object" or "System.Uri" or "System.Version"
           || type is { Kind: EffectTypeKind.Named, IsValueType: false } && type.Assembly.Length != 0 && !type.Name.StartsWith("System.", StringComparison.Ordinal);

    // Integers are left out: a culture changes only their negative sign, and reporting every $"{count}" would bury
    // the numbers and dates that do read differently.
    private static bool IsCultureFormatted(EffectType? type) => type?.Name switch
    {
        "System.Double" or "System.Single" or "System.Half" or "System.Decimal" or "System.DateTime" or "System.DateTimeOffset"
            or "System.DateOnly" or "System.TimeOnly" => type.Kind is EffectTypeKind.Primitive or EffectTypeKind.Named,
        "System.Nullable`1" => IsCultureFormatted(type.Arguments.FirstOrDefault()),
        _ => false
    };

    private static bool IsRoundTripFormat(EffectType? type, string? format)
        => format is "O" or "o" or "R" or "r" or "s" or "u"
           && (type?.Name == "System.Nullable`1" ? type.Arguments.FirstOrDefault() : type)?.Name is "System.DateTime" or "System.DateTimeOffset" or "System.DateOnly" or "System.TimeOnly";

    private static bool ReadsCulture(EffectMethodReference called, EffectType on, IReadOnlyList<EffectValue> arguments)
    {
        var parameters = called.Parameters;
        var first = called.HasThis ? 1 : 0;
        for (var i = 0; i < parameters.Length; i++)
        {
            // A culture or a comparison that is passed decides; null stands for the current culture,
            // except on round-trip ToString formats ("O", "R", "s", "u") which ignore the format provider.
            if (parameters[i].Name is "System.IFormatProvider" or "System.Globalization.CultureInfo")
            {
                if (called.Name == "ToString" && IsCultureFormatted(on))
                {
                    for (var f = 0; f < parameters.Length; f++)
                    {
                        if (parameters[f].Name == "System.String"
                            && f + first < arguments.Count
                            && IsRoundTripFormat(on, arguments[f + first].Literal))
                            return false;
                    }
                }
                return IsNullFormatProvider(arguments, i + first)
                    && (IsCultureFormatted(FormattedType(called, on))
                        || on.Name is "System.String" or "System.MemoryExtensions"
                            && called.Name is "ToUpper" or "ToLower" or "Compare" or "StartsWith" or "EndsWith");
            }
            if (parameters[i].Name is "System.StringComparison") return arguments.ElementAtOrDefault(i + first).Literal is "0" or "1";
        }
        switch (on.Name)
        {
            case "System.String":
                return called.Name switch
                {
                    "ToUpper" or "ToLower" => parameters.IsEmpty,
                    "Compare" => parameters is [{ Name: "System.String" }, { Name: "System.String" }] or [{ Name: "System.String" }, { Name: "System.String" }, { Name: "System.Boolean" }],
                    "CompareTo" => true,
                    "StartsWith" or "EndsWith" => parameters is [{ Name: "System.String" }],
                    "IndexOf" or "LastIndexOf" => parameters is [{ Name: "System.String" }, ..],
                    "Join" => called.MethodArguments is [var joined] && IsCultureFormatted(joined),
                    _ => false
                };
            case "System.Convert":
                return called.Name is "ToDouble" or "ToSingle" or "ToDecimal" or "ToDateTime" && parameters is [{ Name: "System.String" }]
                    || called.Name == "ToString" && parameters is [var converted] && IsCultureFormatted(converted);
            case "System.Text.StringBuilder":
                return called.Name == "Append" && parameters is [var appended] && IsCultureFormatted(appended);
            case "System.Linq.Enumerable":
                return called.Name is "OrderBy" or "OrderByDescending" or "ThenBy" or "ThenByDescending" && parameters.Length == 2
                       && called.MethodArguments is [_, { Name: "System.String" }]
                    || called.Name is "Order" or "OrderDescending" or "Min" or "Max" && parameters.Length == 1
                       && called.MethodArguments is [{ Name: "System.String" }];
            case "System.Collections.Generic.Comparer`1":
                return called.Name == "get_Default" && on.Arguments is [{ Name: "System.String" }];
            case "System.Array":
                return called.Name == "Sort" && parameters.Length == 1 && called.MethodArguments is [{ Name: "System.String" }];
            case "System.Collections.Generic.List`1":
                return called.Name == "Sort" && parameters.IsEmpty && on.Arguments is [{ Name: "System.String" }];
            case "System.Collections.Generic.SortedDictionary`2" or "System.Collections.Generic.SortedList`2" or "System.Collections.Generic.SortedSet`1":
                return called.Name == ".ctor" && on.Arguments[0].Name == "System.String" && !parameters.Any(p => p.Name == "System.Collections.Generic.IComparer`1");
        }
        if (called.Name is "Parse" or "TryParse" && IsCultureFormatted(on)) return parameters is [{ Name: "System.String" or "System.ReadOnlySpan`1" }, ..];
        if (!IsCultureFormatted(on)) return false;
        return called.Name switch
        {
            "ToString" => !(parameters is [{ Name: "System.String" }] && IsRoundTripFormat(on, arguments.ElementAtOrDefault(1).Literal)),
            "ToLongDateString" or "ToLongTimeString" or "ToShortDateString" or "ToShortTimeString" => true,
            _ => false
        };
    }

    // The type whose text a call with a format provider produces or reads.
    private static EffectType? FormattedType(EffectMethodReference called, EffectType on)
        => on.Name switch
        {
            "System.String" or "System.Text.StringBuilder" => called.Parameters.FirstOrDefault(IsCultureFormatted),
            "System.Convert" => called.Parameters.FirstOrDefault(IsCultureFormatted)
                ?? (IsCultureFormatted(called.Return) ? called.Return : null),
            _ => on
        };

    // AppendFormatted<double>(d) of an interpolated string that was not given a culture.
    public static bool FormatsWithCulture(EffectMethodReference called, IReadOnlyList<EffectValue> arguments)
        => called.Name == "AppendFormatted" && called.MethodArguments is [var formatted] && IsCultureFormatted(formatted)
           && !(called.Parameters is [_, .., { Name: "System.String" }] && IsRoundTripFormat(formatted, arguments[^1].Literal));

    // string.Format, StringBuilder.AppendFormat, string.Concat and string.Join over a boxed number or date,
    // including overloads that take an explicit null IFormatProvider (which falls back to CultureInfo.CurrentCulture).
    public static bool FormatsArguments(EffectMethodReference called, EffectType on, IReadOnlyList<EffectValue> arguments)
    {
        if (!(on.Name == "System.String" && called.Name is "Format" or "Concat" or "Join"
              || on.Name == "System.Text.StringBuilder" && called.Name == "AppendFormat"))
            return false;
        var first = called.HasThis ? 1 : 0;
        for (var i = 0; i < called.Parameters.Length; i++)
        {
            if (called.Parameters[i].Name == "System.IFormatProvider")
                return IsNullFormatProvider(arguments, i + first);
        }
        return true;
    }

    private static bool IsNullFormatProvider(IReadOnlyList<EffectValue> arguments, int index)
        => index < arguments.Count && (arguments[index].MayBeNull || arguments[index] is { Nodes.Length: 0, Literal: null });

    public static bool IsCultureFormattedValue(EffectType? type) => IsCultureFormatted(type);

    public static bool IsInterpolationHandler(string type)
        => type is "System.Runtime.CompilerServices.DefaultInterpolatedStringHandler" or "System.Text.StringBuilder+AppendInterpolatedStringHandler"
            or "System.MemoryExtensions+TryWriteInterpolatedStringHandler";
}
