using LogViewer.Core.EventLogging;

namespace LogViewer.Core.Search;

public enum SearchTargetKind
{
    /// <summary>A text file, possibly compressed (gzip, bzip2, Zstandard).</summary>
    File,
    ZipEntry,
    EvtxFile,
    EventLogChannel,

    /// <summary>Lines already in memory.</summary>
    Lines,
}

/// <summary>One line of an in-memory search target.</summary>
public readonly record struct NumberedLine(long LineNumber, string Text);

/// <summary>One thing a multi-file search looks into. <see cref="Path"/> is the file, or the channel name.</summary>
public sealed record SearchTarget
{
    private SearchTarget(SearchTargetKind kind, string path)
    {
        Kind = kind;
        Path = path;
    }

    public SearchTargetKind Kind { get; }

    public string Path { get; }

    public string? Entry { get; private init; }

    /// <summary>Whether a file that looks binary is skipped: true for files found in a folder, not for a document
    /// the user chose to open.</summary>
    public bool SkipBinary { get; private init; }

    public IReadOnlyList<EventLogFilterRule> Filters { get; private init; } = [];

    public IReadOnlyList<NumberedLine> Lines { get; private init; } = [];

    public static SearchTarget File(string path, bool skipBinary = false) => new(SearchTargetKind.File, path) { SkipBinary = skipBinary };

    public static SearchTarget ZipEntry(string path, string entry, bool skipBinary = false) =>
        new(SearchTargetKind.ZipEntry, path) { Entry = entry, SkipBinary = skipBinary };

    public static SearchTarget Evtx(string path) => new(SearchTargetKind.EvtxFile, path);

    public static SearchTarget Channel(string channel, IReadOnlyList<EventLogFilterRule> filters) =>
        new(SearchTargetKind.EventLogChannel, channel) { Filters = filters };

    public static SearchTarget InMemory(string name, IReadOnlyList<NumberedLine> lines) =>
        new(SearchTargetKind.Lines, name) { Lines = lines };
}
