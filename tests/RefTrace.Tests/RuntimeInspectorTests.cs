using System.Diagnostics;
using System.Net.Sockets;
using System.Reflection;
using RefTrace.Cli;
using RefTrace.Runtime;
using Spectre.Console;

namespace RefTrace.Tests;

[TestClass]
public sealed class RuntimeInspectorTests(TestContext context)
{
    private static readonly DateTimeOffset Start = new(2026, 10, 25, 12, 0, 0, TimeSpan.Zero);

    [TestMethod]
    [DataRow("completed")]
    [DataRow("faulted")]
    [DataRow("other-fault")]
    [DataRow("canceled")]
    public async Task Cleanup_CompletedReaderPreservesOutcomeWithoutClosingStream(string outcome)
    {
        Task reader = outcome switch
        {
            "faulted" => Task.FromException<bool>(new IOException("Reader failed during shutdown.")),
            "other-fault" => Task.FromException<bool>(new InvalidOperationException("Reader state failed.")),
            "canceled" => Task.FromCanceled<bool>(new CancellationToken(canceled: true)),
            _ => Task.FromResult(true)
        };
        var status = reader.Status;
        await using var stream = new MemoryStream();

        await RuntimeInspector.CompleteReaderAsync(reader, stream, TimeSpan.Zero);

        Assert.AreEqual(status, reader.Status);
        Assert.IsTrue(stream.CanRead);
    }

    [TestMethod]
    public async Task Cleanup_DisposesPendingReaderAndObservesItsShutdownFailure()
    {
        var reader = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var stream = new ReaderStream(() => reader.TrySetException(new IOException("Stream closed.")));

        await RuntimeInspector.CompleteReaderAsync(reader.Task, stream, TimeSpan.FromSeconds(2));

        Assert.IsFalse(stream.CanRead);
        Assert.IsTrue(reader.Task.IsFaulted);
    }

    [TestMethod]
    public async Task Cleanup_DeadlineDoesNotReplaceCallerCancellationOrWaitForLateReader()
    {
        var reader = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var stream = new MemoryStream();
        var cancellation = new OperationCanceledException("Caller stopped the observation.");

        var actual = await Assert.ThrowsExactlyAsync<OperationCanceledException>(async () =>
        {
            try { throw cancellation; }
            finally { await RuntimeInspector.CompleteReaderAsync(reader.Task, stream, TimeSpan.Zero); }
        });

        Assert.AreSame(cancellation, actual);
        Assert.IsFalse(stream.CanRead);
        Assert.IsFalse(reader.Task.IsCompleted);
        reader.SetException(new IOException("Late failure after cleanup's deadline."));
    }

    [TestMethod]
    public void Builder_CorrelatesOutOfOrderModulesAndSeparatesClrInstances()
    {
        var builder = new RuntimeObservationBuilder();
        builder.Module(1, 42, 7, "/one.dll", "");
        builder.Assembly(1, 42, 3, "One, Version=1.0.0.0", true);
        builder.Assembly(2, 42, 4, "Two, Version=2.0.0.0", true);
        builder.CompleteRundown(1);
        var incomplete = builder.Build(99, "target", 100, Start, Start.AddSeconds(1), 0);
        Assert.IsFalse(incomplete.IsConclusive);
        builder.CompleteRundown(2);
        var complete = builder.Build(99, "target", 100, Start, Start.AddSeconds(1), 0);
        Assert.IsTrue(complete.IsConclusive);
        Assert.HasCount(2, complete.Assemblies);
        Assert.AreEqual("/one.dll", complete.Assemblies.Single(a => a.ClrInstanceId == 1).Modules.Single().IlPath);
        Assert.AreEqual(4L, complete.Assemblies.Single(a => a.ClrInstanceId == 2).AppDomainId);
    }

    [TestMethod]
    public void Builder_EmptyLostAndOrphanedObservations_DoNotProveAbsence()
    {
        var builder = new RuntimeObservationBuilder();
        builder.CompleteRundown(0);
        Assert.IsFalse(builder.Build(1, "empty", 2, Start, Start, 0).IsConclusive);
        builder.Assembly(0, 10, 1, "Example", true);
        var lost = builder.Build(1, "target", 2, Start, Start, 5);
        Assert.IsFalse(lost.IsConclusive);
        Assert.AreEqual(5L, lost.EventsLost);
        builder.Module(0, 11, 20, "/orphan.dll", "");
        Assert.IsFalse(builder.Build(1, "target", 2, Start, Start, 0).IsConclusive);
    }

