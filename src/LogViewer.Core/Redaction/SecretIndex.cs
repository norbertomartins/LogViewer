namespace LogViewer.Core.Redaction;

/// <summary>Finds every occurrence of a set of known secrets (at least four characters each) in a line, in time that
/// depends on the line's length and hardly on how many secrets there are.</summary>
internal sealed class SecretIndex
{
    private const int LongValue = 64;

    private readonly HashSet<string> _values = new(StringComparer.Ordinal);
    private readonly HashSet<ulong> _prefixes = [];
    private string[]? _sorted;
    private int _shortest = int.MaxValue;

    public bool IsEmpty => _values.Count == 0;

    public IReadOnlyCollection<string> Values => _values;

    public void Add(string value)
    {
        if (value.Length >= 4 && _values.Add(value))
        {
            _prefixes.Add(Prefix(value, 0));
            _shortest = Math.Min(_shortest, value.Length);
            _sorted = null;
        }
    }

    public void Find(string line, List<RedactionSpan> spans)
    {
        if (IsEmpty || line.Length < _shortest)
        {
            return;
        }

        if (_sorted is null)
        {
            _sorted = [.. _values];
            Array.Sort(_sorted, StringComparer.Ordinal);
        }

        int start = -1, end = -1;
        // No value fits in what is left after the last of these positions; without that bound, comparing the tail of a long
        // repetitive line against a long value would be quadratic.
        for (var i = 0; i <= line.Length - _shortest; i++)
        {
            if (!_prefixes.Contains(Prefix(line, i)))
            {
                continue;
            }

            var length = LongestAt(line.AsSpan(i));
            if (length == 0)
            {
                continue;
            }

            if (i > end)
            {
                if (start >= 0)
                {
                    spans.Add(new RedactionSpan(start, end, RedactionKind.Secret));
                }

                start = i;
            }

            end = Math.Max(end, i + length);

            // Looking for overlaps inside a long match would cost its length at every position.
            if (length > LongValue)
            {
                i += length - 1;
            }
        }

        if (start >= 0)
        {
            spans.Add(new RedactionSpan(start, end, RedactionKind.Secret));
        }
    }

    private static ulong Prefix(string text, int i) =>
        text[i] | ((ulong)text[i + 1] << 16) | ((ulong)text[i + 2] << 32) | ((ulong)text[i + 3] << 48);

    /// <summary>The length of the longest value that <paramref name="text"/> starts with, or 0.</summary>
    private int LongestAt(ReadOnlySpan<char> text)
    {
        while (text.Length >= 4)
        {
            // The greatest value not after the text is the only candidate at this length of text.
            int low = 0, high = _sorted!.Length;
            while (low < high)
            {
                var middle = (low + high) / 2;
                if (text.SequenceCompareTo(_sorted[middle]) >= 0)
                {
                    low = middle + 1;
                }
                else
                {
                    high = middle;
                }
            }

            if (low == 0)
            {
                return 0;
            }

            var candidate = _sorted[low - 1];
            var common = text.CommonPrefixLength(candidate);
            if (common == candidate.Length)
            {
                return common;
            }

            text = text[..common];
        }

        return 0;
    }
}
