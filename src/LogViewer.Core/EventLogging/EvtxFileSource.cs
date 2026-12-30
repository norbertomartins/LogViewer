using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Runtime.Versioning;
using LogViewer.Core.Tailing;

namespace LogViewer.Core.EventLogging;

/// <summary>
/// Reads an exported event log (<c>.evtx</c>) file once, on a background thread, delivering its events oldest
/// first in batches. Only the newest <c>capacity</c> records are formatted (older ones would be evicted by the
/// consumer's ring buffer anyway); each line number is the record's 1-based position in the whole file, matching
/// <see cref="EventLogSearchService.SearchFileAsync"/>.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class EvtxFileSource : IEventLogSource
{
    private const int DefaultBatchSize = 500;
    private static readonly TimeSpan MaxBatchAge = TimeSpan.FromMilliseconds(200);

    private readonly int _capacity;
    private readonly int _batchSize;

    // Guards delivery, so that once Stop returns nothing more is raised. Never held while reading or formatting.
    private readonly object _gate = new();
    private CancellationTokenSource? _run;
    private long _deliveredUpTo;
    private bool _disposed;

    public EvtxFileSource(string filePath, int capacity, int batchSize = DefaultBatchSize)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);

        FilePath = filePath;
        _capacity = capacity;
        _batchSize = batchSize;
    }

    public string FilePath { get; }

    public string DisplayName => FilePath;

    /// <summary>The current (or last) background read; completes when it has finished or been stopped.</summary>
    public Task Completion { get; private set; } = Task.CompletedTask;

    public event EventHandler<TailLinesReadEventArgs>? LinesRead;

    // A one-off read has no truncation/rotation, so this never fires — it's part of the ITailSource contract.
#pragma warning disable CS0067
    public event EventHandler<TailSourceResetEventArgs>? SourceReset;
#pragma warning restore CS0067

    public event EventHandler<TailSourceErrorEventArgs>? Error;

    /// <summary>Starts reading and returns at once. After <see cref="Stop"/>, resumes past the lines already delivered.</summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_disposed || _run is not null)
            {
                return;
            }

            var run = new CancellationTokenSource();
            _run = run;
            var token = run.Token;
            Completion = Task.Factory.StartNew(
                () => Read(token), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
    }

    /// <summary>Cancels the read without waiting for the reader thread.</summary>
    public void Stop()
    {
        lock (_gate)
        {
            _run?.Cancel();
            _run = null;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            Stop();
        }
    }

    private void Read(CancellationToken cancellationToken)
    {
        var batch = new List<TailLine>();
        try
        {
            if (!File.Exists(FilePath))
            {
                throw new FileNotFoundException("The file was not found.", FilePath);
            }

            var total = EvtxFile.CountRecords(FilePath, cancellationToken);
            var number = Math.Max(total - _capacity, Interlocked.Read(ref _deliveredUpTo));
            if (number >= total)
            {
                return; // Empty, or restarted after everything was delivered — seeking past the end would throw.
            }

            using var reader = EvtxFile.OpenReader(FilePath);
            if (number > 0)
            {
                reader.Seek(SeekOrigin.Begin, number);
            }

            var batchStarted = Stopwatch.GetTimestamp();
            while (!cancellationToken.IsCancellationRequested)
            {
                using var record = reader.ReadEvent();
                if (record is null)
                {
                    break;
                }

                number++;
                if (EventRecordFormatter.Format(record) is { } text)
                {
                    var timestamp = record.TimeCreated is { } created ? new DateTimeOffset(created) : DateTimeOffset.UtcNow;
                    batch.Add(new TailLine(number, 0, text, timestamp));
                }

                if (batch.Count >= _batchSize || (batch.Count > 0 && Stopwatch.GetElapsedTime(batchStarted) >= MaxBatchAge))
                {
                    Publish(ref batch, cancellationToken);
                    batchStarted = Stopwatch.GetTimestamp();
                }
            }

            Publish(ref batch, cancellationToken);
        }
        catch (Exception ex)
        {
            // Nothing may escape a background read: keep what was read and report the failure.
            Publish(ref batch, cancellationToken);
            var message = $"Could not read event log file '{FilePath}': {ex.Message}";
            Exception error = ex is UnauthorizedAccessException
                ? new UnauthorizedAccessException(message, ex)
                : new IOException(message, ex);
            lock (_gate)
            {
                if (!cancellationToken.IsCancellationRequested)
                {
                    Error?.Invoke(this, new TailSourceErrorEventArgs(error));
                }
            }
        }
    }

    private void Publish(ref List<TailLine> batch, CancellationToken cancellationToken)
    {
        if (batch.Count == 0)
        {
            return;
        }

        var lines = batch;
        batch = [];
        lock (_gate)
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                Interlocked.Exchange(ref _deliveredUpTo, lines[^1].LineNumber);
                LinesRead?.Invoke(this, new TailLinesReadEventArgs(lines));
            }
        }
    }
}
