using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using LogViewer.Core.EventLogging;
using LogViewer.Core.Redaction;
using LogViewer.Core.Tailing;

namespace LogViewer.Core.Search;

/// <summary>
/// Searches a few targets at a time. Compressed files and zip entries are decompressed as they are read, never to
/// disk. At most <see cref="MaxMatchesPerFile"/> matches per target and <see cref="MaxTotalMatches"/> in all are
/// returned; hitting either is flagged.
/// </summary>
public sealed class MultiFileSearchService(IEventLogSearchService eventLogSearchService) : IMultiFileSearchService
{
    public const int MaxMatchesPerFile = 1000;
    public const int MaxTotalMatches = 10_000;

    /// <summary>Longer matching lines are kept as an excerpt of this many characters.</summary>
    public const int MaxLineLength = 1000;

    private const int MaxParallelism = 4;
    private const int BatchSize = 200;
    private const char Ellipsis = '\u2026';

    public async IAsyncEnumerable<MultiSearchUpdate> SearchAsync(
        IReadOnlyList<SearchTarget> targets, MultiSearchQuery query, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(query.Pattern))
        {
            yield break;
        }

        var find = CreateMatcher(query);
        var channel = Channel.CreateBounded<Batch>(64);

        // "stop" ends everything (cancelled, or the caller went away); "reading" also ends at the total limit.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var reading = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        var run = new Run(query, find, channel.Writer, stop.Token, reading);
        var producer = Task.Run(() => ProduceAsync(targets, run), CancellationToken.None);

