namespace RefTrace.Metadata;

// What ExternalCalls and EffectCatalog know of one method by its name and signature, worked out once: a program calls
// the same few methods over and over.
internal sealed class ExternalCall(EffectMethodReference called, EffectType on)
{
    public bool MutatesReceiver { get; } = ExternalCalls.MutatesReceiver(called, on, receiverIsStruct: false);
    public bool MutatesStruct { get; } = ExternalCalls.MutatesReceiver(called, on, receiverIsStruct: true);
    public bool MutatesThroughStruct { get; } = ExternalCalls.MutatesThroughStruct(called, on);
    public IReadOnlyList<int> MutatedParameters { get; } = [.. ExternalCalls.MutatedParameters(called, on)];
    public bool OnlyReadsReferences { get; } = ExternalCalls.OnlyReadsReferences(called, on);
    public ExternalCalls.Result Result { get; } = ExternalCalls.ResultOf(called, on);
    public (EffectKind Kind, string Reason)? Effect { get; } = EffectCatalog.Classify(called, on, isStateMachineBody: false);
    public bool ReadsLocalTimeZone { get; } = EffectCatalog.ReadsLocalTimeZone(on.Name, called.Name);
}

// What a method outside the scan does to its arguments and what it hands back. Nothing here is read from the
// method's own code: a name that is not listed counts as leaving its arguments alone, because a missed write costs
// the reader less than a wrong one.
internal static class ExternalCalls
{
    internal enum Result
    {
        // A new object that shares nothing with the arguments.
        New,
        // The receiver or the first argument itself, or a view of it.
        Same,
        // Something the receiver or the first argument holds.
        Element,
        // A new object that holds what the arguments hold.
        Contents,
        // A new object that holds what the function arguments return.
        Projected,
        // A property of the receiver: part of it.
        Property,
        Unknown
    }

    private const StringComparison Ordinal = StringComparison.Ordinal;

    private static bool IsImmutable(string type)
        => (type.StartsWith("System.Collections.Immutable.", Ordinal) || type.StartsWith("System.Collections.Frozen.", Ordinal))
           && !type.EndsWith("+Builder", Ordinal)
           || type is "System.String" or "System.Type" or "System.Uri" or "System.Version" or "System.Delegate" or "System.MulticastDelegate";

    private static bool IsCollection(string type)
        => type.StartsWith("System.Collections.", Ordinal) || type.StartsWith("Google.Protobuf.Collections.", Ordinal)
           || type.StartsWith("System.Text.Json.Nodes.", Ordinal) || type.StartsWith("System.Threading.Channels.", Ordinal)
           || type.EndsWith("Collection", Ordinal);

    // A parameter or a return type that stands for its elements, not for itself.
    public static bool HoldsElements(EffectType type)
        => type.Kind == EffectTypeKind.Array || type.Kind == EffectTypeKind.Named
           && (type.Name == "System.Array" || type.Name.StartsWith("System.Collections.", Ordinal) || type.Name.StartsWith("System.Linq.", Ordinal)
               || type.Name.StartsWith("System.Threading.Tasks.", Ordinal)
               || type.Name is "System.Span`1" or "System.ReadOnlySpan`1" or "System.Memory`1" or "System.ReadOnlyMemory`1" or "System.ArraySegment`1"
                   or "System.Nullable`1" or "System.Lazy`1");

    // What a container holds, as its own type says it; null where that is left open.
    public static EffectType? ElementOf(EffectType? container)
        => container is null ? null
            : container.Kind == EffectTypeKind.Array || container.Arguments.Length == 1 && HoldsElements(container) ? container.Arguments[0]
            : container.Arguments.Length == 2 && container.Name.StartsWith("System.Collections.", Ordinal) && container.Name.EndsWith("Dictionary`2", Ordinal)
                ? new(EffectTypeKind.Named, "System.Collections.Generic.KeyValuePair`2", "System.Runtime", isValueType: true, arguments: container.Arguments)
            : null;

    // Only these give a by-reference argument something the receiver holds, as TryGetValue(key, out value) does.
    public static bool HandsOut(EffectType collection, EffectType? element)
        => IsCollection(collection.Name)
           && element is not null && collection.Arguments.Any(a => string.Equals(a.Display, element.Display, Ordinal));

    // Each element of the result holds elements of the source: groups, chunks, and the pairs of Zip.
    public static bool IsNested(string member) => member is "GroupBy" or "ToLookup" or "Chunk" or "Zip" or "Index";

