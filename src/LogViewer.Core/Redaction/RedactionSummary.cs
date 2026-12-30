namespace LogViewer.Core.Redaction;

/// <summary>How many occurrences one operation replaced, per kind.</summary>
public sealed record RedactionSummary(int Secrets, int Emails, int IpAddresses, int Custom, int HiddenLines)
{
    public int Total => Secrets + Emails + IpAddresses + Custom + HiddenLines;
}
