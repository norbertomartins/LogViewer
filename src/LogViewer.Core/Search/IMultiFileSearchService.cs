using LogViewer.Core.Redaction;

namespace LogViewer.Core.Search;

/// <param name="CreateExcerptAnalyzer">Called once per target that needs it, for lines too long to be kept whole: the
/// returned function gets the whole line and the range of the excerpt, and gives what redacting the excerpt will need
/// (see <see cref="Redactor.AnalyzeExcerpt"/>).</param>
public sealed record MultiSearchQuery(
    string Pattern,
    bool IsRegex,
    bool CaseSensitive,
    Func<Func<string, int, int, ExcerptRedaction?>>? CreateExcerptAnalyzer = null);

/// <summary>A matching line. A very long one is kept only as an excerpt around the match.</summary>
public sealed record MultiSearchMatch(long LineNumber, string Text, bool IsExcerpt = false, ExcerptRedaction? Redaction = null);

public enum SearchTargetState
{
    /// <summary>More updates of this target follow.</summary>
    Searching,
    Done,
    Skipped,
    Failed,

    /// <summary>Left unfinished because the total limit was reached.</summary>
    Stopped,
}

/// <summary>Counts over the whole search, as of the update that carries them. <paramref name="FilesSearched"/> also
/// counts the files read only in part, so it is never below <paramref name="FilesWithMatches"/>.</summary>
public sealed record MultiSearchProgress(
    int FilesDone, int FilesTotal, int FilesWithMatches, int Skipped, int Failed, int Matches, bool IsLimited,
    int FilesSearched = 0);

/// <summary>A batch of matches of one target (possibly none), in line order.</summary>
public sealed record MultiSearchUpdate(
    int TargetIndex,
    IReadOnlyList<MultiSearchMatch> Matches,
    SearchTargetState State,
    bool IsLimited,
    string? Error,
    MultiSearchProgress Progress);

/// <summary>Searches several files, event logs or in-memory line sets at once, with limits on what is returned.</summary>
public interface IMultiFileSearchService
{
    /// <summary>Updates of different targets are interleaved. A target that fails is reported in its update and the
    /// others go on.</summary>
    /// <exception cref="ArgumentException">Invalid regex; thrown before any target is read.</exception>
    IAsyncEnumerable<MultiSearchUpdate> SearchAsync(
        IReadOnlyList<SearchTarget> targets, MultiSearchQuery query, CancellationToken cancellationToken);
}