    // Wraps one value or a pair without being a container of its own: reading through it gives the value itself.
    public static bool IsTransparent(string type) => type is "System.Collections.Generic.KeyValuePair`2" or "System.Nullable`1";

    public static bool IsFunction(EffectType type)
        => type.Name.StartsWith("System.Func`", Ordinal) || type.Name.StartsWith("System.Action", Ordinal)
           || type.Name is "System.Predicate`1" or "System.Comparison`1" or "System.Converter`2";

    private static bool IsSink(string type)
        => type is "System.Text.Json.Utf8JsonWriter" or "System.Buffers.IBufferWriter`1" or "System.Text.StringBuilder" or "System.IO.TextWriter"
            or "System.IO.BinaryWriter" or "System.IO.Pipelines.PipeWriter" or "System.IO.Stream" or "System.Xml.XmlWriter"
            or "Google.Protobuf.CodedOutputStream";

    // own.Append(other) and writer.Write(text) read the StringBuilder they are handed.
    private static bool WritesTo(EffectMethodReference called, EffectType on, EffectType parameter, string member)
        => IsSink(parameter.Name) && !(parameter.Name == "System.Text.StringBuilder" && called.HasThis && (IsSink(on.Name) || on.Name.StartsWith("System.IO.", Ordinal))) && (member.StartsWith("Write", Ordinal) || member.StartsWith("Serialize", Ordinal) || member.StartsWith("CopyTo", Ordinal)
            || member.StartsWith("Append", Ordinal) || member.StartsWith("Encode", Ordinal) || member.StartsWith("Save", Ordinal));

    // XDocument.Load(stream) and JsonSerializer.Deserialize(stream) move the stream they read.
    private static bool ReadsFrom(EffectType parameter, string member)
        => IsSource(parameter.Name) && (member.StartsWith("Load", Ordinal) || member.StartsWith("Read", Ordinal) || member.StartsWith("Parse", Ordinal)
            || member.StartsWith("Deserialize", Ordinal) || member.StartsWith("CopyTo", Ordinal) || member.StartsWith("HashData", Ordinal)
            || member.StartsWith("ComputeHash", Ordinal) || member.StartsWith("Merge", Ordinal));

    // Arguments that steer a call and don't end up in what it returns or fills.
    public static bool IsOption(EffectType type)
        => IsFunction(type) || type.Name is "System.Threading.CancellationToken" or "System.IFormatProvider" or "System.TimeProvider"
           || type.Name.Contains("Comparer", Ordinal);

    private static bool IsSource(string type)
        => type is "System.IO.Stream" or "System.IO.TextReader" or "System.Xml.XmlReader" or "System.IO.Pipelines.PipeReader" or "System.IO.BinaryReader";

    // Reading or writing through such an object moves or fills the one it was made from.
    public static bool Wraps(EffectType type) => IsSink(type.Name) || IsSource(type.Name);

    // entry.Open(), request.BodyReader.AsStream(): the stream moves with the object it came from.
    public static bool ReturnsWrapper(EffectMethodReference called)
        => IsSource(called.Return.Name) || called.Return.Name is "System.IO.StreamReader" or "System.IO.StreamWriter" || called.Return.IsVoid is false && IsSink(called.Return.Name)
            && called.Return.Name != "System.Text.StringBuilder";

    private static bool LeavesReceiver(string member)
        => member is "Invoke" or "BeginInvoke" or "CopyTo" or "TryCopyTo" or "Wait" or "GetResult" or "OnCompleted" or "UnsafeOnCompleted" or "GetObjectData"
               or "Deconstruct" or "Log" or "Finalize" or "ForEach" or "WriteTo" or "WriteContentTo" or "Return" or ".ctor"
           || member.StartsWith("get_", Ordinal) || member.StartsWith("ThrowIf", Ordinal) || member.StartsWith("Validate", Ordinal)
           || member.StartsWith("Verify", Ordinal) || member.StartsWith("Assert", Ordinal);

    private static bool IsCollectionVerb(string member)
        => member is "Add" or "TryAdd" or "AddOrUpdate" or "GetOrAdd" or "Remove" or "RemoveAll" or "RemoveWhere" or "TryRemove" or "TryUpdate"
            or "Push" or "Pop" or "TryPop" or "TryPopRange" or "Enqueue" or "Dequeue" or "TryDequeue" or "EnqueueDequeue" or "DequeueEnqueue"
            or "TryTake" or "Take" or "AddFirst" or "AddLast" or "AddBefore" or "AddAfter" or "EnsureCapacity" or "MoveNext" or "Clear"
            or "TryWrite" or "WriteAsync" or "TryRead" or "ReadAsync" or "TryComplete";

