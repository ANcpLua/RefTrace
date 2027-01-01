using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Runtime.CompilerServices;
using Microsoft.Diagnostics.NETCore.Client;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Parsers.Clr;
using RefTrace.Core;

namespace RefTrace.Runtime;

public static class RuntimeInspector
{
    public static async Task<IReadOnlyList<DiagnosticProcess>> ProcessesAsync()
    {
        var asked = await Task.WhenAll(DiagnosticsClient.GetPublishedProcesses().Order()
            .Select(static pid => AskAsync(pid, TimeSpan.FromMilliseconds(500)))).ConfigureAwait(false);
        return [.. asked.OfType<DiagnosticProcess>()];
    }

    internal static async Task<DiagnosticProcess?> AskAsync(int pid, TimeSpan patience)
    {
        var name = "";
        try
        {
            using var process = Process.GetProcessById(pid);
            name = process.ProcessName;
            return new(pid, name, await Task.Run(() => EntryAssembly(ProcessInfo(new DiagnosticsClient(pid)))).WaitAsync(patience).ConfigureAwait(false));
        }
        // The process ended, or a killed one left its port behind and its number belongs to another program now.
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or Win32Exception or ServerNotAvailableException) { return null; }
        // It is there and gives no answer.
        catch (Exception exception) when (exception is TimeoutException or DiagnosticsClientException or IOException or UnauthorizedAccessException) { return new(pid, name); }
    }

    // A process started as `dotnet App.dll` is only called "dotnet". Its port knows the app, and the library keeps that internal.
    private const string Info = "Microsoft.Diagnostics.NETCore.Client.ProcessInfo, Microsoft.Diagnostics.NETCore.Client";
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "GetProcessInfo")]
    [return: UnsafeAccessorType(Info)]
    private static extern object ProcessInfo(DiagnosticsClient client);
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_ManagedEntrypointAssemblyName")]
    private static extern string? EntryAssembly([UnsafeAccessorType(Info)] object info);

    public static async Task<RuntimeReport> CaptureAsync(int processId, TimeSpan duration,
        TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (processId <= 0) throw new InspectionException("invalid-argument", "--pid must be a positive process ID.");
        if (duration < TimeSpan.FromMilliseconds(100) || duration > TimeSpan.FromSeconds(30))
            throw new InspectionException("invalid-argument", "--seconds must be between 0.1 and 30.");
        if (timeout <= duration || timeout > TimeSpan.FromMinutes(5))
            throw new InspectionException("invalid-argument", "--timeout must exceed --seconds and cannot exceed 300 seconds.");

        string processName;
        try
        {
            using var process = Process.GetProcessById(processId);
            processName = process.ProcessName;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            throw new InspectionException("diagnostics-unavailable",
                $"Cannot observe process {processId}: {ex.Message}");
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        var started = TimeProvider.System.GetUtcNow();
        var builder = new RuntimeObservationBuilder();
        try
        {
            var providers = new[]
            {
                new EventPipeProvider("Microsoft-Windows-DotNETRuntime", EventLevel.Informational,
                    (long)ClrTraceEventParser.Keywords.Loader)
            };
            // Loader-only rundown avoids collecting method/JIT/GC data for this inventory.
            var configuration = new EventPipeSessionConfiguration(providers, 32,
                (long)ClrRundownTraceEventParser.Keywords.Loader | (long)ClrRundownTraceEventParser.Keywords.ForceEndRundown,
                requestStackwalk: false);
            var client = new DiagnosticsClient(processId);
            using var session = await client.StartEventPipeSessionAsync(configuration, deadline.Token).ConfigureAwait(false);
            using var source = new EventPipeEventSource(session.EventStream);
            source.Clr.LoaderAssemblyLoad += e => builder.Assembly(e.ClrInstanceID, e.AssemblyID, e.AppDomainID,
                e.FullyQualifiedAssemblyName, rundown: false);
            source.Clr.LoaderAssemblyUnload += e => builder.Assembly(e.ClrInstanceID, e.AssemblyID, e.AppDomainID,
                e.FullyQualifiedAssemblyName, rundown: false, unloaded: true);
            source.Clr.LoaderModuleLoad += e => builder.Module(e.ClrInstanceID, e.AssemblyID, e.ModuleID, e.ModuleILPath, e.ModuleNativePath);
            source.Clr.LoaderModuleUnload += e => builder.Module(e.ClrInstanceID, e.AssemblyID, e.ModuleID, e.ModuleILPath, e.ModuleNativePath);
            var rundown = new ClrRundownTraceEventParser(source);
            rundown.LoaderAssemblyDCStart += e => builder.Assembly(e.ClrInstanceID, e.AssemblyID, e.AppDomainID,
                e.FullyQualifiedAssemblyName, rundown: true);
            rundown.LoaderAssemblyDCStop += e => builder.Assembly(e.ClrInstanceID, e.AssemblyID, e.AppDomainID,
                e.FullyQualifiedAssemblyName, rundown: true);
            rundown.LoaderModuleDCStart += e => builder.Module(e.ClrInstanceID, e.AssemblyID, e.ModuleID, e.ModuleILPath, e.ModuleNativePath);
            rundown.LoaderModuleDCStop += e => builder.Module(e.ClrInstanceID, e.AssemblyID, e.ModuleID, e.ModuleILPath, e.ModuleNativePath);
            rundown.MethodDCStartComplete += e => builder.CompleteRundown(e.ClrInstanceID);
            rundown.MethodDCStopComplete += e => builder.CompleteRundown(e.ClrInstanceID);

            var reading = Task.Run(source.Process, CancellationToken.None);
            var stopped = false;
            try
            {
                using var window = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                var delay = Task.Delay(duration, window.Token);
                var first = await Task.WhenAny(delay, reading).ConfigureAwait(false);
                if (first == reading)
                {
                    await window.CancelAsync().ConfigureAwait(false);
                    await delay.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    await reading.ConfigureAwait(false);
                    stopped = true;
                }
                else
                {
                    await delay.ConfigureAwait(false);
                    await session.StopAsync(deadline.Token).ConfigureAwait(false);
                    stopped = true;
                    await reading.WaitAsync(deadline.Token).ConfigureAwait(false);
                }
                return builder.Build(processId, processName, Environment.ProcessId, started, TimeProvider.System.GetUtcNow(), source.EventsLost);
            }
            finally
            {
                if (!stopped)
                {
                    using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    try { await session.StopAsync(cleanup.Token).ConfigureAwait(false); }
                    catch (Exception ex) when (ex is DiagnosticsClientException or IOException or ObjectDisposedException or OperationCanceledException) { }
                }
                if (!reading.IsCompleted)
                {
                    try { source.StopProcessing(); }
                    catch (ObjectDisposedException) { }
                }
                await CompleteReaderAsync(reading, session.EventStream, TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new InspectionException("timeout", "Runtime observation timed out before a complete stream was collected. Increase --timeout for a large process.");
        }
        catch (DiagnosticsClientException ex)
        {
            throw new InspectionException("diagnostics-unavailable", $"Cannot observe process {processId}: {ex.Message} The process must expose a compatible, accessible .NET diagnostic port. Native AOT or disabled diagnostics may not support this observation.");
        }
    }

    internal static async Task CompleteReaderAsync(Task reading, Stream stream, TimeSpan timeout)
    {
        // Observe the original task even if the bounded cleanup wait expires. The main
        // capture path still propagates reader errors; cleanup must not replace that result.
        var observed = ObserveAsync(reading);
        try
        {
            if (!reading.IsCompleted) await stream.DisposeAsync().ConfigureAwait(false);
            await observed.WaitAsync(timeout, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or TimeoutException) { }

        static async Task ObserveAsync(Task task)
            => await task.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }
}
