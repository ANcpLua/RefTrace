using System.Text.Json;
using RefTrace.Core;

namespace RefTrace.Metadata;

public static class EffectsInspector
{
    public const string CatalogVersion = "2";
    internal const string MutableStatic = "mutable-static";
    private const string MutatesArgument = "mutates-argument";
    private const string MutatesState = "mutates-state";

    public static IReadOnlyList<string> Categories { get; } =
    [
        "async-void",
        "database",
        "environment",
        "filesystem",
        "locking",
        MutableStatic,
        MutatesArgument,
        MutatesState,
        "network",
        "non-determinism",
        "process",
        "reflection",
        "sync-over-async",
        "unsafe"
    ];

    private static readonly HashSet<string> ValidCategories = new(Categories, StringComparer.Ordinal);

    public static EffectsReport Read(IReadOnlyList<string> paths, EffectsQuery query)
        => PeMetadata.WithOpenFiles(paths, opened => Read(opened, query));

    public static EffectsReport Read(IReadOnlyList<(Stream Stream, string SourcePath)> inputs, EffectsQuery query)
    {
        if (inputs.Count == 0)
            throw new InspectionException("invalid-argument", "Specify at least one managed DLL or EXE.");
        var forbidden = query.Pure ? Categories : ValidateCategories(query.Forbidden);
        var cultureIsFixed = inputs.Any(i => IsCultureInvariant(i.SourcePath));

        using var program = new EffectProgram(inputs);
        using var locations = new SourceLocations();
        var methods = Summaries(program, cultureIsFixed, query, locations);
        var (changes, changed, oldTypes) = query.Since.Count == 0 ? (null, null, []) : Compare(program, inputs, methods, query);
        // With --since a type that is gone is in the old build alone.
        string[] types = [.. methods.Select(m => m.Summary.Type).Concat(oldTypes).Distinct(StringComparer.Ordinal)];
        foreach (var glob in query.Types.Where(glob => !types.Any(type => PeMetadata.MatchesType(type, glob))))
            throw InspectionException.NoTypeMatches(query.Method is null ? "scanned method" : $"scanned method '{query.Method}'", glob);
        if (types.Length == 0 && query.Method is not null)
            throw new InspectionException("invalid-argument", $"No scanned method matches --method '{query.Method}'. Write the method's name alone (Write) or behind its full type (Ward.Cli.Scaffold.Write); case counts.");
        if (types.Length == 0 && forbidden.Count > 0) throw new InspectionException("invalid-argument", "The scanned assemblies have no methods.");

        var judged = changes is null
            ? methods.Select(m => m.Summary).SelectMany(m => m.Findings, (m, f) => (m.Assembly, m.Type, m.Method, m.Signature, Finding: f))
            : changes.Methods.SelectMany(m => m.Gained, (m, f) => (m.Assembly, m.Type, m.Method, m.Signature, Finding: f));
        var forbiddenSet = forbidden.ToHashSet(StringComparer.Ordinal);
        EffectViolation[] violations =
        [
            .. judged.Where(item => forbiddenSet.Contains(item.Finding.Category)).Select(item => new EffectViolation(item.Finding.Category, item.Assembly,
                item.Type, item.Method, item.Signature, item.Finding.IsDirect, item.Finding.WitnessPath, item.Finding.Evidence)
            {
                IsPossible = item.Finding.IsPossible,
                Location = item.Finding.Location
            })
        ];
        return new([.. program.Assemblies.Select(a => a.SourcePath)], [.. program.Assemblies.Select(a => a.Name)], methods.Count,
            program.Methods.Count(m => m.HasBody), CatalogVersion, query.DirectOnly, violations.Length == 0, forbidden,
            [.. methods.Where(m => changed is null || changed.Contains(m.Identity)).Select(m => m.Summary)], violations,
            [
                "Reads compiled IL of the scanned assemblies; a path shows that code can run, not that it does.",
                "A step marked possible is one of the implementations that an interface or virtual call can reach; interfaces and base types of .NET itself are followed only from a receiver whose type is known.",
                "A call that ends outside the scanned files has no known effect beyond the catalogue. That includes an interface whose implementations are not scanned: name the DLLs that implement it as well.",
                "Not seen: what a delegate does that comes from outside the scan or is stored and invoked elsewhere (a lambda counts where it is created), what a static initializer does when a method triggers it, and writes by methods outside the scan that the catalogue does not list.",
                .. cultureIsFixed ? ["The application sets System.Globalization.Invariant, so nothing depends on the current culture."] : Array.Empty<string>()
            ])
        {
            Purity =
            [
                .. methods.Select(m => m.Summary).GroupBy(m => m.Assembly, StringComparer.Ordinal)
                    .Select(g => new AssemblyPurity(g.Key, g.Count(), g.Count(m => m.PureInScannedAssemblies)))
            ],
            // The PDB beside it tells a project of the same build from a package.
            NotRead =
            [
                .. program.Assemblies.Where(a => Path.IsPathRooted(a.SourcePath)).SelectMany(a => a.Reader.AssemblyReferences.Select(r => a.Reader.GetString(a.Reader.GetAssemblyReference(r).Name))
                        .Where(name => File.Exists(Path.Combine(Path.GetDirectoryName(a.SourcePath)!, name + ".pdb"))))
                    .Except(program.Assemblies.Select(a => a.Name), StringComparer.Ordinal).Order(StringComparer.Ordinal)
            ],
            Changes = changes,
            DebugAssemblies = [.. program.Assemblies.Where(a => a.IsDebugBuild).Select(a => a.Name)]
        };
    }

