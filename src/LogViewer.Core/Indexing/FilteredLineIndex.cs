using System.Numerics;
using LogViewer.Core.Search;

namespace LogViewer.Core.Indexing;

/// <summary>
/// The lines of a <see cref="FileLineIndex"/> that pass an <see cref="ILineFilter"/>, addressable by position. One
/// bit per file line plus a running count per block of <see cref="BlockLines"/> lines, grown in fixed-size chunks, so
/// memory is ~0.13 bytes per line however many pass. <see cref="Update"/> scans only the lines not scanned yet and
/// publishes as it goes; every read is safe while it runs. An unterminated last line is judged provisionally and
/// again on the next update. A rebuilt file (<see cref="FileLineIndex.Generation"/>) restarts from zero.
/// </summary>
public sealed class FilteredLineIndex
{
    public const int BlockLines = 1024;

    private const int WordsPerBlock = BlockLines / 64;
    private const int BlocksPerChunk = 256;
    private const int PublishLines = 4096;

    private readonly FileLineIndex _index;
    private readonly Func<ILineFilter> _createFilter;
    private readonly object _sync = new();
    private readonly SemaphoreSlim _updateGate = new(1, 1);
    private readonly List<Chunk> _chunks = [];

    private ILineFilter _filter;
    private long _generation = -1;
    private long _scanned;          // complete lines judged; their bits are final
    private long _matched;          // set bits
    private long _provisionalLine;  // the passing unterminated last line, or 0
    private int _version;

    private sealed class Chunk
    {
        public readonly ulong[] Bits = new ulong[BlocksPerChunk * WordsPerBlock];
        public readonly long[] Before = new long[BlocksPerChunk]; // passing lines before each block
    }

    public FilteredLineIndex(FileLineIndex index, Func<ILineFilter> createFilter)
    {
        _index = index;
        _createFilter = createFilter;
        _filter = createFilter();
    }

    /// <summary>Passing lines known so far.</summary>
    public long Count
    {
        get
        {
            lock (_sync)
            {
                return CountLocked;
            }
        }
    }

    /// <summary>Terminated file lines judged so far.</summary>
    public long ScannedLineCount
    {
        get
        {
            lock (_sync)
            {
                return _scanned;
            }
        }
    }

    /// <summary>Changes whenever earlier results are thrown away (the file was rebuilt), so cached positions are stale.</summary>
    public int Version
    {
        get
        {
            lock (_sync)
            {
                return _version;
            }
        }
    }

    /// <summary>The unterminated last line when it currently passes, else 0.</summary>
    public long ProvisionalLine
    {
        get
        {
            lock (_sync)
            {
                return _provisionalLine;
            }
        }
    }

    private long CountLocked => _matched + (_provisionalLine > 0 ? 1 : 0);

