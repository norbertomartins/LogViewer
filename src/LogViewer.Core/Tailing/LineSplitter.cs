using System.Text;

namespace LogViewer.Core.Tailing;

/// <summary>
/// Incrementally decodes a byte stream into lines, carrying a small pending-partial-line buffer
/// across calls so a line (or a multi-byte character) split across two reads is handled correctly.
/// </summary>
public sealed class LineSplitter
{
    private readonly Encoding _encoding;
    private readonly Decoder _decoder;
    private readonly StringBuilder _pending = new();
    private char[] _charBuffer = new char[4096];

    public LineSplitter(Encoding encoding)
    {
        _encoding = encoding;
        _decoder = encoding.GetDecoder();
    }

    /// <summary>
    /// Decodes <paramref name="bytes"/> and returns any newly completed lines. Text after the last
    /// newline is retained internally and prefixed to the next call's output instead of being dropped.
    /// </summary>
    public List<string> Append(ReadOnlySpan<byte> bytes)
    {
        var lines = new List<string>();
        if (bytes.IsEmpty)
        {
            return lines;
        }

        // Upper bound (covers chars the decoder still holds from a split sequence) — sizing the buffer from it avoids
        // a separate GetCharCount pass, which would decode every chunk twice.
        var maxCharCount = _encoding.GetMaxCharCount(bytes.Length);
        if (_charBuffer.Length < maxCharCount)
        {
            _charBuffer = new char[maxCharCount];
        }

        var charCount = _decoder.GetChars(bytes, _charBuffer, flush: false);
        var span = _charBuffer.AsSpan(0, charCount);

        var start = 0;
        int offset;
        while ((offset = span[start..].IndexOf('\n')) >= 0)
        {
            var i = start + offset;
            var segment = span[start..i];
            if (!segment.IsEmpty && segment[^1] == '\r')
            {
                segment = segment[..^1];
            }

            lines.Add(_pending.Length == 0 ? segment.ToString() : _pending.Append(segment).ToString());
            _pending.Clear();
            start = i + 1;
        }

        if (start < span.Length)
        {
            _pending.Append(span[start..]);
        }

        return lines;
    }

    /// <summary>
    /// Ends the stream: returns the text after the last newline (without a trailing '\r'), or null when there is
    /// none, and resets the splitter. For one-shot readers at end of file; live tailing must not call this, since
    /// the rest of the line may still be written.
    /// </summary>
    public string? Flush()
    {
        // The decoder may still hold an incomplete multi-byte sequence, which comes out as a replacement character.
        var maxCharCount = _encoding.GetMaxCharCount(0);
        if (_charBuffer.Length < maxCharCount)
        {
            _charBuffer = new char[maxCharCount];
        }

        var charCount = _decoder.GetChars([], _charBuffer, flush: true);
        _pending.Append(_charBuffer, 0, charCount);

        string? last = null;
        if (_pending.Length > 0)
        {
            var length = _pending[^1] == '\r' ? _pending.Length - 1 : _pending.Length;
            last = _pending.ToString(0, length);
        }

        Reset();
        return last;
    }

    /// <summary>Discards any buffered partial line and decoder state, e.g. after a truncation/rotation reset.</summary>
    public void Reset()
    {
        _pending.Clear();
        _decoder.Reset();
    }
}
