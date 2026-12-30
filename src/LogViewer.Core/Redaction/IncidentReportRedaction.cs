using LogViewer.Core.Reporting;

namespace LogViewer.Core.Redaction;

/// <summary>Redacts an incident report's data before it is formatted: Markdown and HTML escaping would break the
/// detectors' matches.</summary>
public static class IncidentReportRedaction
{
    /// <param name="rawLine">The file's line with a given number, when available: a secret found there is also hidden
    /// from the exception taken from it.</param>
    public static IncidentReport RedactReport(this Redactor redactor, IncidentReport report, Func<long, string?>? rawLine = null)
    {
        // First pass: what is recognised anywhere in the report is hidden everywhere in it.
        foreach (var line in report.Excerpts.SelectMany(e => e.Lines))
        {
            redactor.Collect(line.Text);
            if (line.Note is { } note)
            {
                redactor.Collect(note);
            }
        }

        foreach (var group in report.ExceptionGroups)
        {
            redactor.Collect(group.SampleText);
            if (rawLine?.Invoke(group.FirstLineNumber) is { } raw)
            {
                redactor.Collect(raw);
            }
        }

        var excerpts = report.Excerpts.Select(excerpt =>
        {
            redactor.BreakSequence();
            return new IncidentReportExcerpt(
                [.. excerpt.Lines.Select(line => line with
                {
                    Text = redactor.RedactLine(line.Text),
                    Note = line.Note is null ? null : redactor.Redact(line.Note),
                })]);
        }).ToList();
        redactor.BreakSequence();

        var groups = report.ExceptionGroups.Select(group =>
        {
            var known = new List<string>(redactor.FindSecretValues(group.SampleText));
            if (rawLine?.Invoke(group.FirstLineNumber) is { } raw)
            {
                known.AddRange(redactor.FindSecretValues(raw));
            }

            return group with
            {
                Signature = redactor.Redact(group.Signature, known),
                ExceptionType = redactor.Redact(group.ExceptionType, known),
                SampleMessage = redactor.Redact(group.SampleMessage, known),
                TopFrame = group.TopFrame is null ? null : redactor.Redact(group.TopFrame, known),
                SampleText = redactor.Redact(group.SampleText, known),
            };
        }).ToList();

        return report with
        {
            Title = redactor.Redact(report.Title),
            SourcePath = redactor.Redact(report.SourcePath),
            Excerpts = excerpts,
            ExceptionGroups = groups,
        };
    }
}
