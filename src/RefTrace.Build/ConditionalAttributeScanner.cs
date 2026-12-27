using RefTrace.Metadata;

namespace RefTrace.Build;

internal sealed record ConditionalAttributeMatch(string File, int Line, string AttributeName, IReadOnlyList<string> Conditions);

// Pure CSharpText-based (no Roslyn) scanner that verifies whether a project's compiled C# source files apply
// any [Conditional] attribute declared in a NuGet package (such as JetBrains.Annotations [PublicAPI]).
// Respects namespaces, aliases, global usings, MSBuild <Using> items, comments, string literals and indexers.
internal static class ConditionalAttributeScanner
{
    private static readonly HashSet<string> AttributeTargets =
        [with(StringComparer.Ordinal), "assembly", "module", "field", "event", "method", "param", "property", "return", "type"];

    private static readonly HashSet<string> NonAttributeAfterBracket =
        [with(StringComparer.Ordinal), ";", ".", ",", ")", "]", "}", "?", ":", "+", "-", "*", "/", "%", "&", "|", "^", "=", "!"];

    internal sealed record SourceFile(string RelativePath, CSharpText Parsed);

    public static ConditionalAttributeMatch? FindFirstMatch(
        IReadOnlyList<SourceFile> files,
        IReadOnlyCollection<string> msbuildGlobalUsings,
        IReadOnlyDictionary<string, string> msbuildGlobalAliases,
        IReadOnlyList<ConditionalAttributeType> attributes)
    {
        if (files.Count == 0 || attributes.Count == 0) return null;

        // Build lookup tables for fast, exact namespace-aware matching (stripping generic arity suffixes like `1).
        Dictionary<string, Dictionary<string, (string ShortName, IReadOnlyList<string> Conditions)>> namesByNamespace = [with(StringComparer.Ordinal)];
        Dictionary<string, (string ShortName, IReadOnlyList<string> Conditions)> fullNameLookup = [with(StringComparer.Ordinal)];

        foreach (var attr in attributes)
        {
            var entry = (attr.ShortName, attr.Conditions);
            if (!namesByNamespace.TryGetValue(attr.Namespace, out var names))
            {
                names = [with(StringComparer.Ordinal)];
                namesByNamespace[attr.Namespace] = names;
            }
            names.TryAdd(attr.SimpleName, entry);
            names.TryAdd(attr.ShortName, entry);

            var dottedFull = StripGenericArity(attr.FullName);
            fullNameLookup.TryAdd(dottedFull, entry);
            if (dottedFull.EndsWith("Attribute", StringComparison.Ordinal) && dottedFull.Length > "Attribute".Length)
                fullNameLookup.TryAdd(dottedFull[..^"Attribute".Length], entry);
        }

        // Pass 1: collect project-wide global usings and global aliases across all compiled files + MSBuild <Using>.
        HashSet<string> globalNamespaces = [with(StringComparer.Ordinal)];
        Dictionary<string, string> globalAliases = [with(StringComparer.Ordinal)];
        foreach (var ns in msbuildGlobalUsings) globalNamespaces.Add(StripGlobalPrefix(ns));
        foreach (var pair in msbuildGlobalAliases) globalAliases[pair.Key] = StripGlobalPrefix(pair.Value);

        var fileUsings = new (HashSet<string> Namespaces, Dictionary<string, string> Aliases)[files.Count];
        for (var i = 0; i < files.Count; i++)
        {
            var (localNs, localAliases, fileGlobalNs, fileGlobalAliases) = ReadUsings(files[i].Parsed.Tokens);
            fileUsings[i] = (localNs, localAliases);
            foreach (var ns in fileGlobalNs) globalNamespaces.Add(ns);
            foreach (var pair in fileGlobalAliases) globalAliases[pair.Key] = pair.Value;
        }

        // Pass 2: scan attribute lists [...] in each file.
        for (var i = 0; i < files.Count; i++)
        {
            var file = files[i];
            var (localNs, localAliases) = fileUsings[i];

            HashSet<string> activeNamespaces = [with(StringComparer.Ordinal)];
            foreach (var ns in globalNamespaces) activeNamespaces.Add(ns);
            foreach (var ns in localNs) activeNamespaces.Add(ns);

            Dictionary<string, string> activeAliases = [with(StringComparer.Ordinal)];
            foreach (var pair in globalAliases) activeAliases[pair.Key] = pair.Value;
            foreach (var pair in localAliases) activeAliases[pair.Key] = pair.Value;

            if (ScanFile(file.RelativePath, file.Parsed.Tokens, activeNamespaces, activeAliases, namesByNamespace, fullNameLookup) is { } match)
                return match;
        }

        return null;
    }

