using LogViewer.App.Localization;
using LogViewer.Core.Redaction;

namespace LogViewer.App.ViewModels;

/// <summary>Backs the preview of exactly what an export is about to write.</summary>
public sealed class RedactionPreviewViewModel
{
    public RedactionPreviewViewModel(string content, RedactionSummary summary, string? note = null)
    {
        Note = note;
        Content = content;
        Lines = content.Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
        Summary = Describe(summary);
    }

    public string Content { get; }

    public IReadOnlyList<string> Lines { get; }

    public string Summary { get; }

    /// <summary>Extra information about this export, if any.</summary>
    public string? Note { get; }

    private static string Describe(RedactionSummary summary)
    {
        (string Key, int Count)[] kinds =
        [
            ("Redaction_Count_Secrets", summary.Secrets),
            ("Redaction_Count_Emails", summary.Emails),
            ("Redaction_Count_Ips", summary.IpAddresses),
            ("Redaction_Count_Custom", summary.Custom),
            ("Redaction_Count_Lines", summary.HiddenLines),
        ];
        var parts = kinds.Where(k => k.Count > 0).Select(k => Loc.Format(k.Key, k.Count)).ToList();
        return parts.Count == 0 ? Loc.Get("Redaction_NothingFound") : Loc.Format("Redaction_Found", string.Join(", ", parts));
    }
}
