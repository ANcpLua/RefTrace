using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.InteropServices;
using RefTrace.Metadata;

namespace RefTrace.Tests
{
    [TestClass]
    public sealed class EffectsOptimizationTests
    {
        private static readonly string TestAssembly = typeof(EffectsOptimizationTests).Assembly.Location;

        private static MethodEffectSummary Inspect(string typeSuffix, string methodName)
        {
            var report = EffectsInspector.Read([TestAssembly], new EffectsQuery { Types = [$"RefTrace.EffectsSoundnessFixtures.{typeSuffix}"], Method = methodName });
            return report.Methods.Single(m => m.Method == methodName);
        }

        [TestMethod]
        public void OutAttributeOnReferenceArray_StillReportsMutatesArgument()
        {
            var summary = Inspect("OutAttributeSamples", "WriteOutBuffer");
            Assert.IsTrue(summary.Findings.Any(f => f.Category == "mutates-argument"),
                "Writing into a non-byref [Out] byte[] parameter mutates the caller's array.");
        }

        [TestMethod]
        public void ConditionalFormatString_DoesNotFreezeRoundTripLiteral()
        {
            var summary = Inspect("CultureMergeSamples", "ConditionalDateFormat");
            Assert.IsTrue(summary.Findings.Any(f => f.Category == "environment"),
                "d.ToString(iso ? \"O\" : \"G\") can format with \"G\" in the current culture and must not freeze \"O\".");
        }

        [TestMethod]
        public void ExplicitNullCultureOnStringAndGuidV7WithTimestamp_AreFlagged()
        {
            var upper = Inspect("CultureMergeSamples", "StringUpperNullCulture");
            Assert.IsTrue(upper.Findings.Any(f => f.Category == "environment"),
                "string.ToUpper(null) falls back to CultureInfo.CurrentCulture.");

            var compare = Inspect("CultureMergeSamples", "StringCompareNullCulture");
            Assert.IsTrue(compare.Findings.Any(f => f.Category == "environment"),
                "string.Compare(..., null) falls back to CultureInfo.CurrentCulture.");

            var guidV7 = Inspect("CultureMergeSamples", "GuidV7WithTimestamp");
            Assert.IsTrue(guidV7.Findings.Any(f => f.Category == "non-determinism"),
                "Guid.CreateVersion7(DateTimeOffset) still generates random bits on every call.");
        }

        [TestMethod]
        public void NewSlotShadowingMethod_IsNotTreatedAsBaseOverride()
        {
            var summary = Inspect("NewSlotSamples", "CallBasePure");
            Assert.IsTrue(summary.PureInScannedAssemblies,
                "A derived `new virtual` method does not override the base vtable slot and must not pollute calls through Base.");
        }

        [TestMethod]
        public void BinaryWriterSinkAndArrayCopyTo_ReportArgumentMutation()
        {
            var writer = Inspect("SinkAndCopySamples", "WriteToBinaryWriter");
            Assert.IsTrue(writer.Findings.Any(f => f.Category == "mutates-argument"),
                "Writing to a passed BinaryWriter must report mutates-argument.");

            var copyMutate = Inspect("SinkAndCopySamples", "CopyAndMutateCopiedElement");
            Assert.IsTrue(copyMutate.Findings.Any(f => f.Category == "mutates-argument"),
                "Elements copied via Array.CopyTo into a local array still alias caller's elements.");
        }

        [TestMethod]
        public void NonVirtualBaseDelegate_DoesNotDispatchVirtuallyToDerivedOverride()
        {
            var summary = Inspect("BaseDelegateSamples", "InvokeBaseDelegate");
            Assert.IsTrue(summary.PureInScannedAssemblies,
                "A delegate built with ldftn (base.Compute) calls Base.Compute non-virtually and must not reach Derived.Compute.");
        }

        [TestMethod]
        public void NegatedIntLiteral_IsNotMisreadAsCurrentCultureComparison()
        {
            var summary = Inspect("UnaryLiteralSamples", "CompareWithNegatedOne");
            Assert.IsFalse(summary.Findings.Any(f => f.Category == "environment"),
                "ldc.i4.1; neg produces -1, not StringComparison.CurrentCultureIgnoreCase (1).");
        }

