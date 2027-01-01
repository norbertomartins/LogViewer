using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using LogViewer.Core.Structured;

namespace LogViewer.Core.Search;

/// <summary>
/// Streams a text file from the start and yields every matching line, independent of the bounded
/// tailing ring buffer — so it can find matches that were evicted from (or never yet reached) the
/// live view. Reads through <see cref="StreamLineReader"/>, shared with <see cref="MultiFileSearchService"/>,
/// and never materializes the whole file in memory.
/// </summary>
public sealed class FileFullTextSearchService : IFullTextSearchService
{
    // Same per-line limit and "timeout is no match" behavior as LineMatcher.
    internal static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(250);

    public async IAsyncEnumerable<SearchResult> SearchAsync(
        string sourcePath,
        string pattern,
        bool isRegex,
        bool isCaseSensitive,
        string? propertyName,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(pattern))
        {
            yield break;
        }

        // Deliberately not RegexOptions.Compiled: this regex is built fresh per search and used for one
        // streaming pass, never reused across searches. Benchmarked (see benchmarks/LogViewer.Benchmarks/
        // FullTextSearchRegexBenchmarks.cs): Compiled's one-time JIT cost (~4.3ms) made a 1,000-line search
        // ~29x slower overall, and only broke even somewhere past ~40k matched lines — a regression for the
        // common case. Compiled pays off only when the same Regex instance is matched many times, which is
        // the pattern EventLogFilterEvaluator's per-rule cache exploits, not this one-shot usage.
        Regex? regex = isRegex
            ? new Regex(pattern, isCaseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase, MatchTimeout)
            : null;
        var comparison = isCaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

        await using var stream = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var head = await StreamLineReader.ReadHeadAsync(stream, cancellationToken).ConfigureAwait(false);

        // Property search needs the file's own format; Serilog when nothing is detected.
        var parser = string.IsNullOrEmpty(propertyName)
            ? null
            : LogLineParsers.Create(LogLineParsers.DetectFile(sourcePath)) ?? new SerilogLogLineParser();

        var lineNumber = 0L;
        await foreach (var (lines, chunkOffset) in StreamLineReader.ReadAsync(stream, head, cancellationToken).ConfigureAwait(false))
        {
            foreach (var text in lines)
            {
                lineNumber++;
                cancellationToken.ThrowIfCancellationRequested();

                if (IsMatch(text, pattern, regex, comparison, propertyName, parser))
                {
                    yield return new SearchResult(lineNumber, chunkOffset, text);
                }
            }
        }
    }

    private static bool IsMatch(
        string text, string pattern, Regex? regex, StringComparison comparison, string? propertyName, ILogLineParser? parser)
    {
        var candidate = text;
        if (parser is not null)
        {
            if (!parser.TryParse(text, out var evt) || evt is null)
            {
                return false;
            }

            var value = StructuredFieldResolver.Resolve(evt, propertyName!);
            if (value is null)
            {
                return false;
            }

            candidate = value;
        }

        if (regex is null)
        {
            return candidate.Contains(pattern, comparison);
        }

        try
        {
            return regex.IsMatch(candidate);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }
}