    /// <summary>The line number of the <paramref name="position"/>-th (0-based) passing line.</summary>
    public long LineAt(long position)
    {
        lock (_sync)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(position);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(position, CountLocked);
            return LineAtLocked(position);
        }
    }

    /// <summary>Line numbers of up to <paramref name="count"/> passing lines from position <paramref name="first"/>.</summary>
    public long[] LinesFrom(long first, int count)
    {
        lock (_sync)
        {
            var length = (int)Math.Clamp(CountLocked - first, 0, count);
            var lines = new long[first < 0 ? 0 : length];
            for (var i = 0; i < lines.Length; i++)
            {
                lines[i] = LineAtLocked(first + i);
            }

            return lines;
        }
    }

    /// <summary>Position of the first passing line numbered <paramref name="lineNumber"/> or higher —
    /// <see cref="Count"/> when there is none (yet).</summary>
    public long PositionAtOrAfter(long lineNumber)
    {
        lock (_sync)
        {
            if (lineNumber <= 1)
            {
                return 0;
            }

            var line = lineNumber - 1; // 0-based
            if (line >= _scanned)
            {
                return _matched + (_provisionalLine > 0 && _provisionalLine < lineNumber ? 1 : 0);
            }

            var block = line / BlockLines;
            var chunk = _chunks[(int)(block / BlocksPerChunk)];
            var local = (int)(block % BlocksPerChunk);
            var bit = (int)(line % BlockLines);
            var position = chunk.Before[local];
            var firstWord = local * WordsPerBlock;
            for (var w = 0; w < bit / 64; w++)
            {
                position += BitOperations.PopCount(chunk.Bits[firstWord + w]);
            }

            return position + BitOperations.PopCount(chunk.Bits[firstWord + bit / 64] & ((1UL << (bit % 64)) - 1));
        }
    }

    public bool Contains(long lineNumber)
    {
        lock (_sync)
        {
            if (lineNumber < 1)
            {
                return false;
            }

            var line = lineNumber - 1;
            if (line >= _scanned)
            {
                return lineNumber == _provisionalLine;
            }

            var block = line / BlockLines;
            var word = (int)(block % BlocksPerChunk) * WordsPerBlock + (int)(line % BlockLines) / 64;
            return (_chunks[(int)(block / BlocksPerChunk)].Bits[word] & (1UL << (int)(line % 64))) != 0;
        }
    }

    private long LineAtLocked(long position)
    {
        if (position >= _matched)
        {
            return _provisionalLine;
        }

        // Last block with no more than `position` passing lines before it.
        long low = 0, high = (_scanned - 1) / BlockLines;
        while (low < high)
        {
            var mid = low + (high - low + 1) / 2;
            if (_chunks[(int)(mid / BlocksPerChunk)].Before[mid % BlocksPerChunk] <= position)
            {
                low = mid;
            }
            else
            {
                high = mid - 1;
            }
        }

        var chunk = _chunks[(int)(low / BlocksPerChunk)];
        var local = (int)(low % BlocksPerChunk);
        var remaining = position - chunk.Before[local];
        for (var w = 0; ; w++)
        {
            var word = chunk.Bits[local * WordsPerBlock + w];
            var bits = BitOperations.PopCount(word);
            if (remaining < bits)
            {
                for (; remaining > 0; remaining--)
                {
                    word &= word - 1;
                }

                return low * BlockLines + w * 64 + BitOperations.TrailingZeroCount(word) + 1;
            }

            remaining -= bits;
        }
    }

    /// <summary>
    /// Judges the lines the index knows about that weren't judged before, on the calling thread. Returns false when the
    /// file was rebuilt while scanning, in which case nothing of the old content remains usable and the caller should
    /// update again. <paramref name="progress"/> reports 0..1 over the lines this call has to scan.
    /// </summary>
    public bool Update(IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        _updateGate.Wait(cancellationToken);
        try
        {
            var (generation, complete, total) = _index.GetState();
            if (generation != _generation)
            {
                Reset(generation);
            }

            if (total <= _scanned)
            {
                lock (_sync)
                {
                    _provisionalLine = 0;
                }

                progress?.Report(1);
                return true;
            }

            var first = _scanned + 1;
            var toScan = total - first + 1;
            var batch = new bool[PublishLines];
            var pending = 0;
            var provisional = 0L;
            var rebuilt = false;

            bool Publish()
            {
                lock (_sync)
                {
                    if (_index.Generation != generation)
                    {
                        pending = 0;
                        return false;
                    }

                    for (var i = 0; i < pending; i++)
                    {
                        AppendLocked(batch[i]);
                    }

                    pending = 0;
                    return true;
                }
            }

            try
            {
                _index.ScanLines(first, total, line =>
                {
                    if (line.LineNumber > complete)
                    {
                        provisional = _filter.Passes(line.Text, commit: false) ? line.LineNumber : 0;
                        return true;
                    }

                    batch[pending++] = _filter.Passes(line.Text, commit: true);
                    if (pending < PublishLines)
                    {
                        return true;
                    }

                    if (!Publish())
                    {
                        rebuilt = true;
                        return false;
                    }

                    // Only here, with nothing unpublished, so the filter's context matches what was published.
                    cancellationToken.ThrowIfCancellationRequested();
                    progress?.Report((double)(line.LineNumber - first + 1) / toScan);
                    return true;
                });
            }
            finally
            {
                // Also on an IO failure: the filter has seen these lines, so they must be kept.
                rebuilt |= !Publish();
            }

            if (rebuilt)
            {
                Reset(-1);
                return false;
            }

            lock (_sync)
            {
                _provisionalLine = provisional > _scanned ? provisional : 0;
            }

            progress?.Report(1);
            return true;
        }
        finally
        {
            _updateGate.Release();
        }
    }

    private void AppendLocked(bool passes)
    {
        var block = _scanned / BlockLines;
        var chunkIndex = (int)(block / BlocksPerChunk);
        if (chunkIndex == _chunks.Count)
        {
            _chunks.Add(new Chunk());
        }

        var chunk = _chunks[chunkIndex];
        var local = (int)(block % BlocksPerChunk);
        var bit = (int)(_scanned % BlockLines);
        if (bit == 0)
        {
            chunk.Before[local] = _matched;
        }

        if (passes)
        {
            chunk.Bits[local * WordsPerBlock + bit / 64] |= 1UL << (bit % 64);
            _matched++;
        }

        _scanned++;

        // A line that was provisional is final now.
        if (_provisionalLine > 0 && _provisionalLine <= _scanned)
        {
            _provisionalLine = 0;
        }
    }

    private void Reset(long generation)
    {
        _filter = _createFilter();
        lock (_sync)
        {
            _generation = generation;
            _chunks.Clear();
            _scanned = 0;
            _matched = 0;
            _provisionalLine = 0;
            _version++;
        }
    }
}
