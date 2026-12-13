using System.Globalization;
using System.Text;
using Microsoft.Build.Framework;

namespace RefTrace.BuildLogger;

// How `ref warnings` names the logger to MSBuild. Constants, so that reading them loads nothing of MSBuild.
public static class DiagnosticLog
{
    public const string LoggerType = "RefTrace.BuildLogger." + nameof(DiagnosticLogger);
    public const string AssemblyFile = "RefTrace.BuildLogger.dll";
}

// Writes each warning and error that a build raises as one line of JSON to the file its parameter names:
// `-logger:RefTrace.BuildLogger.DiagnosticLogger,<this assembly>;<file>`. MSBuild's console text prints every
// line of a message as a diagnostic of its own, with the same file, code and project, so a message of two
// lines cannot be told from two diagnostics there (NETSDK1212 and NuGet's NU1605 have such messages). The
// event has the message in one piece. Each project file the build starts is written once, as
// `{"started":"<path>"}`, so that `ref warnings` knows which projects the build judged.
public sealed class DiagnosticLogger : ILogger, IDisposable
{
    private readonly object _gate = new();
    private readonly HashSet<string> _started = new(StringComparer.Ordinal);
    private StreamWriter? _file;

    public LoggerVerbosity Verbosity { get; set; }

    // The file to write, as MSBuild hands it over from the switch.
    public string? Parameters { get; set; }

    public void Initialize(IEventSource eventSource)
    {
        if (Parameters is not { } file || file.Trim().Length == 0)
            throw new LoggerException("RefTrace's diagnostic logger needs the file to write as its parameter.");
        _file = new StreamWriter(file, append: true, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        eventSource.WarningRaised += (_, raised) => Write("warning", raised.Code, raised.File, raised.LineNumber, raised.Message, raised.ProjectFile);
        eventSource.ErrorRaised += (_, raised) => Write("error", raised.Code, raised.File, raised.LineNumber, raised.Message, raised.ProjectFile);
        // A project starts once per target framework and once for each call of another project into it.
        eventSource.ProjectStarted += (_, started) => Started(started.ProjectFile);
    }

    private void Started(string? project)
    {
        if (project is not { Length: not 0 }) return;
        lock (_gate)
        {
            if (!_started.Add(project)) return;
            _file?.WriteLine(Member(new StringBuilder("{"), "started", project).Append('}').ToString());
            _file?.Flush();
        }
    }

    public void Shutdown()
    {
        lock (_gate)
        {
            _file?.Dispose();
            _file = null;
        }
    }

    // MSBuild ends a logger with Shutdown; Dispose closes the file the same way for code that owns the logger itself.
    public void Dispose() => Shutdown();

    private void Write(string level, string? code, string? file, int line, string? message, string? project)
    {
        var json = new StringBuilder("{");
        Member(json, "level", level).Append(',');
        Member(json, "code", code).Append(',');
        Member(json, "file", file).Append(',');
        json.Append("\"line\":").Append(line.ToString(CultureInfo.InvariantCulture)).Append(',');
        Member(json, "message", message).Append(',');
        Member(json, "project", project).Append('}');
        lock (_gate)
        {
            // Each line is complete on disk when the next event arrives, also when the build is stopped.
            _file?.WriteLine(json.ToString());
            _file?.Flush();
        }
    }

    // Everything outside printable ASCII is escaped, so the file reads the same in every encoding.
    private static StringBuilder Member(StringBuilder json, string name, string? value)
    {
        json.Append('"').Append(name).Append("\":\"");
        foreach (var character in value ?? "")
        {
            if (character is '"' or '\\') json.Append('\\').Append(character);
            else if (character is < ' ' or > '~') json.Append("\\u").Append(((int)character).ToString("x4", CultureInfo.InvariantCulture));
            else json.Append(character);
        }
        return json.Append('"');
    }
}
