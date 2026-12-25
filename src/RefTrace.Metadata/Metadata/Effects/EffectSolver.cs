using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;

namespace RefTrace.Metadata;

// One effect of one method, and the way to the instruction that has it: Next is the same effect in the method that
// Call leads to, and Evidence is set where the way ends.
internal sealed record EffectFact(EffectMethod Method, EffectKind Kind, OwnerPath? Owner, EffectFact? Next, CallFact? Call, DirectFact? Evidence,
    int PossibleSteps, int Length)
{
    public DirectFact Leaf => Evidence ?? Next!.Leaf;
    public EffectMethod LeafMethod => Next is null ? Method : Next.LeafMethod;
    // In the method's own body, which for an async method or an iterator is the generated MoveNext.
    public bool IsDirect => Next is null || Call!.IsFolded && Next.IsDirect;
}

// Summarizes every method until nothing changes, then finds the shortest way from each method to each effect.
internal sealed class EffectSolver
{
    // Methods that call each other in circles are read again until nothing changes. After a few rounds only what they
    // write and return may still grow, and after more nothing.
    private const int ObjectRounds = 3;
    private const int MaxRounds = 10;
    private const int OwnedKeys = 1000;

    private readonly EffectProgram _program;
    private readonly bool _cultureIsFixed;
    private readonly OwnerPaths _paths = new();
    private readonly TypeRelations _types;
    private readonly EffectSummary[] _summaries;
    private readonly MethodFacts?[] _facts;
    private readonly HashSet<int>[] _dependents;
    private readonly Dictionary<int, EffectFact>[] _effects;
    private int _current;

    public EffectSolver(EffectProgram program, bool cultureIsFixed)
    {
        _program = program;
        _cultureIsFixed = cultureIsFixed;
        _types = new(program);
        var count = program.Methods.Count;
        _summaries = [.. program.Methods.Select(m => m.HasBody && !m.Type.IsCompilerHelper ? EffectSummary.Empty : EffectSummary.NoBody)];
        _facts = new MethodFacts?[count];
        _dependents = new HashSet<int>[count];
        _effects = new Dictionary<int, EffectFact>[count];
        for (var i = 0; i < count; i++)
        {
            _dependents[i] = [];
            _effects[i] = [];
        }
        Summarize();
        FindWays();
    }

    public IEnumerable<EffectFact> EffectsOf(EffectMethod method) => _effects[method.Index].Values;

    private EffectSummary SummaryOf(EffectMethod method)
    {
        _dependents[method.Index].Add(_current);
        return _summaries[method.Index];
    }

    private void Summarize()
    {
        var order = CalleesFirst();
        var rounds = new int[order.Length];
        var isStale = new bool[order.Length];
        Array.Fill(isStale, true);
        // Sweeps in that order, so that a method in a circle is read once for all that changed since the last sweep.
        for (var goesOn = true; goesOn;)
        {
            goesOn = false;
            foreach (var index in order)
            {
                if (!isStale[index]) continue;
                isStale[index] = false;
                var method = _program.Methods[index];
                if (!method.HasBody || method.Type.IsCompilerHelper) continue;
                _current = index;
                var (summary, facts) = new MethodEffects(_program, _paths, _types, SummaryOf, _cultureIsFixed, method).Run();
                _facts[index] = facts;
                if (++rounds[index] > ObjectRounds) summary = summary.WithObjectsOf(_summaries[index]);
                if (summary.SameAs(_summaries[index]) || rounds[index] > MaxRounds) continue;
                _summaries[index] = summary;
                foreach (var dependent in _dependents[index]) isStale[dependent] = true;
                goesOn = true;
            }
        }
    }

    // Callees before their callers, so that most methods are read once.
    private int[] CalleesFirst()
    {
        var order = new List<int>(_program.Methods.Count);
        var state = new byte[_program.Methods.Count];
        var stack = new Stack<(int Method, int[] Callees, int Next)>();
        foreach (var start in _program.Methods)
        {
            if (state[start.Index] != 0) continue;
            state[start.Index] = 1;
            stack.Push((start.Index, [.. Callees(start)], 0));
            while (stack.TryPop(out var top))
            {
                if (top.Next == top.Callees.Length)
                {
                    order.Add(top.Method);
                    continue;
                }
                stack.Push(top with { Next = top.Next + 1 });
                var callee = top.Callees[top.Next];
                if (state[callee] != 0) continue;
                state[callee] = 1;
                stack.Push((callee, [.. Callees(_program.Methods[callee])], 0));
            }
        }
        return [.. order];
    }

