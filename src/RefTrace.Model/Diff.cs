using System.Collections.Immutable;
using Ward;

namespace RefTrace.Core;

/// <summary>
///     Identity and provenance summary for one side of a <c>ref diff</c> comparison.
/// </summary>
[Ward.FunctionalCore]
public sealed record DiffSide(
    string Path,
    string Kind,
    string? Identity,
    string? Version,
    string? InformationalVersion,
    string? TargetFramework,
    string? Mvid,
    string? TimestampUtc,
    string Sha256,
    bool? IsReferenceAssembly = null,
    bool? IsDebugBuild = null);

/// <summary>
///     A single added, removed, or changed structural item across two builds.
/// </summary>
[Ward.FunctionalCore]
public sealed record DiffItemChange(
    string Kind,
    string Change,
    string Name,
    string? Before = null,
    string? After = null);

/// <summary>
///     A method whose static effect categories changed between two builds.
/// </summary>
[Ward.FunctionalCore]
public sealed record DiffEffectChange(
    string Assembly,
    string Type,
    string Method,
    string Signature,
    string Change,
    EquatableArray<string> Gained,
    EquatableArray<string> Lost);

/// <summary>
///     Archive file additions, removals, and content-hash changes between two packages.
/// </summary>
[Ward.FunctionalCore]
public sealed record DiffFileChanges(
    EquatableArray<string> Added,
    EquatableArray<string> Removed,
    EquatableArray<string> Changed)
{
    public bool IsEmpty => Added.IsEmpty && Removed.IsEmpty && Changed.IsEmpty;
}

/// <summary>
///     A dependency version or presence change inside a package <c>.nuspec</c>.
/// </summary>
[Ward.FunctionalCore]
public sealed record DiffDependencyChange(
    string Framework,
    string Id,
    string Change,
    string? Before,
    string? After);

/// <summary>
///     Package-level diff metadata when comparing two <c>.nupkg</c> files.
/// </summary>
[Ward.FunctionalCore]
public sealed record DiffPackageSummary(
    string? BeforeFramework,
    string? AfterFramework,
    EquatableArray<string> BeforeFrameworks,
    EquatableArray<string> AfterFrameworks,
    EquatableArray<DiffItemChange> MetadataChanges,
    DiffFileChanges Files,
    EquatableArray<DiffDependencyChange> Dependencies,
    EquatableArray<string> AddedAssemblies,
    EquatableArray<string> RemovedAssemblies);

/// <summary>
///     Assembly-level diff combining public API, effects, shapes, layers, method bodies, attributes, base types and
///     embedded files.
/// </summary>
[Ward.FunctionalCore]
public sealed record DiffAssemblyResult(
    string Name,
    bool IdenticalBytes,
    EquatableArray<ApiTypeChange> ApiChanges,
    EquatableArray<DiffEffectChange> EffectChanges,
    EquatableArray<DiffItemChange> ShapeChanges,
    EquatableArray<DiffItemChange> LayerChanges,
    EquatableArray<string> AddedMethods = default,
    EquatableArray<string> RemovedMethods = default,
    EquatableArray<string> ChangedMethods = default,
    EquatableArray<DiffItemChange> AttributeChanges = default,
    EquatableArray<DiffItemChange> TypeChanges = default,
    EquatableArray<DiffItemChange> ResourceChanges = default)
{
    public bool IsEmpty =>
        ApiChanges.IsEmpty
        && EffectChanges.IsEmpty
        && ShapeChanges.IsEmpty
        && LayerChanges.IsEmpty
        && AddedMethods.IsEmpty
        && RemovedMethods.IsEmpty
        && ChangedMethods.IsEmpty
        && AttributeChanges.IsEmpty
        && TypeChanges.IsEmpty
        && ResourceChanges.IsEmpty;
}

/// <summary>
///     Top-level report emitted by <c>ref diff</c> (alias <c>ref dif</c>).
/// </summary>
[Ward.FunctionalCore]
public sealed record DiffReport(
    string Mode,
    DiffSide Before,
    DiffSide After,
    string MethodBodyDiffStatus,
    EquatableArray<DiffAssemblyResult> Assemblies,
    DiffPackageSummary? Package = null,
    string? TextDiff = null,
    EquatableArray<string> IgnoredInput = default,
    EquatableArray<string> Notes = default)
{
    public bool IsEmpty =>
        TextDiff is not null
            ? TextDiff.Length == 0
            : Assemblies.All(static assembly => assembly.IsEmpty)
              && (Package is null
                  || (Package.Files.IsEmpty
                      && Package.Dependencies.IsEmpty
                      && Package.MetadataChanges.IsEmpty
                      && Package.AddedAssemblies.IsEmpty
                      && Package.RemovedAssemblies.IsEmpty));
}

/// <summary>
///     A token sliced from raw interactive <c>ref diff</c> paste input.
/// </summary>
[Ward.FunctionalCore]
public sealed record DiffInputToken(string Value, int Start, int End, bool WasQuotedOrEscaped);

/// <summary>
///     Pure tokenizer for interactive single-field path paste input.
///     Preserves source offsets so unquoted paths with spaces can be matched against disk.
/// </summary>
[Ward.FunctionalCore]
public static class DiffPathTokenizer
{
    public static EquatableArray<DiffInputToken> Tokenize(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return EquatableArray<DiffInputToken>.Empty;
        var tokens = ImmutableArray.CreateBuilder<DiffInputToken>();
        var remaining = raw.AsSpan();
        var offset = 0;

        while (remaining is [var first, .. var afterFirst])
        {
            if (char.IsWhiteSpace(first))
            {
                remaining = afterFirst;
                offset++;
                continue;
            }

            var start = offset;
            var quotedOrEscaped = false;
            var buffer = new System.Text.StringBuilder();
            if (first is '\'' or '"')
            {
                quotedOrEscaped = true;
                var quote = first;
                remaining = afterFirst;
                offset++;
                while (remaining is [var current, .. var afterCurrent] && current != quote)
                {
                    if (quote == '"' && current == '\\' && afterCurrent is [var escaped and ('"' or '\\'), .. var afterEscaped])
                    {
                        buffer.Append(escaped);
                        remaining = afterEscaped;
                        offset += 2;
                        continue;
                    }
                    buffer.Append(current);
                    remaining = afterCurrent;
                    offset++;
                }
                if (remaining is [var closing, .. var afterClosing] && closing == quote)
                {
                    remaining = afterClosing;
                    offset++;
                }
            }
            else
            {
                while (remaining is [var current, .. var afterCurrent] && !char.IsWhiteSpace(current))
                {
                    if (current == '\\' && afterCurrent is [var escaped, .. var afterEscaped]
                        && (char.IsWhiteSpace(escaped) || escaped is '\\' or '\'' or '"'))
                    {
                        quotedOrEscaped = true;
                        buffer.Append(escaped);
                        remaining = afterEscaped;
                        offset += 2;
                        continue;
                    }
                    buffer.Append(current);
                    remaining = afterCurrent;
                    offset++;
                }
            }

            if (buffer.Length > 0)
                tokens.Add(new(buffer.ToString(), start, offset, quotedOrEscaped));
        }

        return tokens.ToImmutable();
    }
}