    private static (HashSet<string> LocalNs, Dictionary<string, string> LocalAliases,
        HashSet<string> GlobalNs, Dictionary<string, string> GlobalAliases) ReadUsings(List<CSharpToken> tokens)
    {
        HashSet<string> localNs = [with(StringComparer.Ordinal)];
        Dictionary<string, string> localAliases = [with(StringComparer.Ordinal)];
        HashSet<string> globalNs = [with(StringComparer.Ordinal)];
        Dictionary<string, string> globalAliases = [with(StringComparer.Ordinal)];

        for (var index = 0; index < tokens.Count; index++)
        {
            var isGlobal = false;
            var cursor = index;
            if (tokens[cursor].IsWord("namespace"))
            {
                cursor++;
                if (TryReadQualifiedName(tokens, ref cursor, out var nsName)
                    && cursor < tokens.Count && (tokens[cursor].Is(';') || tokens[cursor].Is('{')))
                {
                    nsName = StripGlobalPrefix(nsName);
                    while (nsName.Length > 0)
                    {
                        localNs.Add(nsName);
                        var lastDot = nsName.LastIndexOf('.');
                        nsName = lastDot < 0 ? "" : nsName[..lastDot];
                    }
                    index = cursor;
                }
                continue;
            }
            if (tokens[cursor].IsWord("global") && cursor + 1 < tokens.Count && tokens[cursor + 1].IsWord("using"))
            {
                isGlobal = true;
                cursor++;
            }
            if (!tokens[cursor].IsWord("using")) continue;
            // Ensure this is a using directive, not `using var x = ...` or `using (...)` or `await using`.
            if (cursor > 0 && tokens[cursor - 1].IsWord("await")) continue;
            cursor++;
            if (cursor >= tokens.Count) break;
            if (tokens[cursor].Is('(') || tokens[cursor].IsWord("var") || tokens[cursor].IsWord("static")) continue;
            if (tokens[cursor].IsWord("unsafe")) continue;

            // Optional alias: `using Alias = Target;`
            string? alias = null;
            if (tokens[cursor].Kind == CSharpTokenKind.Identifier && cursor + 1 < tokens.Count && tokens[cursor + 1].Is('='))
            {
                alias = tokens[cursor].Text;
                cursor += 2;
            }

            if (!TryReadQualifiedName(tokens, ref cursor, out var target)) continue;
            if (cursor >= tokens.Count || !tokens[cursor].Is(';')) continue;
            target = StripGlobalPrefix(target);

            if (alias is not null)
            {
                if (isGlobal) globalAliases[alias] = target;
                else localAliases[alias] = target;
            }
            else
            {
                if (isGlobal) globalNs.Add(target);
                else localNs.Add(target);
            }
            index = cursor;
        }

        return (localNs, localAliases, globalNs, globalAliases);
    }

