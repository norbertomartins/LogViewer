using LogViewer.Core.Analysis;
using LogViewer.Core.Redaction;
using LogViewer.Core.Reporting;

namespace LogViewer.Core.Tests.Redaction;

public sealed class IncidentReportRedactionTests
{
    [Fact]
    public void RedactReport_HidesValuesInEveryPart_BeforeFormatting()
    {
        var report = new IncidentReport(
            "app-10.0.0.1.log",
            @"C:\logs\ana@x.com\app.log",
            DateTimeOffset.UnixEpoch,
            3,
            1,
            1,
            [new IncidentReportExcerpt([new IncidentReportLine(1, "password=hunter_2*x", true, true, "ask ana@x.com")])],
            [new ExceptionGroup("sig", "System.Exception", "bad hunter2", "at A() 10.0.0.1", 1, 2, 2, null, null, "boom hunter2 ana@x.com", [2])],
            1);

        var redacted = new Redactor(new RedactionSettings()).RedactReport(report, _ => """{"Password":"hunter2"}""");
        var markdown = IncidentReportFormatter.ToMarkdown(redacted);
        var html = IncidentReportFormatter.ToHtml(redacted);

        foreach (var text in new[] { markdown, html })
        {
            Assert.DoesNotContain("hunter", text);
            Assert.DoesNotContain("ana@x", text.Replace("\\", string.Empty));
            Assert.DoesNotContain("10.0.0.1", text);
        }
    }
}