    [TestMethod]
    public void Builder_PreservesLoadAndUnloadObservations()
    {
        var builder = new RuntimeObservationBuilder();
        builder.Assembly(0, 10, 1, "Example", false);
        builder.Assembly(0, 10, 1, "Example", false, unloaded: true);
        var observed = builder.Build(1, "target", 2, Start, Start, 0).Assemblies.Single();
        Assert.IsTrue(observed.LoadObserved);
        Assert.IsTrue(observed.UnloadObserved);
        Assert.IsFalse(observed.SeenInRundown);
    }

    [TestMethod]
    public void Builder_UnloadWithEmptyName_PreservesRecordedIdentityAndDomain()
    {
        var builder = new RuntimeObservationBuilder();
        builder.Assembly(1, 10, 42, "Demo, Version=1.0.0.0", false);
        builder.Assembly(1, 10, 0, "", false, unloaded: true);
        var observed = builder.Build(1, "target", 2, Start, Start, 0).Assemblies.Single();
        Assert.AreEqual("Demo, Version=1.0.0.0", observed.FullName);
        Assert.AreEqual(42L, observed.AppDomainId);
        Assert.IsTrue(observed.LoadObserved);
        Assert.IsTrue(observed.UnloadObserved);
    }

    // The library keeps the entry assembly to itself: an update that renames the member turns this red.
    [TestMethod]
    public async Task Ask_ThisProcess_NamesItsEntryAssembly()
    {
        var process = await RuntimeInspector.AskAsync(Environment.ProcessId, TimeSpan.FromSeconds(30));

        Assert.AreEqual(Assembly.GetEntryAssembly()!.GetName().Name, process?.EntryAssembly);
    }

    // A killed process leaves its socket behind, and its number goes to another program, here PID 1. A socket that nobody
    // listens on refuses the connection as such a leftover does.
    [TestMethod]
    [OSCondition(ConditionMode.Exclude, OperatingSystems.Windows)]
    public async Task Processes_LeavesOutAProgramThatOnlyHasTheNumberOfAKilledOne()
    {
        using var leftover = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        leftover.Bind(new UnixDomainSocketEndPoint(Path.Combine(Path.GetTempPath(), $"dotnet-diagnostic-1-{Environment.ProcessId}-socket")));

        var processes = await RuntimeInspector.ProcessesAsync();

        Assert.DoesNotContain(process => process.ProcessId == 1, processes);
    }

    [TestMethod]
    public void Text_ListsEachAssemblyUnderItsDirectory_TheAppsBeforeTheFrameworks()
    {
        var builder = new RuntimeObservationBuilder();
        Observe(builder, 1, "/dotnet/shared/Microsoft.NETCore.App/11.0.1/System.Runtime.dll", "System.Runtime, Version=11.0.0.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a");
        Observe(builder, 2, "/dotnet/shared/Microsoft.AspNetCore.App/11.0.1/Microsoft.AspNetCore.dll", "Microsoft.AspNetCore, Version=11.0.0.0, Culture=neutral, PublicKeyToken=adb9793829ddae60");
        Observe(builder, 3, "/shop/Shop.dll", "Shop, Version=1.2.0.0, Culture=neutral, PublicKeyToken=null");
        Observe(builder, 4, "/shop/Newtonsoft.Json.dll", "Newtonsoft.Json, Version=13.0.0.0, Culture=neutral, PublicKeyToken=30ad4fe6b2a6aeed");
        Observe(builder, 5, "/shop/plugins/Newtonsoft.Json.dll", "Newtonsoft.Json, Version=13.0.0.0, Culture=neutral, PublicKeyToken=30ad4fe6b2a6aeed");
        Observe(builder, 6, "Made.At.Runtime", "Made.At.Runtime, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null");
        builder.Assembly(0, 5, 1, "", rundown: false, unloaded: true);
        builder.CompleteRundown(0);

        var text = CliApplication.RenderRuntime(builder.Build(4711, "dotnet", 2, Start, Start.AddSeconds(1.2), 0));

        Assert.AreEqual("""
            ref runtime  PID 4711 dotnet  (2026-10-25 12:00:00Z, 1.2 s)
            COMPLETE  all 6 assemblies that were loaded in this time

            /shop
              Newtonsoft.Json 13.0.0.0
              Shop 1.2.0.0

            /shop/plugins
              Newtonsoft.Json 13.0.0.0 (unloaded)

            (no file: loaded from bytes or made at run time)
              Made.At.Runtime 0.0.0.0

            /dotnet/shared/Microsoft.AspNetCore.App/11.0.1
              Microsoft.AspNetCore 11.0.0.0

            /dotnet/shared/Microsoft.NETCore.App/11.0.1
              System.Runtime 11.0.0.0
            """, text.Replace('\\', '/'));
    }

