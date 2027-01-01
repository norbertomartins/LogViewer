namespace LogViewer.Core.Redaction;

/// <summary>In priority order: where two detections overlap, the merged one takes the lowest value.</summary>
internal enum RedactionKind
{
    Secret,
    Custom,
    Email,
    IpAddress,
}

/// <summary>A range of one line to hide. <paramref name="Name"/> is the placeholder name of a custom rule;
/// <paramref name="Block"/> ties the lines of one private key to one placeholder; <paramref name="Value"/> is the whole
/// value when the range holds only a piece of it, so that it gets the same placeholder as elsewhere.</summary>
internal readonly record struct RedactionSpan(
    int Start, int End, RedactionKind Kind, string? Name = null, PemBlock? Block = null, string? Value = null);

internal sealed class PemBlock
{
    public string? Placeholder { get; set; }
}