    private IEnumerable<int> Callees(EffectMethod method)
    {
        if (method.StateMachineBody is { } body) yield return body.Index;
        if (!method.HasBody) yield break;
        foreach (var operation in method.Operations)
        {
            if (operation.Code is not (ILOpCode.Call or ILOpCode.Callvirt or ILOpCode.Newobj or ILOpCode.Ldftn or ILOpCode.Ldvirtftn)) continue;
            var called = _program.MethodOf(method.Assembly, MetadataTokens.EntityHandle(operation.Operand));
            if (called.Definition is not { } definition) continue;
            if (definition.HasBody) yield return definition.Index;
            else
                foreach (var implementation in _program.Implementations(called, null).Take(EffectProgram.MaxImplementations)) yield return implementation.Index;
        }
    }

    private static int KeyOf(EffectKind kind, OwnerPath? owner) => owner is null ? (int)kind : OwnedKeys + owner.Id;

    // Shortest ways first, and a way without a possible step before any way with one.
    private void FindWays()
    {
        var callers = new List<(EffectMethod Caller, CallFact Call)>[_program.Methods.Count];
        var writers = new Dictionary<(int Callee, int Path), List<(EffectMethod Caller, WriteThroughCall Write)>>();
        var pending = new PriorityQueue<EffectFact, (int Possible, int Length, int Sequence)>();
        var sequence = 0;
        void Reach(EffectFact fact)
        {
            if (!_effects[fact.Method.Index].ContainsKey(KeyOf(fact.Kind, fact.Owner)))
                pending.Enqueue(fact, (fact.PossibleSteps, fact.Length, sequence++));
        }

        var written = _facts.Where(f => f is not null).SelectMany(f => f!.StaticWrites).ToHashSet();
        foreach (var method in _program.Methods)
        {
            foreach (var fact in DeclaredEffects(method)) Reach(new(method, fact.Kind, null, null, null, fact, 0, 1));
            if (_facts[method.Index] is not { } facts) continue;
            // A write says more than the read before it, so it is the one that is kept.
            foreach (var fact in facts.Direct.Where(f => f.Reads is null || !EffectProgram.IsSettled(f.Reads, written)).OrderBy(f => f.Reads is not null)) Reach(new(method, fact.Kind, fact.Owner, null, null, fact, 0, 1));
            foreach (var call in facts.Calls) (callers[call.Callee.Index] ??= []).Add((method, call));
            foreach (var write in facts.Writes)
            {
                var key = (write.Call.Callee.Index, write.CalleePath.Id);
                if (!writers.TryGetValue(key, out var list)) writers[key] = list = [];
                list.Add((method, write));
            }
        }
        while (pending.TryDequeue(out var fact, out _))
        {
            if (!_effects[fact.Method.Index].TryAdd(KeyOf(fact.Kind, fact.Owner), fact)) continue;
            if (fact.Owner is null)
                foreach (var (caller, call) in callers[fact.Method.Index] ?? []) Reach(Through(caller, fact.Kind, null, call, fact));
            else if (writers.TryGetValue((fact.Method.Index, fact.Owner.Id), out var list))
                foreach (var (caller, write) in list) Reach(Through(caller, EffectKind.MutableStatic, write.Owner, write.Call, fact));
        }
    }

    private static EffectFact Through(EffectMethod caller, EffectKind kind, OwnerPath? owner, CallFact call, EffectFact next)
        => new(caller, kind, owner, next, call, null, next.PossibleSteps + (call.Declared is null ? 0 : 1), next.Length + (call.IsFolded ? 0 : 1));

    // What the declaration alone says.
    private static IEnumerable<DirectFact> DeclaredEffects(EffectMethod method)
    {
        var self = new EffectTarget(method.Assembly.Name, method.Type.Name, method.Name);
        if (method.IsAsyncVoid)
            yield return new(EffectKind.AsyncVoid, null, 0, "MethodSignature", self, "Async method returns void; unhandled exceptions cannot be awaited by callers.");
        if (method.IsPInvoke)
            yield return new(EffectKind.Unsafe, null, 0, "PInvoke", self, "Declares a P/Invoke native call.");
        else if (method.HasPointerSignature)
            yield return new(EffectKind.Unsafe, null, 0, "MethodSignature", self, "Method signature uses an unmanaged pointer type.");
        if (!method.HasBody || method.Type.IsCompilerHelper) yield break;
        var locals = method.Body.LocalSignature;
        if (!locals.IsNil && method.Assembly.Reader.GetStandaloneSignature(locals).DecodeLocalSignature(method.Assembly.Types, null).Any(HoldsPointer))
            yield return new(EffectKind.Unsafe, null, 0, "LocalSignature", self, "Method declares an unmanaged pointer local variable.");
    }

    private static bool HoldsPointer(EffectType type)
        => type.Kind is EffectTypeKind.Pointer or EffectTypeKind.FunctionPointer || type.Arguments.Any(HoldsPointer);
}
