using System.Text.Json;
using LogViewer.App.Models;
using LogViewer.Core.Redaction;
using LogViewer.Core.Structured;

namespace LogViewer.App.Services;

/// <summary>Pure formatting for exporting/copying a set of displayed lines — kept separate from the
/// file/clipboard I/O in <see cref="Views.Documents.TailDocumentView"/> so the shape of the output is
/// testable without WPF.</summary>
public static class LogLineExportFormatter
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    // Every method takes the redactor to apply, or null to keep the text as it is.

    public static string ToPlainText(IEnumerable<LogLineViewModel> lines, Redactor? redactor = null) =>
        string.Join(Environment.NewLine, Collect(lines, redactor).Select(l => Raw(l, redactor)));

    /// <summary>Structured lines serialize their parsed fields; plain lines fall back to
    /// <c>{ lineNumber, text }</c> so no information is silently dropped.</summary>
    public static string ToJson(IEnumerable<LogLineViewModel> lines, Redactor? redactor = null)
    {
        var entries = Collect(lines, redactor).Select(line => Redacted(line, redactor) is { } structured
            ? (object)new
            {
                lineNumber = line.LineNumber,
                timestamp = structured.Timestamp,
                level = structured.Level,
                message = structured.RenderedMessage,
                exception = structured.Exception,
                properties = structured.Properties,
            }
            : new
            {
                lineNumber = line.LineNumber,
                text = Raw(line, redactor),
            }).ToList();

        return JsonSerializer.Serialize(entries, JsonOptions);
    }

    /// <summary>Renders each line the way the structured-view columns show it — <c>timestamp [Level] message</c>
    /// (plus an exception line, when present) — instead of its raw JSON/logfmt/etc. source text. A line that
    /// never parsed as structured copies unchanged, since there's nothing to reformat.</summary>
    public static string ToFormattedText(IEnumerable<LogLineViewModel> lines, Redactor? redactor = null) =>
        string.Join(Environment.NewLine, Collect(lines, redactor).Select(l => FormatLine(l, redactor)));

    /// <summary>The redactor's first pass over all the lines.</summary>
    private static IEnumerable<LogLineViewModel> Collect(IEnumerable<LogLineViewModel> lines, Redactor? redactor)
    {
        if (redactor is null)
        {
            return lines;
        }

        var all = lines.ToList();
        foreach (var line in all)
        {
            redactor.Collect(line.Text);
            if (line.Structured is { } structured)
            {
                redactor.Collect(structured);
            }
        }

        return all;
    }

    private static string Raw(LogLineViewModel line, Redactor? redactor) =>
        redactor is null ? line.Text
            : redactor.RedactLine(line.Text, line.Structured is { } structured ? redactor.SecretsOf(structured) : null);

    private static StructuredLogEvent? Redacted(LogLineViewModel line, Redactor? redactor) =>
        line.Structured is { } structured ? redactor?.RedactEvent(structured) ?? structured : null;

    private static string FormatLine(LogLineViewModel line, Redactor? redactor)
    {
        if (Redacted(line, redactor) is not { } structured)
        {
            return Raw(line, redactor);
        }

        var timestamp = structured.Timestamp?.ToString("yyyy-MM-dd HH:mm:ss.fff") ?? "";
        var level = string.IsNullOrEmpty(structured.Level) ? "" : $"[{structured.Level}] ";
        var formatted = $"{timestamp} {level}{structured.RenderedMessage}".TrimStart();

        return string.IsNullOrEmpty(structured.Exception) ? formatted : $"{formatted}{Environment.NewLine}{structured.Exception}";
    }
}