    private static IReadOnlyList<string> ValidateCategories(IReadOnlyList<string> categories)
    {
        var known = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var raw in categories)
        {
            var category = raw.Trim();
            if (!ValidCategories.Contains(category))
                throw new InspectionException("invalid-argument",
                    $"Unknown effect category '{raw}'. Valid categories: {string.Join(", ", Categories)}.");
            known.Add(category);
        }
        return [.. known];
    }

    // App.runtimeconfig.json beside App.dll: with InvariantGlobalization every culture is the invariant one.
    private static bool IsCultureInvariant(string sourcePath)
    {
        var configuration = Path.ChangeExtension(sourcePath, ".runtimeconfig.json");
        if (!File.Exists(configuration)) return false;
        try
        {
            using var json = JsonDocument.Parse(File.ReadAllBytes(configuration), new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            return json.RootElement.TryGetProperty("runtimeOptions", out var options)
                && options.TryGetProperty("configProperties", out var properties)
                && properties.TryGetProperty("System.Globalization.Invariant", out var invariant)
                && invariant.ValueKind is JsonValueKind.True;
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static List<(string Identity, MethodEffectSummary Summary)> Summaries(EffectProgram program, bool cultureIsFixed, EffectsQuery query, SourceLocations? locations)
    {
        var solver = new EffectSolver(program, cultureIsFixed);
        return
        [
            .. program.Methods.Where(IsReported)
                .Where(m => (query.Types.Count == 0 || query.Types.Any(t => PeMetadata.MatchesType(m.Type.Name, t)))
                    && (PeMetadata.MatchesGlob(m.Name, query.Method) || PeMetadata.MatchesGlob($"{m.Type.Name}.{m.Name}", query.Method)))
                .OrderBy(m => m.Assembly.Name, StringComparer.Ordinal).ThenBy(m => m.Type.Name, StringComparer.Ordinal)
                .ThenBy(m => m.Name, StringComparer.Ordinal).ThenBy(m => m.Key, StringComparer.Ordinal)
                .Select(m => (m.Identity, Summarize(m, solver.EffectsOf(m), query.DirectOnly, locations)))
        ];
    }

    // Lambdas, local functions, state machines and closures belong to the method they are written in, and a record's
    // PrintMembers to its ToString.
    private static bool IsReported(EffectMethod method)
        => !method.Type.IsGenerated && !method.IsNestedFunction && method.Name != "<Main>" && (method.HasBody || method.IsPInvoke)
           && !(method.IsCompilerGenerated && method.Name == "PrintMembers");

    private static MethodEffectSummary Summarize(EffectMethod method, IEnumerable<EffectFact> effects, bool directOnly, SourceLocations? locations)
    {
        MethodEffectFinding[] findings =
        [
            .. effects.Select(e => (Category: CategoryOf(method, e), Effect: e))
                .Where(e => e.Category is not null && (!directOnly || e.Effect.IsDirect))
                .GroupBy(e => e.Category!, StringComparer.Ordinal)
                .OrderBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => Finding(g.Key, g.MinBy(e => (!e.Effect.IsDirect, e.Effect.PossibleSteps, e.Effect.Length, e.Effect.Leaf.Offset)).Effect, locations))
        ];
        return new(method.Assembly.Name, method.Type.Name, method.Name, method.Signature, method.Token, findings.Length == 0,
            [.. findings.Where(f => f.IsDirect).Select(f => f.Category)], [.. findings.Where(f => !f.IsDirect).Select(f => f.Category)], findings);
    }

    // The category an effect has for this method, or null when it is no effect of its own.
    private static string? CategoryOf(EffectMethod method, EffectFact effect)
    {
        if (effect.Owner is { } owner)
        {
            // A constructor and an init accessor fill the object that is being made.
            if (method.HasThis && owner.Origin.Argument == 0) return method.IsConstructor || method.IsInitAccessor ? null : MutatesState;
            // An out parameter is a second return value.
            return owner.Parent is null && method.IsOut(owner.Argument) ? null : MutatesArgument;
        }
        return effect.Kind switch
        {
            // A hash code is made for this process alone, and a record's own ToString is written by the compiler:
            // both count for the method that calls them.
            EffectKind.HashSeed when method.Name == "GetHashCode" || method.Name.EndsWith(".GetHashCode", StringComparison.Ordinal) => null,
            EffectKind.CultureRead when method is { IsCompilerGenerated: true, Name: "ToString" } => null,
            _ => EffectCatalog.CategoryOf(effect.Kind)
        };
    }

    private static MethodEffectFinding Finding(string category, EffectFact effect, SourceLocations? locations)
    {
        var path = new List<string> { effect.Method.DisplayName };
        var origin = effect;
        while (origin is { Call.IsFolded: true, Next: { } body }) origin = body;
        for (var step = effect; step is { Next: { } next, Call: { } call }; step = next)
        {
            if (call.IsFolded) continue;
            var name = (next.Method.StateMachineOwner ?? next.Method).DisplayName;
            path.Add(call.Declared is null ? name : $"{name} (possible: {call.Declared})");
        }
        var leaf = effect.Leaf;
        var leafMethod = effect.LeafMethod;
        return new(category, effect.IsDirect, path, new(category, leafMethod.DisplayName, leafMethod.Token, leaf.Offset, leaf.Instruction,
            leaf.Target.Assembly, leaf.Target.Type, leaf.Target.Member, leaf.Reason) { Location = locations?.Find(leafMethod, leaf.Offset) })
        {
            IsPossible = effect.PossibleSteps > 0,
            Location = locations?.Find(origin.Method, origin.Call?.Offset ?? origin.Leaf.Offset)
        };
    }

    // --- Since -------------------------------------------------------------------------------------------------

    private static (EffectChanges Changes, HashSet<string> Changed, string[] OldTypes) Compare(EffectProgram program, IReadOnlyList<(Stream Stream, string SourcePath)> inputs,
        List<(string Identity, MethodEffectSummary Summary)> methods, EffectsQuery query)
    {
        var scanned = program.Assemblies.Select(a => a.Name).ToHashSet(StringComparer.Ordinal);
        var files = OldAssemblies(query.Since, scanned);
        var opened = new List<(Stream Stream, string Path)>(files.Count);
        try
        {
            foreach (var file in files.Values)
            {
                opened.Add((PeMetadata.Open(file), file));
                PeMetadata.RequireCode(opened[^1].Stream, file);
            }
            // An assembly without an old build is read as it is now: without it every call into it would seem to have
            // gained what the method there does.
            IReadOnlyList<(Stream Stream, string SourcePath)> oldInputs = [.. opened, .. inputs.Where((_, i) => !files.ContainsKey(program.Assemblies[i].Name))];
            var oldCultureIsFixed = oldInputs.Any(i => IsCultureInvariant(i.SourcePath));
            using var old = new EffectProgram(oldInputs);
            var before = new Dictionary<string, MethodEffectSummary>(StringComparer.Ordinal);
            foreach (var (identity, summary) in Summaries(old, oldCultureIsFixed, query, locations: null))
                if (files.ContainsKey(summary.Assembly)) before.TryAdd(identity, summary);
            string[] oldTypes = [.. before.Values.Select(m => m.Type)];
            var changes = new List<MethodEffectChange>();
            var changed = new HashSet<string>(StringComparer.Ordinal);
            var pairs = methods.Select(m => (m.Identity, Now: m.Summary, Then: before.Remove(m.Identity, out var then) ? then : null)).ToArray();
            // What is left can be a method of a file-local type from another checkout.
            var moved = before.Keys.GroupBy(EffectMethod.WithoutFileHash, StringComparer.Ordinal).ToDictionary(g => g.Key, g => new Queue<string>(g), StringComparer.Ordinal);
            foreach (var (identity, now, same) in pairs)
            {
                var then = same;
                if (then is null && moved.TryGetValue(EffectMethod.WithoutFileHash(identity), out var candidates) && candidates.TryDequeue(out var formerly)) before.Remove(formerly, out then);
                MethodEffectFinding[] gained = [.. now.Findings.Where(f => then is null || then.Findings.All(o => o.Category != f.Category))];
                MethodEffectFinding[] lost = [.. (then?.Findings ?? []).Where(o => now.Findings.All(f => f.Category != o.Category))];
                if (gained.Length + lost.Length == 0) continue;
                changes.Add(new(now.Assembly, now.Type, now.Method, now.Signature, then is null ? "added" : "changed", gained, lost));
                changed.Add(identity);
            }
            changes.AddRange(before.Values.Where(m => m.Findings.Count > 0)
                .Select(m => new MethodEffectChange(m.Assembly, m.Type, m.Method, m.Signature, "removed", [], m.Findings)));
            // The method that has the new effect itself comes before the ones that only call it.
            return (new([.. files.Values], [.. scanned.Where(name => !files.ContainsKey(name)).Order(StringComparer.Ordinal)],
                [.. changes.OrderBy(c => c.Gained.Count == 0).ThenBy(c => c.Gained.Select(g => g.WitnessPath.Count).DefaultIfEmpty().Min())
                    .ThenBy(c => c.Assembly, StringComparer.Ordinal).ThenBy(c => c.Type, StringComparer.Ordinal).ThenBy(c => c.Signature, StringComparer.Ordinal)]), changed, oldTypes);
        }
        finally
        {
            foreach (var (stream, _) in opened) stream.Dispose();
        }
    }

    // A file has to be the old build of a scanned assembly; from a folder the ones that are count.
    private static Dictionary<string, string> OldAssemblies(IReadOnlyList<string> since, HashSet<string> scanned)
    {
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        void Add(string file, string name)
        {
            if (!found.TryAdd(name, file) && !string.Equals(found[name], file, StringComparison.Ordinal))
                throw new InspectionException("invalid-argument", $"--since names two old builds of {name}: {found[name]} and {file}.");
        }
        foreach (var item in since)
        {
            var path = Path.GetFullPath(item);
            if (Directory.Exists(path))
            {
                foreach (var file in Directory.EnumerateFiles(path).Where(f => Path.GetExtension(f) is ".dll" or ".exe").Order(StringComparer.Ordinal))
                    if (AssemblyNameOf(file) is { } name && scanned.Contains(name)) Add(file, name);
                continue;
            }
            var assembly = AssemblyNameOf(path) ?? throw new InspectionException("unsupported-artifact", $"--since needs a managed assembly: {path}");
            if (!scanned.Contains(assembly))
                throw new InspectionException("invalid-argument", $"--since {path} is {assembly}, which is not among the scanned assemblies: {string.Join(", ", scanned.Order(StringComparer.Ordinal))}.");
            Add(path, assembly);
        }
        return found.Count > 0 ? found
            : throw new InspectionException("invalid-argument", $"--since holds no old build of {string.Join(", ", scanned.Order(StringComparer.Ordinal))}.");
    }

    private static string? AssemblyNameOf(string file)
    {
        using var stream = File.OpenRead(file);
        using var pe = new System.Reflection.PortableExecutable.PEReader(stream);
        try
        {
            if (!pe.HasMetadata) return null;
            var reader = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(pe);
            return reader.IsAssembly ? new MetadataNames(reader).AssemblyName : null;
        }
        catch (BadImageFormatException)
        {
            return null;
        }
    }
}
