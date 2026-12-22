using System.Reflection;
using RefTrace.EffectsFixture;
using RefTrace.Metadata;

namespace RefTrace.Tests;

// Every method of tests/RefTrace.EffectsFixture that has [Effects(…)] says which categories it has to have, and
// [Effects] alone that it is pure.
[TestClass]
public sealed class EffectsFixtureTests
{
    private const BindingFlags Declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;
    private static readonly Assembly Fixture = typeof(EffectsAttribute).Assembly;
    private static readonly Dictionary<int, MethodEffectSummary> Reported = EffectsInspector.Read([Fixture.Location], new()).Methods
        .ToDictionary(m => Convert.ToInt32(m.Token, 16));

    public static IEnumerable<object[]> Cases()
        => from type in Fixture.GetTypes()
           from method in type.GetMethods(Declared).Concat<MethodBase>(type.GetConstructors(Declared))
           let expected = method.GetCustomAttribute<EffectsAttribute>()
           where expected is not null
           select new object[] { $"{type.Name}.{method.Name}", method.MetadataToken, expected.Categories };

    [TestMethod]
    [DynamicData(nameof(Cases))]
    public void Method_HasExactlyTheDeclaredEffects(string name, int token, IReadOnlyList<string> expected)
    {
        var summary = Reported[token];
        var found = summary.Findings.Select(f => $"{f.Category}: {string.Join(" -> ", f.WitnessPath)}: {f.Evidence.Reason}");
        Assert.AreEqual(string.Join(", ", expected.Order(StringComparer.Ordinal)), string.Join(", ", summary.Findings.Select(f => f.Category)),
            $"{name} reports {string.Join(" | ", found)}");
    }
}
