using System.Text.RegularExpressions;

namespace LogViewer.Core.Redaction;

/// <summary>Finds secret values in one line. Built-in patterns use the non-backtracking engine, and the
/// <c>key=value</c> scan is hand-written, so no input can make them run away.</summary>
internal static class SecretDetector
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);

    private static readonly Regex Shapes = Create(
        @"(?:AKIA|ASIA)[0-9A-Z]{16}|gh[pousr]_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}|xox[abposr]-[A-Za-z0-9\-]{10,}" +
        @"|sk-[A-Za-z0-9_\-]{20,}|AIza[0-9A-Za-z_\-]{30,}|eyJ[A-Za-z0-9_\-]+\.[A-Za-z0-9_\-]+\.[A-Za-z0-9_\-]*");

    private static readonly Regex BearerOrBasic = Create(@"\b(?i:bearer|basic)[ \t]+(?<value>[A-Za-z0-9._~+/=\-]{8,})");

    private static readonly Regex CommandLineSwitch = Create(
        @"--?(?i:password|passwd|pwd|token|secret|client-secret|api-?key)[ \t]+(?<value>""[^""]*""|[^ \t""'\-][^ \t""']*)");

    private static readonly Regex XmlElement = Create(@"<(?<name>[A-Za-z_][A-Za-z0-9_.\-:]*)(?:[ \t][^<>]*)?>(?<value>[^<]+)</");

    private static readonly Regex XmlTag = Create(@"<[A-Za-z_][^<>]*>");

    private static readonly Regex XmlAttribute = Create(
        @"(?<name>(?i:key|name|value))[ \t]*=[ \t]*(?:\\*""(?<value>[^""]*)""|\\*'(?<value>[^']*)')");

    // {"name":"password","value":"x"} and {"value":"x","key":"password"}, also as escaped JSON.
    private static readonly Regex NameThenValue = Create(
        @"\\*""(?i:name|key)\\*""[ \t]*:[ \t]*\\*""(?<name>[A-Za-z0-9_.\-]+)\\*""[ \t]*,[ \t]*\\*""(?i:value)\\*""[ \t]*:[ \t]*");

    private static readonly Regex ValueThenName = Create(
        @"\\*""(?i:value)\\*""[ \t]*:[ \t]*\\*""(?<value>(?:[^""\\]|\\.)*)""[ \t]*,[ \t]*\\*""(?i:name|key)\\*""[ \t]*:[ \t]*\\*""(?<name>[A-Za-z0-9_.\-]+)\\*""");

    private static readonly Regex CurlUser = Create(@"(?:^|[ \t])(?:-u|--user)[ \t=]*[""']?(?<value>[^ \t""':]+:[^ \t""']+)");

    // Status messages after "key: " that are not the value of the key.
    private static readonly Regex StatusPhrase = Create(
        @"^(?:user not found|not found|not set|not provided|expired|required|missing|invalid|incorrect|revoked)(?:$|[.,;)\]}])");

    private static readonly Regex PathValue = Create(@"^(?:(?:~|\.\.?)?(?:/[A-Za-z0-9_.\-]+)+/?|[A-Za-z]:[\\/][A-Za-z0-9_.\-\\/]*)$");

    private static Regex Create(string pattern) =>
        new(pattern, RegexOptions.NonBacktracking | RegexOptions.CultureInvariant, Timeout);

    /// <summary>Adds the secret values found in <paramref name="line"/>; spans of URL user info are also added to
    /// <paramref name="userInfo"/> so that "password@host" isn't then taken for an email address.</summary>
    public static void Find(string line, List<RedactionSpan> spans, List<RedactionSpan> userInfo)
    {
        foreach (Match match in Shapes.Matches(line))
        {
            if (match.Index == 0 || !char.IsLetterOrDigit(line[match.Index - 1]))
            {
                Add(spans, match.Index, match.Index + match.Length);
            }
        }

        foreach (Match match in BearerOrBasic.Matches(line))
        {
            var value = match.Groups["value"];
            // "Basic authentication" and "Bearer token-less" are prose; real tokens mix in digits, symbols or capitals.
            if (value.Value.Skip(1).Any(c => char.IsDigit(c) || char.IsUpper(c) || c is '.' or '_' or '~' or '+' or '/' or '='))
            {
                Add(spans, value.Index, value.Index + value.Length);
            }
        }

        foreach (Match match in CommandLineSwitch.Matches(line))
        {
            var value = match.Groups["value"];
            Add(spans, value.Index, value.Index + value.Length);
        }

        foreach (Match match in XmlElement.Matches(line))
        {
            var value = match.Groups["value"];
            if (SensitiveNames.IsSensitive(match.Groups["name"].Value) && !IsHarmless(value.Value))
            {
                Add(spans, value.Index, value.Index + value.Length);
            }
        }

        FindUserInfo(line, spans, userInfo);
        FindPairs(line, spans);
        FindAssignments(line, spans);
    }

    /// <summary><c>scheme://user:password@host</c>. The password may hold '@', '/', '#' or '?', so it ends at the last
    /// '@' of the URL that isn't part of a query.</summary>
    private static void FindUserInfo(string line, List<RedactionSpan> spans, List<RedactionSpan> userInfo)
    {
        for (var scheme = line.IndexOf("://", StringComparison.Ordinal); scheme >= 0;)
        {
            var start = scheme + 3;
            var next = line.IndexOf("://", start, StringComparison.Ordinal);
            var isUrl = scheme > 0 && char.IsAsciiLetterOrDigit(line[scheme - 1]);
            scheme = next;

            var limit = next < 0 ? line.Length : next;
            var end = start;
            while (end < limit && !char.IsWhiteSpace(line[end]) && line[end] is not ('"' or '<' or '>'))
            {
                end++;
            }

            var token = line.AsSpan(start, end - start);
            var at = token.IndexOf('@');
            if (!isUrl || at < 0)
            {
                continue;
            }

            var slash = token.IndexOfAny('/', '?', '#');
            var authority = slash < 0 ? token : token[..slash];
            if (!authority.Contains('@'))
            {
                // "host", "host:8080" or "[::1]:80": the '@' belongs to the path or the query.
                var colon = authority.LastIndexOf(':');
                if (colon < 0 || authority[0] == '[' || !authority[(colon + 1)..].ContainsAnyExceptInRange('0', '9'))
                {
                    continue;
                }
            }

            for (var following = token[(at + 1)..].IndexOf('@'); following >= 0; following = token[(at + 1)..].IndexOf('@'))
            {
                if (token.Slice(at + 1, following).ContainsAny('?', '='))
                {
                    break;
                }

                at += following + 1;
            }

            if (token[..at].Contains(':') || at >= 16)
            {
                Add(spans, start, start + at);
                Add(userInfo, start, start + at);
            }
        }
    }

    /// <summary>Secrets named by a neighbouring field or attribute, and <c>curl -u user:password</c>.</summary>
    private static void FindPairs(string line, List<RedactionSpan> spans)
    {
        if (line.Contains('<'))
        {
            foreach (Match tag in XmlTag.Matches(line))
            {
                var sensitive = false;
                Group? value = null;
                foreach (Match attribute in XmlAttribute.Matches(tag.Value))
                {
                    if (attribute.Groups["name"].Value.Equals("value", StringComparison.OrdinalIgnoreCase))
                    {
                        value = attribute.Groups["value"];
                    }
                    else
                    {
                        sensitive |= SensitiveNames.IsSensitive(attribute.Groups["value"].Value.TrimEnd('\\'));
                    }
                }

                if (sensitive && value is not null)
                {
                    var from = tag.Index + value.Index;
                    AddUnlessHarmless(line, from, from + value.Value.TrimEnd('\\').Length, spans);
                }
            }
        }

        if (line.Contains('"'))
        {
            var lineContext = new LineContext(line);
            foreach (Match match in NameThenValue.Matches(line))
            {
                if (SensitiveNames.IsSensitive(match.Groups["name"].Value))
                {
                    AddValue(lineContext, "secret", match.Index, match.Index + match.Length, ':', true, spans);
                }
            }

            foreach (Match match in ValueThenName.Matches(line))
            {
                if (SensitiveNames.IsSensitive(match.Groups["name"].Value))
                {
                    var value = match.Groups["value"];
                    AddUnlessHarmless(line, value.Index, value.Index + value.Value.TrimEnd('\\').Length, spans);
                }
            }
        }

        if (line.Contains("curl", StringComparison.OrdinalIgnoreCase))
        {
            foreach (Match match in CurlUser.Matches(line))
            {
                var value = match.Groups["value"];
                Add(spans, value.Index, value.Index + value.Length);
            }
        }
    }

    /// <summary><c>key=value</c>, <c>key: value</c>, <c>"key":"value"</c> (also escaped JSON, and <c>key%3Dvalue</c>) for
    /// sensitive names.</summary>
    private static void FindAssignments(string line, List<RedactionSpan> spans)
    {
        var context = new LineContext(line);
        for (var i = 0; i < line.Length; i++)
        {
            var separator = line[i];
            var width = 1;
            if (separator == '%' && i + 2 < line.Length && line[i + 1] == '3' && line[i + 2] is 'D' or 'd')
            {
                width = 3;
            }
            else if (separator is not (':' or '='))
            {
                continue;
            }

            var next = i + width < line.Length ? line[i + width] : '\0';
            if (separator == ':' && (next is ':' || (next == '/' && i + 2 < line.Length && line[i + 2] == '/')))
            {
                i++;
                continue;
            }

            if (i > 0 && line[i - 1] is '=' or '!' or '<' or '>' or ':')
            {
                continue;
            }

            var name = ReadNameBackwards(line, i, out var nameStart, out var quotedName);
            if (!SensitiveNames.IsSensitive(name))
            {
                continue;
            }

            var valueStart = i + width;
            if (width == 1 && next is '=' or '>')
            {
                valueStart++;
            }

            valueStart = SkipBlanks(line, valueStart);
            var scanned = AddValue(context, name, nameStart, valueStart, separator, quotedName, spans);

            // What was just read as a value is not searched again: repeated keys would make this quadratic.
            i = Math.Max(i, scanned - 1);
        }
    }

    private static string ReadNameBackwards(string line, int separator, out int start, out bool quoted)
    {
        var end = separator;
        while (end > 0 && line[end - 1] is ' ' or '\t')
        {
            end--;
        }

        quoted = end > 0 && line[end - 1] is '"' or '\'';
        if (quoted)
        {
            end--;
            while (end > 0 && line[end - 1] == '\\')
            {
                end--;
            }
        }

        start = end;
        while (start > 0 && IsNameChar(line[start - 1]))
        {
            start--;
        }

        var name = line[start..end];

        // "api key", "session id", "secret access key": join the words before a generic last word.
        if (name.Equals("key", StringComparison.OrdinalIgnoreCase) || name.Equals("id", StringComparison.OrdinalIgnoreCase))
        {
            var from = start;
            for (var words = 0; words < 2; words++)
            {
                var wordEnd = from;
                while (wordEnd > 0 && line[wordEnd - 1] == ' ')
                {
                    wordEnd--;
                }

                var wordStart = wordEnd;
                while (wordStart > 0 && char.IsLetter(line[wordStart - 1]))
                {
                    wordStart--;
                }

                var word = line[wordStart..wordEnd].ToLowerInvariant();
                if (wordEnd == from || word is not ("api" or "access" or "private" or "account" or "session" or "secret" or "shared"))
                {
                    break;
                }

                name = word + name;
                from = wordStart;
            }
        }

        return name;
    }

    private static bool IsNameChar(char c) => char.IsLetterOrDigit(c) || c is '_' or '-' or '.';

    private static int SkipBlanks(string line, int index)
    {
        while (index < line.Length && line[index] is ' ' or '\t')
        {
            index++;
        }

        return index;
    }

    /// <summary>"Server=x;Password=a b;" — a value there runs to the next pair, spaces included.</summary>
    private static bool IsInConnectionString(string line, int nameStart)
    {
        var i = nameStart - 1;
        while (i >= 0 && line[i] == ' ')
        {
            i--;
        }

        return i >= 0 && line[i] == ';';
    }

    /// <summary>What is computed at most once per line, whatever the number of keys in it.</summary>
    private sealed class LineContext(string line)
    {
        private List<int>? _pairSemicolons;
        private List<int>? _spacedPairs;

        public string Line => line;

        /// <summary>"Password=a b;Server=x": the value is the first pair of a connection string.</summary>
        public bool StartsConnectionString(int valueStart)
        {
            if (_pairSemicolons is null)
            {
                _pairSemicolons = [];
                _spacedPairs = [];
                for (var i = 0; i < line.Length; i++)
                {
                    if (line[i] == ';' && IsPair(line, i + 1))
                    {
                        _pairSemicolons.Add(i);
                    }
                    else if (line[i] is ' ' or '\t' && i + 1 < line.Length && IsNameChar(line[i + 1]) && IsSingleWordPair(line, i + 1))
                    {
                        _spacedPairs.Add(i);
                    }
                }
            }

            var semicolon = FirstAtOrAfter(_pairSemicolons, valueStart);
            return semicolon >= 0 && (FirstAtOrAfter(_spacedPairs!, valueStart) is var spaced && (spaced < 0 || spaced > semicolon));
        }

        private static int FirstAtOrAfter(List<int> sorted, int position)
        {
            var index = sorted.BinarySearch(position);
            index = index < 0 ? ~index : index;
            return index < sorted.Count ? sorted[index] : -1;
        }

        private static bool IsSingleWordPair(string line, int i)
        {
            var end = i;
            while (end < line.Length && end - i < 60 && IsNameChar(line[end]))
            {
                end++;
            }

            return end > i && end < line.Length && line[end] == '=';
        }
    }

    /// <summary>Whether what follows a ';' or '&amp;' is another <c>name=</c> pair (or nothing), and so ends a value. A name
    /// may have several words in a connection string ("Initial Catalog="), not in a query.</summary>
    private static bool IsPair(string line, int i, int maxWords = 3)
    {
        i = SkipBlanks(line, i);
        if (i >= line.Length || line[i] is '"' or '\'')
        {
            return true;
        }

        if (!char.IsLetter(line[i]) && line[i] != '_')
        {
            return false;
        }

        for (var words = 0; words < maxWords; words++)
        {
            var start = i;
            while (i < line.Length && i - start < 60 && (IsNameChar(line[i]) || line[i] is '[' or ']' or '%'))
            {
                i++;
            }

            if (i == start || i >= line.Length)
            {
                return false;
            }

            if (line[i] == '=')
            {
                return true;
            }

            if (line[i] != ' ')
            {
                return false;
            }

            i++;
        }

        return false;
    }

    /// <summary>Adds the value that starts at <paramref name="start"/> and returns where reading it stopped.</summary>
    private static int AddValue(
        LineContext context, string name, int nameStart, int start, char separator, bool quotedName, List<RedactionSpan> spans)
    {
        var line = context.Line;
        if (start >= line.Length)
        {
            return start;
        }

        var authorization = name.EndsWith("authorization", StringComparison.OrdinalIgnoreCase);
        var header = separator == ':' && !quotedName;
        if (header && name.EndsWith("cookie", StringComparison.OrdinalIgnoreCase))
        {
            // Every "a=b; c=d" pair of the header, quotes included.
            var cookieEnd = FindHeaderEnd(line, nameStart);
            AddUnlessHarmless(line, start, cookieEnd, spans);
            return cookieEnd;
        }

        var backslashes = 0;
        while (start + backslashes < line.Length && line[start + backslashes] == '\\')
        {
            backslashes++;
        }

        if (start + backslashes < line.Length && line[start + backslashes] is '"' or '\'')
        {
            var from = start + backslashes + 1;
            var to = FindClosingQuote(line, from, line[start + backslashes], backslashes);
            if (authorization)
            {
                from = SkipScheme(line, from, to, out _);
            }

            AddUnlessHarmless(line, from, to, spans);
            return to;
        }

        if (line[start] is '{' or '[' && (quotedName || (SkipBlanks(line, start + 1) is var inner && inner < line.Length && line[inner] is '"' or '\'')))
        {
            var close = FindClosingBracket(line, start);
            Add(spans, start, close);
            return close;
        }

        if (authorization)
        {
            start = SkipScheme(line, start, line.Length, out var scheme);
            if (header && !scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) && !scheme.Equals("Basic", StringComparison.OrdinalIgnoreCase))
            {
                // Digest, signatures and the like: the parameters are all part of the credential.
                var headerEnd = FindHeaderEnd(line, nameStart);
                AddUnlessHarmless(line, start, headerEnd, spans);
                return headerEnd;
            }
        }

        var end = start;
        var encoded = separator == '%';
        if (!encoded && (IsInConnectionString(line, nameStart) || (separator == '=' && context.StartsConnectionString(start))))
        {
            while (end < line.Length && line[end] is not ('"' or '\'') && !(line[end] == ';' && IsPair(line, end + 1)))
            {
                end++;
            }
        }
        else
        {
            while (end < line.Length && !char.IsWhiteSpace(line[end]) && line[end] is not ('"' or '\'' or '<' or '>')
                && !(line[end] is ';' or '&' && IsPair(line, end + 1, line[end] == ';' ? 3 : 1))
                && !(encoded && (line[end] == '&' || line.AsSpan(end).StartsWith("%26"))))
            {
                end++;
            }
        }

        var scanned = end;
        while (end > start && line[end - 1] is ',' or ')' or '}' or ']' or '.' or '\\' or ' ')
        {
            end--;
        }

        if (end > start && !IsStatusOrPath(line, name, start, end, separator, quotedName))
        {
            AddUnlessHarmless(line, start, end, spans);
        }

        return scanned;
    }

    private static bool IsStatusOrPath(string line, string name, int start, int end, char separator, bool quotedName)
    {
        // "PWD" on its own is usually the working directory.
        if (name.Equals("pwd", StringComparison.OrdinalIgnoreCase) && PathValue.IsMatch(line[start..end]))
        {
            return true;
        }

        return separator == ':' && !quotedName && StatusPhrase.IsMatch(line.Substring(start, Math.Min(line.Length - start, 20)));
    }

    /// <summary>Where a header's value ends: at the closing quote when the header is inside a string, else at the end of
    /// the line.</summary>
    private static int FindHeaderEnd(string line, int nameStart)
    {
        if (nameStart == 0 || line[nameStart - 1] is not ('"' or '\''))
        {
            return line.Length;
        }

        var backslashes = 0;
        while (nameStart - 2 - backslashes >= 0 && line[nameStart - 2 - backslashes] == '\\')
        {
            backslashes++;
        }

        return FindClosingQuote(line, nameStart, line[nameStart - 1], backslashes);
    }

    private static int SkipScheme(string line, int from, int to, out string scheme)
    {
        var space = from;
        while (space < to && (char.IsAsciiLetterOrDigit(line[space]) || line[space] == '-'))
        {
            space++;
        }

        if (space > from && space < to && line[space] == ' ')
        {
            scheme = line[from..space];
            return SkipBlanks(line, space);
        }

        scheme = string.Empty;
        return from;
    }

    /// <summary>The closing quote of a string opened by a quote preceded by <paramref name="backslashes"/> backslashes
    /// (0 for plain JSON, 1 for JSON inside a JSON string, …); quotes escaped one level deeper are skipped.</summary>
    private static int FindClosingQuote(string line, int from, char quote, int backslashes)
    {
        var run = 0;
        for (var i = from; i < line.Length; i++)
        {
            if (line[i] == '\\')
            {
                run++;
                continue;
            }

            if (line[i] == quote && run % (2 * (backslashes + 1)) == backslashes)
            {
                return i - backslashes;
            }

            run = 0;
        }

        return line.Length;
    }

    private static int FindClosingBracket(string line, int start)
    {
        var depth = 0;
        var inString = false;
        for (var i = start; i < line.Length; i++)
        {
            var c = line[i];
            if (inString)
            {
                if (c == '\\')
                {
                    i++;
                }
                else if (c == '"')
                {
                    inString = false;
                }
            }
            else if (c == '"')
            {
                inString = true;
            }
            else if (c is '{' or '[')
            {
                depth++;
            }
            else if (c is '}' or ']' && --depth == 0)
            {
                return i + 1;
            }
        }

        return line.Length;
    }

    public static bool IsHarmless(string value)
    {
        var trimmed = value.AsSpan().Trim();
        if (trimmed.IsEmpty || !trimmed.ContainsAnyExcept('*'))
        {
            return true;
        }

        return trimmed.ToString().ToLowerInvariant() is "null" or "nil" or "none" or "true" or "false" or "undefined" or "(null)";
    }

    private static void AddUnlessHarmless(string line, int start, int end, List<RedactionSpan> spans)
    {
        if (end > start && !IsHarmless(line[start..end]))
        {
            Add(spans, start, end);
        }
    }

    private static void Add(List<RedactionSpan> spans, int start, int end) =>
        spans.Add(new RedactionSpan(start, end, RedactionKind.Secret));
}
