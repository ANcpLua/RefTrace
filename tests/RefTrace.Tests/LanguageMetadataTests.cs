using RefTrace.Core;
using RefTrace.Metadata;

namespace RefTrace.Tests;

// tests/RefTrace.LanguageFixture holds C# 15 and .NET 11 constructs compiled by the pinned SDK.
[TestClass]
public sealed class LanguageMetadataTests
{
    private const string Namespace = "RefTrace.LanguageFixture.";

    internal static string FixturePath()
    {
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Name;
        return Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..",
            "RefTrace.LanguageFixture", configuration, "RefTrace.LanguageFixture.dll"));
    }

    private static AssemblyReport Read() => AssemblyInspector.Read(FixturePath(), "*");

    private static ApiType Type(AssemblyReport report, string name) => report.Types.Single(t => t.Name == Namespace + name);

    [TestMethod]
    public void Union_DeclarationAndHandWrittenType_ListTheirCases()
    {
        var report = Read();
        foreach (var name in new[] { "Outcome", "HandWrittenOutcome" })
        {
            var union = Type(report, name);
            Assert.AreEqual("struct", union.Kind, name);
            CollectionAssert.AreEqual(new[] { Namespace + "Approved", Namespace + "Declined" }, union.UnionCases!.Value.ToArray(), name);
            // The declared union's Value getter implements IUnion.Value and is final, not virtual.
            Assert.AreEqual("public System.Object Value { get:public; }", union.Members.Single(m => m.Name == "Value").Signature, name);
        }
        Assert.IsNull(Type(report, "Approved").UnionCases);
        // An in parameter is still the value type.
        CollectionAssert.AreEqual(new[] { "System.Int32", "System.String" }, Type(report, "Measurement").UnionCases!.Value.ToArray());
        // Constructor fallback must accept only value and `in` parameters, never `ref`, `out`, `[In] ref`, or `ref readonly`.
        CollectionAssert.AreEqual(new[] { "System.Int32", "System.String" }, Type(report, "StrictUnion").UnionCases!.Value.ToArray());
    }

    [TestMethod]
    [DataRow("ProvidedOutcome", new[] { Namespace + "Approved", Namespace + "Declined", "System.Int64" })]
    [DataRow("Outcomes`1+Result`1", new[] { "TInner" })]
    public void Union_ProviderCasesComeFromEligibleFactories(string name, string[] expectedCases)
    {
        CollectionAssert.AreEqual(expectedCases, Type(Read(), name).UnionCases!.Value.ToArray());
    }

    [TestMethod]
    public void Closed_RecordsDirectSubtypesAndLeavesOpenChildrenOpen()
    {
        var report = Read();
        var shape = Type(report, "Shape");
        CollectionAssert.AreEqual(new[] { "closed" }, shape.Modifiers.ToArray());
        CollectionAssert.AreEqual(new[] { Namespace + "Circle", Namespace + "Polygon" }, shape.ClosedDerivedTypes!.Value.ToArray());
        var polygon = Type(report, "Polygon");
        Assert.IsEmpty(polygon.Modifiers);
        Assert.IsNull(polygon.ClosedDerivedTypes);
        Assert.AreEqual(Namespace + "Polygon", Type(report, "Square").BaseType);
        CollectionAssert.AreEqual(new[] { "sealed" }, Type(report, "Circle").Modifiers.ToArray());
    }

    [TestMethod]
    public void ExtensionBlock_ShowsDeclaredMembersWithTheirReceiverAndNoScaffolding()
    {
        var report = Read();
        Assert.IsFalse(report.Types.Any(t => t.Name.Contains("<G>$", StringComparison.Ordinal) || t.Name.Contains("<M>$", StringComparison.Ordinal)));
        var extensions = Type(report, "BufferExtensions");
        CollectionAssert.AreEqual(new[] { "static" }, extensions.Modifiers.ToArray());
        var property = extensions.Members.Single(m => m is { Name: "IsEmpty", Kind: "property" });
        Assert.AreEqual(new ApiParameter("buffer", Namespace + "Buffer", "value", false, null), property.Receiver);
        Assert.AreEqual("extension(RefTrace.LanguageFixture.Buffer buffer) public System.Boolean IsEmpty { get:public; }", property.Signature);
        var indexer = extensions.Members.Single(m => m is { Name: "Item", Kind: "property" });
        Assert.AreEqual("index", indexer.Parameters.Single().Name);
        CollectionAssert.AreEqual(new[] { "get:public", "set:public" }, indexer.Accessors.ToArray());
        Assert.IsNotNull(indexer.Receiver);
        // The static implementation methods are what compiled callers bind to; they stay visible.
        var implementation = extensions.Members.Single(m => m.Name == "get_IsEmpty");
        Assert.IsTrue(implementation.IsStatic);
        Assert.IsNull(implementation.Receiver);
        Assert.AreEqual(Namespace + "Buffer", implementation.Parameters.Single().Type);

        // A generic block shows its own type parameter and constraint, not the grouping type's $T0.
        var generic = Type(report, "ListExtensions").Members.Single(m => m is { Name: "FirstOrNull", Kind: "property" });
        Assert.AreEqual("T", generic.Type);
        Assert.AreEqual("T", generic.ExtensionGenericParameters!.Value.Single().Name);
        CollectionAssert.AreEqual(new[] { "class" }, generic.ExtensionGenericParameters!.Value.Single().Constraints.ToArray());
        Assert.StartsWith("extension<T>(System.Collections.Generic.List`1<T> list) where T : class public T FirstOrNull", generic.Signature);
    }

    [TestMethod]
    public void RuntimeAsync_KeepsTheDeclaredSignatureAndReflectionNamesTheDeclaredMethod()
    {
        var lookups = Type(Read(), "Lookups");
        var runtimeAsync = lookups.Members.Single(m => m.Name == "RuntimeAsync");
        var stateMachine = lookups.Members.Single(m => m.Name == "StateMachine");
        Assert.AreEqual(runtimeAsync.Signature.Replace("RuntimeAsync(", "StateMachine(", StringComparison.Ordinal), stateMachine.Signature);

        var findings = ReflectionInspector.Read(FixturePath()).Findings;
        var direct = findings.Single(f => f.Caller == Namespace + "Lookups.RuntimeAsync");
        Assert.IsNull(direct.DeclaredMethod);
        var lowered = findings.Single(f => f.DeclaredMethod == Namespace + "Lookups.StateMachine");
        Assert.StartsWith(Namespace + "Lookups+<StateMachine>", lowered.Caller);
        Assert.EndsWith(".MoveNext", lowered.Caller);
        Assert.StartsWith("0x06", lowered.DeclaredMethodToken);
        Assert.AreNotEqual(lowered.CallerToken, lowered.DeclaredMethodToken);
        Assert.AreEqual("GetType", lowered.TargetMember);
    }

    [TestMethod]
    public void ExtendedLayout_RecordsTheKindAndReportsAReferenceFieldWithoutLoadingTheType()
    {
        var report = Read();
        var valid = Type(report, "NativeHeader");
        Assert.AreEqual("extended CStruct", valid.Layout);
        Assert.IsEmpty(valid.Notes);
        var broken = Type(report, "BrokenHeader");
        Assert.AreEqual("extended CStruct", broken.Layout);
        var note = broken.Notes.Single();
        Assert.Contains("'Name' (System.String)", note);
        Assert.Contains("TypeLoadException", note);
        Assert.AreEqual("sequential", Type(report, "Outcome").Layout);
        Assert.Contains("a value type with auto layout", Type(report, "AutoHolder").Notes.Single());
        Assert.Contains("holds field 'Inner' of RefTrace.LanguageFixture.Wrapper, which holds field 'Name' of RefTrace.LanguageFixture.Named, which is a reference type",
            Type(report, "DeepHolder").Notes.Single());
        // A generic value type with an unconditional reference field is rejected rather than left undecided.
        var genericRefNote = Type(report, "GenericRefHolder").Notes.Single();
        Assert.Contains("holds field 'Label' of RefTrace.LanguageFixture.GenericWithRef`1, which is a reference type", genericRefNote);
        Assert.Contains("TypeLoadException", genericRefNote);
        // A reference-constrained type parameter is unconditionally a reference type.
        var refParamNote = Type(report, "RefConstrainedHeader`1").Notes.Single();
        Assert.Contains("is a reference-constrained type parameter", refParamNote);
        Assert.Contains("TypeLoadException", refParamNote);
    }

    [TestMethod]
    public void Generics_ReportUnmanagedAndAllowsRefStructConstraints()
    {
        var modern = Type(Read(), "ModernConstraints`2");
        var parameters = modern.GenericParameters.AsSpan();
        Assert.AreEqual(2, parameters.Length);
        Assert.Contains("unmanaged", parameters[0].Constraints);
        Assert.Contains("allows ref struct", parameters[1].Constraints);
    }

    [TestMethod]
    public void MemorySafety_MarksRequiresUnsafeMembersUnderTheUpdatedRules()
    {
        var report = Read();
        Assert.AreEqual(2, report.MemorySafetyRulesVersion);
        var memory = Type(report, "Memory");
        var read = memory.Members.Single(m => m.Name == "Read");
        Assert.IsTrue(read.RequiresUnsafe);
        Assert.Contains("public static unsafe System.Byte Read(", read.Signature);
        Assert.IsFalse(memory.Members.Single(m => m.Name == "Copy").RequiresUnsafe);
    }

    [TestMethod]
    public void MemorySafety_WithoutModuleRules_LeavesRequiresUnsafeUnknown()
    {
        var report = AssemblyInspector.Read(typeof(ApiFixture).Assembly.Location, "RefTrace.Tests.ApiFixture");
        Assert.IsNull(report.MemorySafetyRulesVersion);
        Assert.IsTrue(report.Types.Single().Members.All(m => m.RequiresUnsafe is null));
    }

    [TestMethod]
    public void Stability_ExperimentalAndObsoleteMarkersAreReadFromTypesAndMembers()
    {
        var report = Read();
        var preview = Type(report, "Preview");
        Assert.AreEqual("FIX001", preview.Experimental);
        Assert.AreEqual("[experimental FIX001] sealed class RefTrace.LanguageFixture.Preview", ApiText.Declaration(preview));
        // A member and a nested type carry what the containing type says.
        Assert.AreEqual("[experimental FIX001] public static System.Void Member()", ApiText.Line(preview.Members.Single(m => m.Name == "Member")));
        Assert.AreEqual("FIX001", Type(report, "Preview+Nested").Experimental);

        var stable = Type(report, "Stable");
        Assert.IsNull(stable.Experimental);
        Assert.IsNull(stable.Obsolete);
        string Line(string name) => ApiText.Line(stable.Members.Single(m => m.Name == name));
        Assert.AreEqual("[experimental FIX002] public static System.Void Trial()", Line("Trial"));
        Assert.AreEqual("[obsolete: Use Current instead.] public System.Void Old()", Line("Old"));
        Assert.AreEqual("[obsolete error: Removed. See the notes.] public System.Int32 Gone { get:public; set:public; }", Line("Gone"));
        Assert.AreEqual("[obsolete] public System.Int32 Plain", Line("Plain"));
        Assert.AreEqual("public static System.Void Current()", Line("Current"));
        Assert.IsTrue(stable.Members.Single(m => m.Name == "Gone").ObsoleteIsError);
        Assert.IsNull(stable.Members.Single(m => m.Name == "Old").ObsoleteIsError);
        var softOld = stable.Members.Single(m => m.Name == "SoftOld");
        Assert.AreEqual("Soft warning.", softOld.Obsolete);
        Assert.IsNull(softOld.ObsoleteIsError);
    }

    [TestMethod]
    public void Stability_CompilerRequiredObsoleteMarkersAreNotApiStatements()
    {
        var report = Read();
        // required members put [Obsolete(error: true)] and [CompilerFeatureRequired] on the constructor; a ref struct gets both on the type.
        var constructor = Type(report, "Stable").Members.Single(m => m.Kind == "constructor");
        Assert.IsNull(constructor.Obsolete);
        Assert.AreEqual("public System.Void .ctor()", ApiText.Line(constructor));
        var window = Type(report, "Window");
        Assert.IsNull(window.Obsolete);
        CollectionAssert.Contains(window.Modifiers.ToArray(), "ref");
        // A user-authored [Obsolete] on a ref struct is still reported alongside [CompilerFeatureRequired].
        var legacyWindow = Type(report, "LegacyWindow");
        Assert.AreEqual("Use Window instead.", legacyWindow.Obsolete);
        Assert.IsNull(legacyWindow.ObsoleteIsError);
    }
}
