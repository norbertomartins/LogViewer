using System.Buffers;
using LogViewer.Core.Structured;

namespace LogViewer.Core.Search;

/// <summary>A "does this line pass" test fed every line of a file in order. Stateful (parsers, multi-line entries),
/// so one instance serves one sequential pass and is not thread-safe.</summary>
public interface ILineFilter
{
    /// <summary>Whether <paramref name="line"/> passes. <paramref name="commit"/> is false for a line that may still
    /// grow (no newline yet): it is judged without becoming the context of the lines after it.</summary>
    bool Passes(string line, bool commit);
}

/// <summary>What to keep when filtering a whole file: a text/regex match (or its exclusion) and/or a minimum level.
/// <paramref name="FormatId"/> is the structured format whose parser supplies levels, or null to read them from the
/// text — matching a live document with structured view on and off.</summary>
public sealed record LineFilterSpec(
    string? Text = null,
    bool IsRegex = false,
    bool CaseSensitive = false,
    bool Exclude = false,
    int? MinLevelRank = null,
    string? FormatId = null)
{
    private static readonly SearchValues<char> RegexMetaChars = SearchValues.Create(@"\*+?|{}[]()^$.");

    public bool IsActive => !string.IsNullOrEmpty(Text) || MinLevelRank is not null;

    /// <summary>Compiles the spec into a factory of fresh filters. Fails only on an invalid regex. A line the regex
    /// times out on is kept, whether matches are being shown or excluded, as the live view does.</summary>
    public bool TryCreateFactory(out Func<ILineFilter> create, out string? error)
    {
        error = null;
        Func<string, bool?>? isMatch = null;
        if (!string.IsNullOrEmpty(Text))
        {
            // A pattern without metacharacters is matched as a substring, like the live filter.
            var isRegex = IsRegex && Text.AsSpan().IndexOfAny(RegexMetaChars) >= 0;
            if (!LineMatcher.TryCreateWithTimeouts(Text, isRegex, CaseSensitive, out var matcher, out error))
            {
                create = static () => new Filter(null, false, null, null);
                return false;
            }

            isMatch = matcher;
        }

        var exclude = Exclude;
        var minLevel = MinLevelRank;
        var formatId = FormatId;
        create = () => new Filter(isMatch, exclude, minLevel, minLevel is null ? null : LogLineParsers.Create(formatId));
        return true;
    }

    private sealed class Filter(Func<string, bool?>? isMatch, bool exclude, int? minLevel, ILogLineParser? parser) : ILineFilter
    {
        private readonly bool _joinsContinuations = parser is RegexLogLineParser { JoinsContinuationLines: true };
        private bool _hasOwner;
        private string? _ownerLevel;

        public bool Passes(string line, bool commit)
        {
            // Level first: it has to see every line to know which entry a continuation line belongs to.
            if (minLevel is { } minimum && (LevelRank(line, commit) is not { } rank || rank < minimum))
            {
                return false;
            }

            return isMatch?.Invoke(line) is not { } matched || matched != exclude;
        }

        private int? LevelRank(string line, bool commit)
        {
            string? level = null;
            if (parser is not null && parser.TryParse(line, out var parsed) && parsed is not null)
            {
                level = parsed.Level;
                if (commit)
                {
                    _hasOwner = true;
                    _ownerLevel = level;
                }
            }
            else if (_joinsContinuations && _hasOwner && line.Length > 0)
            {
                level = _ownerLevel;
            }

            return LogLevelSeverity.RankOfLine(level, line);
        }
    }
}
