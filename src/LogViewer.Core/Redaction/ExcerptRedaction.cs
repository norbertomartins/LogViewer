namespace LogViewer.Core.Redaction;

/// <summary>
/// What must be remembered about a long line of which only an excerpt is kept, to redact that excerpt later: only the
/// whole line has the context that tells what is sensitive. Holds secret values, so it stays in memory.
/// </summary>
public sealed class ExcerptRedaction
{
    internal ExcerptRedaction(IReadOnlyList<RedactionSpan> spans, IReadOnlyList<string> secrets, bool clippedStart, bool clippedEnd)
    {
        Spans = spans;
        Secrets = secrets;
        ClippedStart = clippedStart;
        ClippedEnd = clippedEnd;
    }

    /// <summary>Whether the line goes on before the excerpt.</summary>
    public bool ClippedStart { get; }

    /// <summary>Whether the line goes on after the excerpt.</summary>
    public bool ClippedEnd { get; }

    /// <summary>What the whole line hides within the excerpt, relative to it.</summary>
    internal IReadOnlyList<RedactionSpan> Spans { get; }

    /// <summary>The secrets of the whole line, in the excerpt or not.</summary>
    internal IReadOnlyList<string> Secrets { get; }
}