    // TrySetResult, TryAddWithoutValidation, TryWrite: a change that may not happen.
    private static bool IsAttempt(string rest)
        => rest.StartsWith("Set", Ordinal) || rest.StartsWith("Add", Ordinal) || rest.StartsWith("Remove", Ordinal) || rest.StartsWith("Update", Ordinal)
           || rest.StartsWith("Write", Ordinal) || rest.StartsWith("Enqueue", Ordinal) || rest.StartsWith("Dequeue", Ordinal) || rest.StartsWith("Push", Ordinal)
           || rest.StartsWith("Pop", Ordinal) || rest is "Take" or "Complete";

    private static bool IsFluentVerb(string member)
        => member.StartsWith("Set", Ordinal) || member.StartsWith("Add", Ordinal) || member.StartsWith("Append", Ordinal) || member.StartsWith("Use", Ordinal)
           || member.StartsWith("Configure", Ordinal) || member.StartsWith("Insert", Ordinal) || member.StartsWith("Clear", Ordinal)
           || member.StartsWith("Remove", Ordinal) || member.StartsWith("Map", Ordinal) || member.StartsWith("Enrich", Ordinal);

    public static bool MutatesReceiver(EffectMethodReference called, EffectType on, bool receiverIsStruct)
    {
        var member = called.Name[(called.Name.LastIndexOf('.') is > 0 and var dot ? dot + 1 : 0)..];
        if (!called.HasThis || IsImmutable(on.Name)) return false;
        if ((IsSource(on.Name) || on.Name.StartsWith("System.IO.", Ordinal) && on.Name.EndsWith("Stream", Ordinal))
            && member is "CopyTo" or "CopyToAsync")
            return true;
        if (LeavesReceiver(member)) return false;
        if (receiverIsStruct)
        {
            return member.StartsWith("set_", Ordinal) || member == "MoveNext"
                || on.Name == "System.HashCode" && member.StartsWith("Add", Ordinal)
                || on.Name.EndsWith("Reader", Ordinal) && (member.StartsWith("Read", Ordinal) || member.StartsWith("Skip", Ordinal) || member is "TrySkip" or "Align")
                || on.Name == "System.Buffers.SequenceReader`1" && (member.StartsWith("Advance", Ordinal) || member.StartsWith("Try", Ordinal))
                || EffectCatalog.IsInterpolationHandler(on.Name);
        }
        // converter.Write(writer, value) changes the writer and not the converter.
        if (ReturnsNothing(called, on)) return !called.Parameters.Any(p => WritesTo(called, on, p, member));
        if (member is "MoveNext" or "MoveNextAsync" or "DisposeAsync" or "CancelAsync" or "TryReset") return true;
        if (member.StartsWith("Try", Ordinal) && IsAttempt(member[3..])) return true;
        if (IsCollection(on.Name)) return IsCollectionVerb(member);
        if (on.Name.StartsWith("System.IO.", Ordinal) || on.Name is "System.Xml.XmlReader" or "System.Xml.XmlWriter")
            return member.StartsWith("Read", Ordinal) || member.StartsWith("Write", Ordinal) || member.StartsWith("Flush", Ordinal)
                || member is "Seek" or "CopyToAsync" or "Advance";
        if (on.Name == "System.Text.StringBuilder") return member is "Replace" or "EnsureCapacity" || IsFluentVerb(member);
        // A builder's fluent setters return the builder. AddX of any other type that returns its own type is as likely
        // to hand back a changed copy, as Roslyn's syntax nodes and IPAddress.MapToIPv4 do.
        return IsBuilder(on.Name) && string.Equals(called.Return.Name, on.Name, Ordinal) && IsFluentVerb(member);
    }

    private static bool IsBuilder(string type) => type.EndsWith("Builder", Ordinal) || type.EndsWith("Builder`1", Ordinal) || type == "System.Diagnostics.Activity";

    // A call that hands nothing back, or a Task without a value, is made for what it does.
    private static bool ReturnsNothing(EffectMethodReference called, EffectType on)
        => called.Return.IsVoid || called.Return.Name is "System.Threading.Tasks.Task" or "System.Threading.Tasks.ValueTask"
            && !on.Name.StartsWith("System.Threading.", Ordinal);

