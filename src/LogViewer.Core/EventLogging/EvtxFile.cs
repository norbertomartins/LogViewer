using System.Diagnostics.Eventing.Reader;
using System.Runtime.Versioning;

namespace LogViewer.Core.EventLogging;

/// <summary>Helpers for exported Windows event log (<c>.evtx</c>) files.</summary>
public static class EvtxFile
{
    private static ReadOnlySpan<byte> Signature => "ElfFile\0"u8;

    /// <summary>True when the file starts with the evtx signature, or has the <c>.evtx</c> extension — the latter
    /// even if it can't be read, so a locked or damaged file reports a proper error instead of being shown as
    /// text. Never throws.</summary>
    public static bool IsEvtx(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        if (path.EndsWith(".evtx", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> header = stackalloc byte[8];
            return stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) == header.Length
                && header.SequenceEqual(Signature);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    [SupportedOSPlatform("windows")]
    internal static EventLogReader OpenReader(string path) => new(new EventLogQuery(path, PathType.FilePath));

    /// <summary>How many records the file holds. The count in the file's metadata is used only after checking that
    /// exactly one record sits at its last position; otherwise the records are counted by reading them.</summary>
    [SupportedOSPlatform("windows")]
    internal static long CountRecords(string path, CancellationToken cancellationToken)
    {
        try
        {
            if (EventLogSession.GlobalSession.GetLogInformation(path, PathType.FilePath).RecordCount is { } reported
                && reported >= 0
                && IsExactCount(path, reported))
            {
                return reported;
            }
        }
        catch (EventLogException)
        {
            // Metadata unavailable or wrong — count below.
        }

        var count = 0L;
        using var reader = OpenReader(path);
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                using var record = reader.ReadEvent();
                if (record is null)
                {
                    break;
                }

                count++;
            }
        }
        catch (EventLogException) when (count > 0)
        {
            // Damaged part-way: the caller reads up to the same point, keeps those lines and reports the error.
        }

        return count;
    }

    [SupportedOSPlatform("windows")]
    internal static bool IsExactCount(string path, long count)
    {
        using var reader = OpenReader(path);
        try
        {
            if (count > 0)
            {
                reader.Seek(SeekOrigin.Begin, count - 1);
                using var last = reader.ReadEvent();
                if (last is null)
                {
                    return false;
                }
            }

            using var beyond = reader.ReadEvent();
            return beyond is null;
        }
        catch (InvalidOperationException)
        {
            // What ReadEvent throws after seeking past the last record.
            return false;
        }
    }
}