        try
        {
            var done = 0;
            var skipped = 0;
            var failed = 0;
            var matches = 0;
            var limited = false;
            var withMatches = new HashSet<int>();
            var searched = new HashSet<int>();
            await foreach (var batch in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                // Buffered batches would otherwise still be handed out after a cancel.
                cancellationToken.ThrowIfCancellationRequested();
                done += batch.State is SearchTargetState.Done or SearchTargetState.Skipped or SearchTargetState.Failed ? 1 : 0;
                skipped += batch.State == SearchTargetState.Skipped ? 1 : 0;
                failed += batch.State == SearchTargetState.Failed ? 1 : 0;
                matches += batch.Matches.Count;
                limited |= batch.IsLimited;
                if (batch.Matches.Count > 0)
                {
                    withMatches.Add(batch.TargetIndex);
                }

                if (batch.Matches.Count > 0 || batch.State is SearchTargetState.Done or SearchTargetState.Stopped)
                {
                    searched.Add(batch.TargetIndex);
                }

                yield return new MultiSearchUpdate(
                    batch.TargetIndex, batch.Matches, batch.State, batch.IsLimited, batch.Error,
                    new MultiSearchProgress(done, targets.Count, withMatches.Count, skipped, failed, matches, limited || run.TotalLimitHit, searched.Count));
            }

            await producer.ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            await producer.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private async Task ProduceAsync(IReadOnlyList<SearchTarget> targets, Run run)
    {
        try
        {
            var options = new ParallelOptions { MaxDegreeOfParallelism = MaxParallelism, CancellationToken = run.Reading.Token };
            await Parallel.ForEachAsync(
                Enumerable.Range(0, targets.Count), options, async (index, _) => await SearchTargetAsync(new TargetRun(run, index), targets[index]).ConfigureAwait(false))
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Cancelled, or the total limit was reached.
        }
        finally
        {
            run.Output.Complete();
        }
    }

    private async Task SearchTargetAsync(TargetRun target, SearchTarget source)
    {
        var token = target.Run.Reading.Token;
        try
        {
            var state = source.Kind switch
            {
                SearchTargetKind.Lines => await SearchLinesAsync(target, source.Lines).ConfigureAwait(false),
                SearchTargetKind.EvtxFile or SearchTargetKind.EventLogChannel => await SearchEventLogAsync(target, source).ConfigureAwait(false),
                _ => await SearchFileAsync(target, source).ConfigureAwait(false),
            };
            await target.SendAsync(state).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (!target.Run.Stop.IsCancellationRequested)
            {
                await target.SendAsync(SearchTargetState.Stopped, limited: true).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            // Locked, denied, corrupt, deleted meanwhile...: this target only.
            if (!target.Run.Stop.IsCancellationRequested)
            {
                await target.SendAsync(SearchTargetState.Failed, error: ex.Message).ConfigureAwait(false);
            }
        }
    }

    private static async Task<SearchTargetState> SearchFileAsync(TargetRun target, SearchTarget source)
    {
        var token = target.Run.Reading.Token;
        await using var file = new FileStream(source.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var kind = source.Kind == SearchTargetKind.ZipEntry ? CompressionKind.Zip : CompressedLogFile.Detect(source.Path);
        if (kind == CompressionKind.Zip && source.Kind == SearchTargetKind.File)
        {
            // A zip's entries are targets of their own; one given as a file is one that couldn't be listed. Searching
            // only part of it would pass for the whole.
            _ = CompressedLogFile.ListZipEntries(source.Path); // throws what is wrong with it
            throw new IOException($"The entries of the archive could not be listed: {source.Path}");
        }

        using var archive = kind == CompressionKind.Zip ? new ZipArchive(file, ZipArchiveMode.Read) : null;
        await using var content = archive is not null ? OpenEntry(archive, source.Entry!)
            : kind == CompressionKind.None ? file
            : CompressedLogFile.OpenDecompressor(kind, file);

        var head = await StreamLineReader.ReadHeadAsync(content, token).ConfigureAwait(false);
        if (source.SkipBinary && head.LooksBinary)
        {
            return SearchTargetState.Skipped;
        }

        var lineNumber = 0L;
        await foreach (var (lines, _) in StreamLineReader.ReadAsync(content, head, token).ConfigureAwait(false))
        {
            foreach (var text in lines)
            {
                token.ThrowIfCancellationRequested();
                if (!target.Add(++lineNumber, text))
                {
                    return SearchTargetState.Done;
                }
            }

            await target.FlushAsync().ConfigureAwait(false);
        }

        return SearchTargetState.Done;
    }

    private static Stream OpenEntry(ZipArchive archive, string name) =>
        archive.GetEntry(name)?.Open() ?? throw new InvalidDataException($"No entry '{name}' in the archive.");

    private static async Task<SearchTargetState> SearchLinesAsync(TargetRun target, IReadOnlyList<NumberedLine> lines)
    {
        var token = target.Run.Reading.Token;
        foreach (var line in lines)
        {
            token.ThrowIfCancellationRequested();
            if (!target.Add(line.LineNumber, line.Text))
            {
                break;
            }

            if (target.PendingCount >= BatchSize)
            {
                await target.FlushAsync().ConfigureAwait(false);
            }
        }

        return SearchTargetState.Done;
    }

    private async Task<SearchTargetState> SearchEventLogAsync(TargetRun target, SearchTarget source)
    {
        // Its own token: leaving the loop at a limit has to stop the reader behind the stream too.
        using var scan = CancellationTokenSource.CreateLinkedTokenSource(target.Run.Reading.Token);
        var query = target.Run.Query;
        var results = source.Kind == SearchTargetKind.EvtxFile
            ? eventLogSearchService.SearchFileAsync(source.Path, source.Filters, query.Pattern, query.IsRegex, query.CaseSensitive, scan.Token)
            : eventLogSearchService.SearchAsync(source.Path, source.Filters, query.Pattern, query.IsRegex, query.CaseSensitive, scan.Token);
        try
        {
            await foreach (var result in results.ConfigureAwait(false))
            {
                if (!target.Add(result.LineNumber, result.Text))
                {
                    break;
                }

                // Matches can be far apart in a large log, so each one goes out as it is found.
                await target.FlushAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            await scan.CancelAsync().ConfigureAwait(false);
        }

        return SearchTargetState.Done;
    }

    /// <summary>Where a line matches, or null. A regex that times out counts as no match.</summary>
    private static Func<string, (int Index, int Length)?> CreateMatcher(MultiSearchQuery query)
    {
        var pattern = query.Pattern;
        if (!query.IsRegex)
        {
            var comparison = query.CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            return line => line.IndexOf(pattern, comparison) is var index && index >= 0 ? (index, pattern.Length) : null;
        }

        // Compiled, unlike the single-file search: one instance runs over every line of many files.
        var regex = new Regex(
            pattern,
            RegexOptions.Compiled | (query.CaseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase),
            FileFullTextSearchService.MatchTimeout);
        return line =>
        {
            try
            {
                var match = regex.Match(line);
                return match.Success ? (match.Index, match.Length) : null;
            }
            catch (RegexMatchTimeoutException)
            {
                return null;
            }
        };
    }

    private static (int Start, int Length) ExcerptRange(string line, int index, int length)
    {
        // Centre on the match; one longer than the excerpt is shown from its start.
        var lead = Math.Max(0, (MaxLineLength - length) / 2);
        var start = Math.Clamp(index - lead, 0, line.Length - MaxLineLength);
        var end = start + MaxLineLength;

        // Never cut a surrogate pair in half.
        if (char.IsLowSurrogate(line[start]))
        {
            start++;
        }

        if (end < line.Length && char.IsHighSurrogate(line[end - 1]))
        {
            end--;
        }

        return (start, end - start);
    }

    private sealed record Batch(
        int TargetIndex, IReadOnlyList<MultiSearchMatch> Matches, SearchTargetState State, bool IsLimited, string? Error);

    private sealed class Run(
        MultiSearchQuery query,
        Func<string, (int Index, int Length)?> find,
        ChannelWriter<Batch> output,
        CancellationToken stop,
        CancellationTokenSource reading)
    {
        private int _total;

        public MultiSearchQuery Query => query;

        public Func<string, (int Index, int Length)?> Find => find;

        public ChannelWriter<Batch> Output => output;

        public CancellationToken Stop => stop;

        public CancellationTokenSource Reading => reading;

        public bool TotalLimitHit => Volatile.Read(ref _total) > MaxTotalMatches;

        /// <summary>Takes one of the <see cref="MaxTotalMatches"/> places; false, ending the search, when there is none.</summary>
        public bool Reserve()
        {
            if (Interlocked.Increment(ref _total) <= MaxTotalMatches)
            {
                return true;
            }

            reading.Cancel();
            return false;
        }
    }

    /// <summary>The state of one target; used by one task only.</summary>
    private sealed class TargetRun(Run run, int index)
    {
        private List<MultiSearchMatch> _pending = [];
        private Func<string, int, int, ExcerptRedaction?>? _analyzeExcerpt;
        private int _count;
        private bool _limited;

        public Run Run => run;

        public int PendingCount => _pending.Count;

        /// <summary>Keeps the line when it matches. False when no more matches of this target are wanted.</summary>
        public bool Add(long lineNumber, string text)
        {
            if (run.Find(text) is not { } match)
            {
                return true;
            }

            if (_count == MaxMatchesPerFile || !run.Reserve())
            {
                _limited = true;
                return false;
            }

            _count++;
            _pending.Add(CreateMatch(lineNumber, text, match));
            return true;
        }

        private MultiSearchMatch CreateMatch(long lineNumber, string text, (int Index, int Length) match)
        {
            if (text.Length <= MaxLineLength)
            {
                return new MultiSearchMatch(lineNumber, text);
            }

            var (start, length) = ExcerptRange(text, match.Index, match.Length);
            _analyzeExcerpt ??= run.Query.CreateExcerptAnalyzer?.Invoke();
            var excerpt = (start > 0 ? Ellipsis.ToString() : string.Empty) + text.Substring(start, length)
                + (start + length < text.Length ? Ellipsis.ToString() : string.Empty);
            return new MultiSearchMatch(lineNumber, excerpt, IsExcerpt: true, _analyzeExcerpt?.Invoke(text, start, length));
        }

        public async ValueTask FlushAsync()
        {
            if (_pending.Count > 0)
            {
                await SendAsync(SearchTargetState.Searching).ConfigureAwait(false);
            }
        }

        public async ValueTask SendAsync(SearchTargetState state, bool limited = false, string? error = null)
        {
            var matches = _pending;
            _pending = [];
            await run.Output.WriteAsync(new Batch(index, matches, state, limited || _limited, error), run.Stop).ConfigureAwait(false);
        }
    }
}
