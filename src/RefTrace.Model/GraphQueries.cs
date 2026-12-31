using System.Collections.Immutable;
using System.IO.Enumeration;
using Ward;

namespace RefTrace.Core;

[Ward.FunctionalCore]
public sealed record PolicyFailure(string Code, string Message);

[Ward.FunctionalCore]
public static class GraphQueries
{
    public static DependencyTrace Explain(DependencyGraph graph, string dependency)
    {
        var nodes = IndexNodes(graph.Nodes);
        if (!nodes.ContainsKey(dependency))
        {
            return new(dependency, false, []);
        }

        var outgoing = IndexOutgoing(graph.Edges);
        var (visited, previous) = BuildParents(graph.RootId, outgoing);
        var path = TraceBack(dependency, nodes, visited, previous);
        // Along the reversed edges the dependency reaches everything that leads to it.
        var (leading, _) = BuildParents(dependency, IndexOutgoing([.. graph.Edges.Select(static edge => edge with { From = edge.To, To = edge.From })]));
        return new(dependency, !path.IsEmpty, path)
        {
            AlsoThrough = [.. outgoing.GetValueOrDefault(graph.RootId, []).Where(id => leading.Contains(id)
                && !path.Any(node => string.Equals(node.Id, id, StringComparison.OrdinalIgnoreCase)))]
        };
    }

    public static Result<PolicyReport, PolicyFailure> Check(
        DependencyGraph graph,
        EquatableArray<string> forbiddenPackages,
        EquatableArray<string> forbiddenProjects,
        bool ignoreProjectPathCase)
    {
        if (forbiddenPackages.Length + forbiddenProjects.Length == 0
            || forbiddenPackages.Concat(forbiddenProjects).Any(string.IsNullOrWhiteSpace))
        {
            return new Error<PolicyFailure>(new("invalid-argument",
                "Specify at least one nonempty --forbid-package or --forbid-project pattern."));
        }

        if (!graph.UnresolvedDeclarations.IsEmpty)
        {
            return new Error<PolicyFailure>(new("inconclusive-policy",
                "Cannot certify dependency isolation: some declared dependencies are absent from the selected target (possibly pruned). Inspect unresolvedDeclarations first."));
        }

        var unresolved = graph.Nodes
            .Where(static n => n.Kind == "unresolved")
            .Select(static n => n.Id)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToImmutableArray();
        if (unresolved.Any(id => forbiddenPackages.Concat(forbiddenProjects)
            .Any(pattern => FileSystemName.MatchesSimpleExpression(pattern, id, ignoreCase: true))))
        {
            return new Error<PolicyFailure>(new("inconclusive-policy",
                "A forbidden pattern matches an unresolved dependency constraint. No pass/fail conclusion can be drawn for that dependency."));
        }

        EquatableArray<string> distinctPackages = [.. forbiddenPackages.Distinct(StringComparer.Ordinal)];
        EquatableArray<string> distinctProjects = [.. forbiddenProjects.Distinct(StringComparer.Ordinal)];
        var matches = ImmutableArray.CreateBuilder<(string Pattern, DependencyNode Node)>();
        foreach (var node in graph.Nodes)
        {
            EquatableArray<string> patterns = node.Kind switch
            {
                "package" => distinctPackages,
                "project" => distinctProjects,
                _ => [],
            };
            foreach (var pattern in patterns.Where(pattern => MatchesNode(node, pattern, ignoreProjectPathCase)))
            {
                matches.Add((pattern, node));
            }
        }

        if (matches.Count == 0)
        {
            return new Ok<PolicyReport>(new(graph.SourcePath, graph.Target, true, [], unresolved));
        }

        var nodes = IndexNodes(graph.Nodes);
        var outgoing = IndexOutgoing(graph.Edges);
        var (visited, previous) = BuildParents(graph.RootId, outgoing);
        var violations = ImmutableArray.CreateBuilder<PolicyViolation>(matches.Count);
        foreach (var (pattern, node) in matches)
        {
            violations.Add(new(pattern, node, TraceBack(node.Id, nodes, visited, previous)));
        }

        return new Ok<PolicyReport>(new(graph.SourcePath, graph.Target, false, violations.ToImmutable(), unresolved));
    }

    // The ID of a project is its package ID, such as ANcpLua.Ward for Ward.Analyzers.csproj, so its file counts as well. A
    // rule with a slash is about the path and one without about the file: Core* is not everything below a folder Core.
    private static bool MatchesNode(DependencyNode node, string pattern, bool ignoreProjectPathCase)
    {
        if (FileSystemName.MatchesSimpleExpression(pattern, node.Id, ignoreCase: true)) return true;
        if (node is not { Kind: "project", ProjectPath: not null }) return false;
        var (rule, path) = (pattern.Replace('\\', '/'), node.ProjectPath.Replace('\\', '/'));
        var file = path[(path.LastIndexOf('/') + 1)..];
        return FileSystemName.MatchesSimpleExpression(rule, path, ignoreProjectPathCase)
            || (rule.Contains('/') ? FileSystemName.MatchesSimpleExpression("*/" + rule, path, ignoreProjectPathCase)
                : FileSystemName.MatchesSimpleExpression(rule, file, ignoreCase: true) || FileSystemName.MatchesSimpleExpression(rule + ".??proj", file, ignoreCase: true));
    }

    private static Dictionary<string, DependencyNode> IndexNodes(EquatableArray<DependencyNode> nodes)
    {
        var map = new Dictionary<string, DependencyNode>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in nodes)
        {
            map[node.Id] = node;
        }
        return map;
    }

    private static Dictionary<string, ImmutableArray<string>> IndexOutgoing(EquatableArray<DependencyEdge> edges)
    {
        var grouped = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var edge in edges)
        {
            if (!grouped.TryGetValue(edge.From, out var targets))
            {
                targets = [];
                grouped[edge.From] = targets;
            }
            targets.Add(edge.To);
        }

        var map = new Dictionary<string, ImmutableArray<string>>(grouped.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (from, targets) in grouped)
        {
            map[from] = [.. targets.Order(StringComparer.OrdinalIgnoreCase)];
        }
        return map;
    }

    private static (HashSet<string> Visited, Dictionary<string, string> Previous) BuildParents(
        string rootId,
        Dictionary<string, ImmutableArray<string>> outgoing)
    {
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { rootId };
        var previous = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Queue<string>();
        pending.Enqueue(rootId);

        while (pending.TryDequeue(out var current))
        {
            if (!outgoing.TryGetValue(current, out var targets)) continue;
            foreach (var target in targets)
            {
                if (visited.Add(target))
                {
                    previous[target] = current;
                    pending.Enqueue(target);
                }
            }
        }

        return (visited, previous);
    }

    private static ImmutableArray<DependencyNode> TraceBack(
        string destination,
        Dictionary<string, DependencyNode> nodes,
        HashSet<string> visited,
        Dictionary<string, string> previous)
    {
        if (!visited.Contains(destination)) return [];

        var reversed = new List<DependencyNode>();
        var current = destination;
        while (true)
        {
            if (nodes.TryGetValue(current, out var node))
            {
                reversed.Add(node);
            }
            if (!previous.TryGetValue(current, out var parent)) break;
            current = parent;
        }
        reversed.Reverse();
        return [.. reversed];
    }
}
