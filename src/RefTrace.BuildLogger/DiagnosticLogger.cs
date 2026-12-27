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
    private IEventSource? _eventSource;

    public LoggerVerbosity Verbosity { get; set; }

    // The file to write, as MSBuild hands it over from the switch.
    public string? Parameters { get; set; }

    public void Initialize(IEventSource eventSource)
    {
        if (eventSource is null) throw new ArgumentNullException(nameof(eventSource));
        var file = Parameters?.Trim();
        if (file is null || file.Length == 0)
            throw new LoggerException("RefTrace's diagnostic logger needs the file to write as its parameter.");
        lock (_gate)
        {
            _file?.Dispose();
            _file = new StreamWriter(file, append: true, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            _eventSource = eventSource;
        }
        eventSource.WarningRaised += OnWarningRaised;
        eventSource.ErrorRaised += OnErrorRaised;
        // A project starts once per target framework and once for each call of another project into it.
        eventSource.ProjectStarted += OnProjectStarted;
    }

    private void OnWarningRaised(object? sender, BuildWarningEventArgs raised)
    {
        if (raised is not null)
            Write("warning", raised.Code, raised.File, raised.LineNumber, raised.Message, raised.ProjectFile);
    }

    private void OnErrorRaised(object? sender, BuildErrorEventArgs raised)
    {
        if (raised is not null)
            Write("error", raised.Code, raised.File, raised.LineNumber, raised.Message, raised.ProjectFile);
    }

    private void OnProjectStarted(object? sender, ProjectStartedEventArgs started)
    {
        if (started is not null)
            Started(started.ProjectFile);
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
        IEventSource? source;
        lock (_gate)
        {
            source = _eventSource;
            _eventSource = null;
            _file?.Dispose();
            _file = null;
        }
        if (source is not null)
        {
            source.WarningRaised -= OnWarningRaised;
            source.ErrorRaised -= OnErrorRaised;
            source.ProjectStarted -= OnProjectStarted;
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
    // Unpaired UTF-16 surrogates are replaced with U+FFFD so System.Text.Json always parses the line.
    private static StringBuilder Member(StringBuilder json, string name, string? value)
    {
        json.Append('"').Append(name).Append("\":\"");
        var text = value ?? "";
        for (var i = 0; i < text.Length; i++)
        {
            var character = text[i];
            if (character is '"' or '\\')
            {
                json.Append('\\').Append(character);
            }
            else if (char.IsHighSurrogate(character))
            {
                if (i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                {
                    json.Append("\\u").Append(((int)character).ToString("x4", CultureInfo.InvariantCulture));
                    json.Append("\\u").Append(((int)text[i + 1]).ToString("x4", CultureInfo.InvariantCulture));
                    i++;
                }
                else
                {
                    json.Append("\\ufffd");
                }
            }
            else if (char.IsLowSurrogate(character))
            {
                json.Append("\\ufffd");
            }
            else if (character is < ' ' or > '~')
            {
                json.Append("\\u").Append(((int)character).ToString("x4", CultureInfo.InvariantCulture));
            }
            else
            {
                json.Append(character);
            }
        }
        return json.Append('"');
    }
}