    private static ConditionalAttributeMatch? ScanFile(
        string relativePath,
        List<CSharpToken> tokens,
        HashSet<string> activeNamespaces,
        Dictionary<string, string> activeAliases,
        Dictionary<string, Dictionary<string, (string ShortName, IReadOnlyList<string> Conditions)>> namesByNamespace,
        Dictionary<string, (string ShortName, IReadOnlyList<string> Conditions)> fullNameLookup)
    {
        var lastClosedAttributeIndex = -1;

        for (var i = 0; i < tokens.Count; i++)
        {
            if (!tokens[i].Is('[')) continue;

            if (!CanStartAttributeList(tokens, i, lastClosedAttributeIndex)) continue;

            var close = FindMatchingBracket(tokens, i);
            if (close < 0 || close == i + 1) continue;

            var cursor = i + 1;
            string? targetSpecifier = null;
            if (cursor + 1 < close && tokens[cursor].Kind == CSharpTokenKind.Identifier
                && AttributeTargets.Contains(tokens[cursor].Text) && tokens[cursor + 1].Is(':')
                && !(cursor + 2 < close && tokens[cursor + 2].Is(':')))
            {
                targetSpecifier = tokens[cursor].Text;
                cursor += 2;
            }

            // For non-assembly/module attributes, check that what follows `]` is plausible for an attribute list
            // (eliminates collection expressions like `var x = [Foo];` or `M([Foo])`).
            if (targetSpecifier is not ("assembly" or "module") && close + 1 < tokens.Count)
            {
                var next = tokens[close + 1];
                if (next.Kind == CSharpTokenKind.Punctuation && NonAttributeAfterBracket.Contains(next.Text))
                    continue;
            }

            var parsedAllEntries = true;
            ConditionalAttributeMatch? foundInList = null;

            while (cursor < close)
            {
                var attrLine = tokens[cursor].Line;
                if (!TryReadQualifiedName(tokens, ref cursor, out var rawName))
                {
                    parsedAllEntries = false;
                    break;
                }

                // Optional generic arguments: `[MyAttr<int>]`
                if (cursor < close && tokens[cursor].Is('<'))
                {
                    if (!SkipBalanced(tokens, ref cursor, close, '<', '>'))
                    {
                        parsedAllEntries = false;
                        break;
                    }
                }

                // Optional constructor arguments: `[PublicAPI("reason")]`
                if (cursor < close && tokens[cursor].Is('('))
                {
                    if (!SkipBalanced(tokens, ref cursor, close, '(', ')'))
                    {
                        parsedAllEntries = false;
                        break;
                    }
                }

                if (foundInList is null && MatchesAttribute(rawName, activeNamespaces, activeAliases, namesByNamespace, fullNameLookup, out var matched))
                    foundInList = new(relativePath, attrLine, matched.ShortName, matched.Conditions);

                if (cursor == close) break;
                if (!tokens[cursor].Is(','))
                {
                    parsedAllEntries = false;
                    break;
                }
                cursor++;
                // Trailing comma before `]` is invalid in C# attribute lists; reject to avoid matching collection expressions.
                if (cursor == close)
                {
                    parsedAllEntries = false;
                    break;
                }
            }

            if (parsedAllEntries)
            {
                if (foundInList is not null) return foundInList;
                lastClosedAttributeIndex = close;
                i = close;
            }
        }

        return null;
    }

    private static bool CanStartAttributeList(List<CSharpToken> tokens, int openIndex, int lastClosedAttributeIndex)
    {
        if (openIndex == 0) return true;
        var prev = tokens[openIndex - 1];
        if (prev.Kind == CSharpTokenKind.Literal) return false;
        if (prev.Kind == CSharpTokenKind.Identifier)
            return IsKeywordThatCanPrecedeAttribute(prev.Text);
        if (prev.Is(']')) return openIndex - 1 == lastClosedAttributeIndex;
        if (prev.Is(')') || prev.Is('.') || prev.Is('?') || prev.Is('!')) return false;
        // Reject `=> [...]` (expression-bodied collection expression).
        if (prev.Is('>') && openIndex >= 2 && tokens[openIndex - 2].Is('=')) return false;
        return true;
    }

    // Identifiers directly preceding `[` are indexers (`arr[x]`), except statement/accessor keywords that can precede an attributed local function or block.
    private static bool IsKeywordThatCanPrecedeAttribute(string word)
        => word is "get" or "set" or "init" or "add" or "remove" or "else" or "do" or "try" or "finally";

    private static string StripGlobalPrefix(string name)
        => name.StartsWith("global::", StringComparison.Ordinal) ? name["global::".Length..] : name;

    private static string StripGenericArity(string metadataFullName)
    {
        var segments = metadataFullName.Split(['.', '+']);
        for (var i = 0; i < segments.Length; i++)
        {
            var tick = segments[i].IndexOf('`');
            if (tick >= 0) segments[i] = segments[i][..tick];
        }
        return string.Join('.', segments);
    }

