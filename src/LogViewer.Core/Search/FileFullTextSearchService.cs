using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using LogViewer.Core.Structured;
using LogViewer.Core.Tailing;

namespace LogViewer.Core.Search;

/// <summary>
/// Streams a text file from the start and yields every matching line, independent of the bounded
/// tailing ring buffer — so it can find matches that were evicted from (or never yet reached) the
/// live view. Reuses <see cref="EncodingDetector"/>/<see cref="LineSplitter"/> from the tailing engine
/// and never materializes the whole file in memory.
/// </summary>
public sealed class FileFullTextSearchService : IFullTextSearchService
{
    private const int ReadBufferSize = 64 * 1024;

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
        var (encoding, preambleLength) = EncodingDetector.Detect(stream);
        stream.Position = preambleLength;

        // Property search needs the file's own format; Serilog when nothing is detected.
        var parser = string.IsNullOrEmpty(propertyName)
            ? null
            : LogLineParsers.Create(LogLineParsers.DetectFile(sourcePath)) ?? new SerilogLogLineParser();

        var splitter = new LineSplitter(encoding);
        var buffer = new byte[ReadBufferSize];
        var lineNumber = 0L;
        var offset = (long)preambleLength;

        var chunkOffset = offset;
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            chunkOffset = offset;
            var lines = splitter.Append(buffer.AsSpan(0, read));
            foreach (var text in lines)
            {
                lineNumber++;
                cancellationToken.ThrowIfCancellationRequested();

                if (IsMatch(text, pattern, regex, comparison, propertyName, parser))
                {
                    yield return new SearchResult(lineNumber, chunkOffset, text);
                }
            }

            offset += read;
        }

        if (splitter.Flush() is { } last && IsMatch(last, pattern, regex, comparison, propertyName, parser))
        {
            yield return new SearchResult(lineNumber + 1, chunkOffset, last);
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
