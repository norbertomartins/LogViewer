using System.Runtime.CompilerServices;
using System.Text;
using LogViewer.Core.Tailing;

namespace LogViewer.Core.Search;

/// <summary>
/// Reads the lines of a text stream from its start without ever seeking, so that it works over a decompression stream
/// as well as over a file: the encoding is detected from the first chunk, which is then decoded like any other.
/// </summary>
internal static class StreamLineReader
{
    private const int BufferSize = 64 * 1024;

    /// <summary>The first chunk of a stream and what it says about the rest.</summary>
    internal readonly record struct Head(byte[] Buffer, int Count, Encoding Encoding, int PreambleLength)
    {
        /// <summary>NUL bytes in text that isn't UTF-16/32.</summary>
        public bool LooksBinary =>
            Encoding is not (UnicodeEncoding or UTF32Encoding) && Buffer.AsSpan(0, Count).Contains((byte)0);
    }

    public static async Task<Head> ReadHeadAsync(Stream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[BufferSize];
        var count = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken)
            .ConfigureAwait(false);
        using var sample = new MemoryStream(buffer, 0, count, writable: false);
        var (encoding, preambleLength) = EncodingDetector.Detect(sample);
        return new Head(buffer, count, encoding, preambleLength);
    }

    /// <summary>The lines completed by each chunk, with the byte offset where that chunk starts. The text after the
    /// last newline comes at the end, with the offset of the last chunk.</summary>
    public static async IAsyncEnumerable<(IReadOnlyList<string> Lines, long ChunkOffset)> ReadAsync(
        Stream stream, Head head, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var splitter = new LineSplitter(head.Encoding);
        var buffer = head.Buffer;
        var start = head.PreambleLength;
        var read = head.Count - start;
        var offset = (long)head.PreambleLength;
        var chunkOffset = offset;
        while (read > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            chunkOffset = offset;
            yield return (splitter.Append(buffer.AsSpan(start, read)), chunkOffset);
            offset += read;
            start = 0;
            read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        }

        if (splitter.Flush() is { } last)
        {
            yield return ([last], chunkOffset);
        }
    }
}