    // Struct views that mutate an underlying array or collection through their methods or indexers.
    public static bool IsContainerViewStruct(string type)
        => type is "System.ArraySegment`1"
            or "System.Collections.Generic.Dictionary`2+AlternateLookup`1"
            or "System.Collections.Generic.HashSet`1+AlternateLookup`1"
            or "System.Collections.Concurrent.ConcurrentDictionary`2+AlternateLookup`1";

    // A method of a struct that changes what the struct holds and not the struct: Fill and Clear of a span write to
    // the memory it covers, context.ReportDiagnostic(…) hands the diagnostic to whoever made the context.
    public static bool MutatesThroughStruct(EffectMethodReference called, EffectType on)
    {
        var member = called.Name[(called.Name.LastIndexOf('.') is > 0 and var dot ? dot + 1 : 0)..];
        if (on.Name == "System.Span`1") return member is "Fill" or "Clear";
        if (IsContainerViewStruct(on.Name))
            return member.StartsWith("set_", Ordinal) || IsCollectionVerb(member)
                || (member.StartsWith("Try", Ordinal) && IsAttempt(member[3..]));
        return ReturnsNothing(called, on) && !IsImmutable(on.Name) && !LeavesReceiver(called.Name) && !called.Name.StartsWith("set_", Ordinal)
            && !MutatesReceiver(called, on, receiverIsStruct: true) && !called.Parameters.Any(p => WritesTo(called, on, p, called.Name));
    }

    // Indexes into the declared parameters whose target the call writes to.
    public static IEnumerable<int> MutatedParameters(EffectMethodReference called, EffectType on)
    {
        var type = on.Name;
        var member = called.Name;
        var parameters = called.Parameters;
        if (member == ".ctor" || member.StartsWith("get_", Ordinal) || member.StartsWith("op_", Ordinal)) yield break;
        switch (type)
        {
            case "System.Array":
                if (member is "Sort" or "Reverse" or "Fill" or "Clear" or "CopyTo") yield return 0;
                else if (member is "Copy" or "ConstrainedCopy") yield return parameters.Length == 3 ? 1 : 2;
                yield break;
            case "System.MemoryExtensions":
                if (member is "Sort" or "Reverse" or "Shuffle" or "Replace" or "CopyTo" or "TryCopyTo"
                    or "ToLower" or "ToLowerInvariant" or "ToUpper" or "ToUpperInvariant" or "TryWrite" or "Split" or "SplitAny")
                {
                    for (var i = 0; i < parameters.Length; i++)
                        if (parameters[i].Name == "System.Span`1" && parameters[i].Kind == EffectTypeKind.Named) yield return i;
                }
                yield break;
            case "System.Buffer":
                if (member == "BlockCopy") yield return 2;
                yield break;
            case "System.Collections.Generic.CollectionExtensions":
                if (member is "AddRange" or "InsertRange" or "TryAdd" or "Remove") yield return 0;
                yield break;
            case "System.Runtime.InteropServices.CollectionsMarshal":
                if (member is "SetCount" or "GetValueRefOrAddDefault") yield return 0;
                yield break;
            case "System.Runtime.CompilerServices.RuntimeHelpers":
                if (member == "InitializeArray") yield return 0;
                yield break;
            case "System.Runtime.InteropServices.MemoryMarshal":
                if (member is "Write" or "TryWrite") yield return 0;
                yield break;
            case "System.Runtime.CompilerServices.Unsafe" or "System.GC":
                yield break;
        }
        for (var i = 0; i < parameters.Length; i++)
        {
            var parameter = parameters[i];
            var fills = parameter.Name is "System.Span`1" or "System.Memory`1" && parameter.Kind == EffectTypeKind.Named
                || parameter.Kind == EffectTypeKind.Array && (member is "CopyTo" or "NextBytes" || member.StartsWith("Read", Ordinal)
                    || member is "GetBytes" && parameter.Name == "System.Byte" || member is "GetChars" && parameter.Name == "System.Char");
            if (fills || WritesTo(called, on, parameter, member) || ReadsFrom(parameter, member)) yield return i;
        }
        if (called.HasThis || parameters.Length == 0 || parameters[0].IsImmutableLeaf) yield break;
        // services.AddX(), app.MapX(), builder.UseX(): extension methods that change and return their first argument.
        var isFluent = (type.StartsWith("Microsoft.Extensions.", Ordinal) || type.StartsWith("Microsoft.AspNetCore.", Ordinal) || type.StartsWith("OpenTelemetry.", Ordinal))
            && (IsFluentVerb(member) || member is "Replace" || member.StartsWith("TryAdd", Ordinal) || member.StartsWith("PostConfigure", Ordinal))
            && (string.Equals(called.Return.Name, parameters[0].Name, Ordinal) || type.EndsWith("Extensions", Ordinal));
        // logger.LogInformation(…) is an effect on the log, which the catalogue names, and none on the logger.
        var isDone = type.EndsWith("Extensions", Ordinal) && ReturnsNothing(called, on) && !LeavesReceiver(member) && type != "Microsoft.Extensions.Logging.LoggerExtensions";
        if (isFluent || isDone) yield return 0;
    }