        [TestMethod]
        public void MalformedRuntimeConfig_DoesNotCrashEffectsRead()
        {
            var tempDir = Path.Combine(Path.GetTempPath(), "reftrace-bad-rtcfg-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                var dll = Path.Combine(tempDir, "RefTrace.Tests.dll");
                File.Copy(TestAssembly, dll);
                File.WriteAllText(Path.ChangeExtension(dll, ".runtimeconfig.json"), "{ invalid json");

                var report = EffectsInspector.Read([dll], new EffectsQuery { Types = ["RefTrace.EffectsSoundnessFixtures.CultureMergeSamples"], Method = "StringUpperNullCulture" });
                Assert.IsTrue(report.Methods.Single().Findings.Any(f => f.Category == "environment"));
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [TestMethod]
        public void AotAnnotationsOnFieldAndParameter_ResolveReadableOwnerNames()
        {
            var report = AotInspector.Read(TestAssembly);
            Assert.IsTrue(report.Annotations.Any(a => a.Owner.EndsWith("OwnerResolutionSample.AnnotatedField", StringComparison.Ordinal)),
                "Field-level [DynamicallyAccessedMembers] should resolve declaring type and field name instead of a raw token.");
            Assert.IsTrue(report.Annotations.Any(a => a.Owner.EndsWith("OwnerResolutionSample.AnnotatedParam(target)", StringComparison.Ordinal)),
                "Parameter-level [DynamicallyAccessedMembers] should resolve owning method and parameter name.");
        }
    }
}

namespace RefTrace.EffectsSoundnessFixtures
{
    public static class OutAttributeSamples
    {
        public static void WriteOutBuffer([Out] byte[] buffer)
        {
            if (buffer.Length > 0) buffer[0] = 42;
        }
    }

    public static class CultureMergeSamples
    {
        public static string ConditionalDateFormat(DateTime value, bool iso)
#pragma warning disable CA1305 // fixture: intentional culture-sensitive conditional format string for effects soundness test
            => value.ToString(iso ? "O" : "G");
#pragma warning restore CA1305

        public static string StringUpperNullCulture(string value)
            => value.ToUpper(null);

        public static int StringCompareNullCulture(string a, string b)
#pragma warning disable CA1309 // fixture: intentional null CultureInfo string.Compare for effects soundness test
            => string.Compare(a, b, ignoreCase: true, culture: null);
#pragma warning restore CA1309

        public static Guid GuidV7WithTimestamp(DateTimeOffset timestamp)
            => Guid.CreateVersion7(timestamp);
    }

    public class NewSlotBase
    {
        public virtual int Work(int x) => x + 1;
    }

    public class NewSlotDerived : NewSlotBase
    {
        public new virtual int Work(int x) => x + DateTime.UtcNow.Second;
    }

    public static class NewSlotSamples
    {
        public static int CallBasePure(NewSlotBase instance, int x) => instance.Work(x);
    }

    public sealed class MutableItem
    {
        public int Count;
    }

    public static class SinkAndCopySamples
    {
        public static void WriteToBinaryWriter(BinaryWriter writer) => writer.Write(123);

        public static void CopyAndMutateCopiedElement(MutableItem[] source)
        {
            var copy = new MutableItem[source.Length];
            source.CopyTo(copy, 0);
            if (copy.Length > 0) copy[0].Count = 99;
        }
    }

    public class BaseDelegateParent
    {
        public virtual int Compute(int x) => x * 2;
    }

    public sealed class BaseDelegateChild : BaseDelegateParent
    {
        public override int Compute(int x) => x + DateTime.UtcNow.Second;

        public int InvokeBase(int x)
        {
            Func<int, int> fn = base.Compute;
            return fn(x);
        }
    }

    public static class BaseDelegateSamples
    {
        public static int InvokeBaseDelegate(BaseDelegateChild child, int x) => child.InvokeBase(x);
    }

    public static class UnaryLiteralSamples
    {
        public static bool CompareWithNegatedOne(string a, string b)
        {
            var one = 1;
            var neg = -one;
            return string.Equals(a, b, neg == -1 ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
        }
    }

    public static class OwnerResolutionSample
    {
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
        public static Type? AnnotatedField;

        public static void AnnotatedParam([DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicMethods)] Type target)
        {
            _ = target;
        }
    }
}