    private static bool MatchesAttribute(
        string rawName,
        HashSet<string> activeNamespaces,
        Dictionary<string, string> activeAliases,
        Dictionary<string, Dictionary<string, (string ShortName, IReadOnlyList<string> Conditions)>> namesByNamespace,
        Dictionary<string, (string ShortName, IReadOnlyList<string> Conditions)> fullNameLookup,
        out (string ShortName, IReadOnlyList<string> Conditions) matched)
    {
        var name = StripGlobalPrefix(rawName);

        // 0. Non-global alias qualifier (`using J = JetBrains; [J::Annotations.PublicAPI]`).
        var aliasSep = name.IndexOf("::", StringComparison.Ordinal);
        if (aliasSep > 0)
        {
            var aliasHead = name[..aliasSep];
            var aliasTail = name[(aliasSep + 2)..];
            if (activeAliases.TryGetValue(aliasHead, out var expandedAlias)
                && fullNameLookup.TryGetValue(expandedAlias + "." + aliasTail, out matched))
                return true;
            matched = default;
            return false;
        }

        // 1. Direct fully-qualified match (e.g. `[JetBrains.Annotations.PublicAPI]`).
        if (fullNameLookup.TryGetValue(name, out matched)) return true;

        // 2. Alias match (`using Alias = JetBrains.Annotations;` -> `[Alias.PublicAPI]` or `using Pub = JetBrains.Annotations.PublicAPIAttribute;` -> `[Pub]`).
        var dot = name.IndexOf('.');
        if (dot < 0)
        {
            if (activeAliases.TryGetValue(name, out var aliased) && fullNameLookup.TryGetValue(aliased, out matched))
                return true;
            if (activeAliases.TryGetValue(name + "Attribute", out var aliasedAttr) && fullNameLookup.TryGetValue(aliasedAttr, out matched))
                return true;
            // 3. Unqualified match against imported namespaces (or global namespace `""`).
            foreach (var ns in activeNamespaces)
            {
                if (namesByNamespace.TryGetValue(ns, out var names) && names.TryGetValue(name, out matched))
                    return true;
            }
            if (namesByNamespace.TryGetValue("", out var globalNames) && globalNames.TryGetValue(name, out matched))
                return true;
        }
        else
        {
            var head = name[..dot];
            var tail = name[(dot + 1)..];
            if (activeAliases.TryGetValue(head, out var expandedHead))
            {
                var expanded = expandedHead + "." + tail;
                if (fullNameLookup.TryGetValue(expanded, out matched)) return true;
            }
            // Partial qualification relative to an imported namespace (e.g. `using JetBrains;` + `[Annotations.PublicAPI]`).
            foreach (var ns in activeNamespaces)
            {
                if (fullNameLookup.TryGetValue(ns + "." + name, out matched)) return true;
            }
        }

        matched = default;
        return false;
    }

    private static bool TryReadQualifiedName(List<CSharpToken> tokens, ref int cursor, out string name)
    {
        name = "";
        if (cursor >= tokens.Count || tokens[cursor].Kind != CSharpTokenKind.Identifier) return false;
        var builder = new System.Text.StringBuilder();
        builder.Append(tokens[cursor].Text);
        cursor++;

        if (cursor + 1 < tokens.Count && tokens[cursor].Is(':') && tokens[cursor + 1].Is(':'))
        {
            builder.Append("::");
            cursor += 2;
            if (cursor >= tokens.Count || tokens[cursor].Kind != CSharpTokenKind.Identifier) return false;
            builder.Append(tokens[cursor].Text);
            cursor++;
        }

        while (cursor + 1 < tokens.Count && tokens[cursor].Is('.') && tokens[cursor + 1].Kind == CSharpTokenKind.Identifier)
        {
            builder.Append('.');
            builder.Append(tokens[cursor + 1].Text);
            cursor += 2;
        }

        name = builder.ToString();
        return true;
    }

    private static int FindMatchingBracket(List<CSharpToken> tokens, int openIndex)
    {
        var depth = 0;
        for (var i = openIndex; i < tokens.Count; i++)
        {
            if (tokens[i].Is('[')) depth++;
            else if (tokens[i].Is(']'))
            {
                depth--;
                if (depth == 0) return i;
            }
        }
        return -1;
    }

    private static bool SkipBalanced(List<CSharpToken> tokens, ref int cursor, int limit, char open, char close)
    {
        var depth = 0;
        while (cursor < limit)
        {
            if (tokens[cursor].Is(open)) depth++;
            else if (tokens[cursor].Is(close))
            {
                depth--;
                cursor++;
                if (depth == 0) return true;
                continue;
            }
            cursor++;
        }
        return false;
    }
}