    // By-reference arguments of these are read, or passed on to code that the scan sees by itself.
    public static bool OnlyReadsReferences(EffectMethodReference called, EffectType on)
        => on.Name is "System.Runtime.CompilerServices.Unsafe" or "System.Runtime.InteropServices.MemoryMarshal" or "System.Runtime.CompilerServices.RuntimeHelpers"
               or "System.Nullable" or "System.Span`1" or "System.ReadOnlySpan`1"
           || on.Name.StartsWith("System.Runtime.CompilerServices.Async", Ordinal)
           || on.Name is "System.Threading.Volatile" or "System.Threading.Interlocked" && called.Name == "Read";

    public static Result ResultOf(EffectMethodReference called, EffectType on)
    {
        var type = on.Name;
        var member = called.Name[(called.Name.LastIndexOf('.') is > 0 and var dot ? dot + 1 : 0)..];
        if (member is "AsSpan" or "AsMemory" or "Slice" or "ConfigureAwait" or "GetAwaiter" or "AsTask" or "AsEnumerable" or "AsReadOnly" or "op_Implicit"
                or "op_Explicit" or "AsRef" or "AsBytes" or "AsArray" or "CreateSpan" or "CreateReadOnlySpan" or "WithCancellation" or "Preserve"
                or "GetReference" or "GetArrayDataReference" or "get_Span" or "get_Memory" or "get_Keys" or "get_Values" or "AsQueryable"
                or "GetAlternateLookup"
            || type == "System.Runtime.CompilerServices.Unsafe" || type == "System.Runtime.InteropServices.MemoryMarshal"
            || type == "System.MemoryExtensions" && member.StartsWith("Trim", Ordinal)
            || type == "System.Text.StringBuilder" && called.HasThis)
            return Result.Same;
        var functions = called.Parameters.Count(IsFunction);
        if (member is "Select" or "ConvertAll" or "ContinueWith" or "SelectMany" or "Zip" or "Join" or "GroupJoin" or "LeftJoin" or "RightJoin" && functions > 0
            // With an element selector the result holds what that returns, and no longer the elements themselves.
            || member is "ToDictionary" or "ToImmutableDictionary" or "ToImmutableSortedDictionary" or "ToFrozenDictionary" && functions > 1)
            return Result.Projected;
        if (member is "get_Item" or "get_Current" or "get_Value" or "get_Key" or "get_Result" or "get_First" or "get_Last" or "First" or "FirstOrDefault"
                or "Last" or "LastOrDefault" or "Single" or "SingleOrDefault" or "ElementAt" or "ElementAtOrDefault" or "Peek" or "Pop" or "Dequeue"
                or "Find" or "FindLast" or "Min" or "Max" or "MinBy" or "MaxBy" or "GetResult" or "Await" or "GetValueOrDefault" or "GetOrAdd"
                or "AddOrUpdate" or "Aggregate" or "GetValueRefOrNullRef" or "GetValueRefOrAddDefault" or "GetPinnableReference" or "ItemRef"
            || type == "System.Array" && member == "Get")
            return Result.Element;
        if (called.HasThis && member.StartsWith("get_", Ordinal)) return Result.Property;
        if (!called.HasThis && member.StartsWith("get_", Ordinal)) return Result.Unknown;
        if (type.StartsWith("System.Collections.", Ordinal) || type.StartsWith("System.Linq.", Ordinal) || type.StartsWith("System.Threading.Tasks.", Ordinal)
            || type is "System.Array" or "System.Tuple" or "System.ValueTuple" or "System.MemoryExtensions" or "System.Threading.Volatile" or "System.Threading.Interlocked"
                or "System.Collections.Generic.KeyValuePair" || type.StartsWith("System.Threading.Channels.", Ordinal)
            || member is "GetEnumerator" or "GetAsyncEnumerator" or "Clone" or "ToArray" or "ToList")
            return Result.Contents;
        return Result.New;
    }
}