    private static void Observe(RuntimeObservationBuilder builder, long id, string path, string name)
    {
        builder.Assembly(0, id, 1, name, rundown: true);
        builder.Module(0, id, id, path, "");
    }

    [TestMethod]
    [DataRow(1, false, 0L, "INCONCLUSIVE  assemblies can be missing: the process did not finish its list")]
    [DataRow(1, true, 5L, "INCONCLUSIVE  assemblies can be missing: 5 events were lost")]
    [DataRow(0, false, 0L, "INCONCLUSIVE  the process named no assembly; one published with Native AOT has none")]
    public void Text_OfAnIncompleteObservation_SaysWhatIsMissing(int assemblies, bool finished, long lost, string verdict)
    {
        var observed = new ObservedAssembly(0, 1, 1, "Shop, Version=1.2.0.0", SeenInRundown: true, LoadObserved: false, UnloadObserved: false, []);

        var text = CliApplication.RenderRuntime(new(4711, "shop", 2, Start, Start, "", finished, lost, Enumerable.Repeat(observed, assemblies).ToArray(), []));

        Assert.AreEqual(verdict, text.Split('\n')[1]);
    }

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task Capture_ControlledProcess_EnumeratesExistingAssembliesWithoutObserverDependencies()
    {
        await using var observerOutput = new StringWriter();
        AnsiConsole.Create(new AnsiConsoleSettings { Out = new AnsiConsoleOutput(observerOutput) }).Write(new Text("observer"));
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Name;
        var fixture = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..",
            "RefTrace.RuntimeFixture", configuration, "RefTrace.RuntimeFixture.dll"));
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, UseShellExecute = false
        };
        start.ArgumentList.Add(fixture);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Fixture did not start.");
        try
        {
            var ready = await process.StandardOutput.ReadLineAsync(context.CancellationToken)
                .AsTask().WaitAsync(TimeSpan.FromSeconds(10), context.CancellationToken);
            Assert.IsNotNull(ready);
            Assert.StartsWith("READY ", ready);
            var report = await RuntimeInspector.CaptureAsync(process.Id, TimeSpan.FromSeconds(0.2),
                TimeSpan.FromSeconds(15), context.CancellationToken);
            Assert.IsTrue(report.IsConclusive, string.Join("; ", report.Notes));
            Assert.AreEqual(process.Id, report.ProcessId);
            Assert.AreEqual(Environment.ProcessId, report.ObserverProcessId);
            Assert.AreEqual(0L, report.EventsLost);
            Assert.IsTrue(report.Assemblies.Any(a => a.FullName.StartsWith("RefTrace.Metadata,", StringComparison.Ordinal) && a.SeenInRundown));
            Assert.IsTrue(report.Assemblies.SelectMany(a => a.Modules).Any(m => m.IlPath.EndsWith("RefTrace.RuntimeFixture.dll", StringComparison.Ordinal)));
            Assert.IsFalse(report.Assemblies.Any(a => a.FullName.StartsWith("Spectre.Console,", StringComparison.Ordinal)));
            Assert.IsFalse(report.Assemblies.Any(a => a.FullName.StartsWith("Microsoft.Diagnostics.NETCore.Client,", StringComparison.Ordinal)));
        }
        finally
        {
            if (!process.HasExited)
            {
                // Cleanup must still run after the test's own token is canceled.
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try
                {
                    await process.StandardInput.WriteLineAsync(ReadOnlyMemory<char>.Empty, cleanup.Token);
                    await process.WaitForExitAsync(cleanup.Token);
                }
                catch (OperationCanceledException) when (cleanup.IsCancellationRequested)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync(CancellationToken.None);
                }
            }
        }
    }

    private sealed class ReaderStream(Action onDispose) : MemoryStream
    {
        public override ValueTask DisposeAsync()
        {
            onDispose();
            return base.DisposeAsync();
        }
    }
}
