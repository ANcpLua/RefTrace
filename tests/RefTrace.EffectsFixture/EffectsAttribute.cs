namespace RefTrace.EffectsFixture;

/// <summary>The categories `ref effects` has to report for the method; none for a pure one.</summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Constructor)]
public sealed class EffectsAttribute(params string[] categories) : Attribute
{
    public IReadOnlyList<string> Categories { get; } = categories;
}
