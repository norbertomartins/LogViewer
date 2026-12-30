namespace LogViewer.Core.Redaction;

/// <summary>What to hide in text that leaves the app (exports, copies, incident reports). Off by default.</summary>
public sealed class RedactionSettings
{
    public bool Enabled { get; set; }

    public bool HideSecrets { get; set; } = true;

    public bool HideEmails { get; set; } = true;

    public bool HideIpAddresses { get; set; } = true;

    public List<RedactionRule> CustomRules { get; set; } = [];
}
