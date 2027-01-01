namespace LogViewer.Core.EventLogging;

/// <summary>
/// Finds the events a channel search returned among the ones a live document holds. Their numbers don't agree (the
/// document numbers the newest events from 1, the search counts from the channel's oldest), so they are matched by their
/// text, which starts with the time.
/// </summary>
public static class BufferedEventLocator
{
    /// <summary>For each result, in channel order, the number of its line in <paramref name="buffer"/> or null when it
    /// isn't there. Identical events are paired from the newest backwards, since the buffer holds the newest ones.
    /// An excerpt (with its ellipses) matches a line that contains it.</summary>
    public static IReadOnlyList<long?> Locate(
        IEnumerable<(long LineNumber, string Text)> buffer, IReadOnlyList<(string Text, bool IsExcerpt)> results)
    {
        var lines = buffer.ToList();
        var byText = new Dictionary<string, Stack<long>>(StringComparer.Ordinal);
        foreach (var (number, text) in lines)
        {
            if (!byText.TryGetValue(text, out var numbers))
            {
                byText[text] = numbers = new Stack<long>();
            }

            numbers.Push(number);
        }

        var found = new long?[results.Count];
        var taken = new HashSet<long>();
        for (var i = results.Count - 1; i >= 0; i--)
        {
            var (text, isExcerpt) = results[i];
            if (!isExcerpt)
            {
                if (byText.TryGetValue(text, out var numbers) && numbers.TryPop(out var number))
                {
                    found[i] = number;
                }

                continue;
            }

            var piece = text.Trim('\u2026');
            for (var j = lines.Count - 1; j >= 0; j--)
            {
                if (lines[j].Text.Contains(piece, StringComparison.Ordinal) && taken.Add(lines[j].LineNumber))
                {
                    found[i] = lines[j].LineNumber;
                    break;
                }
            }
        }

        return found;
    }
}
