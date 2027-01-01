using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LogViewer.Core.Structured;

namespace LogViewer.Core.Redaction;

/// <summary>
/// Hides sensitive values for one export/copy operation, from a snapshot of the settings. The same value always gets
/// the same numbered placeholder within the operation, so lines can still be correlated. Not thread safe.
/// </summary>
public sealed partial class Redactor
{
    public const string HiddenLine = "[LINE HIDDEN]";

    /// <summary>Above this many lines lost to regex timeouts the operation is abandoned: a rule is pathological.</summary>
    private const int MaxHiddenLines = 20;

    private const int MinRepeatedSecretLength = 4;

    /// <summary>Shorter secrets are only hidden on their own line: "password=admin" must not blank every "admin".</summary>
    private const int MinSharedSecretLength = 8;

    private readonly SecretIndex _shared = new();
    private readonly Dictionary<StructuredLogEvent, IReadOnlyList<string>> _eventSecrets = new(ReferenceEqualityComparer.Instance);

    private readonly bool _hideSecrets;
    private readonly bool _hideEmails;
    private readonly bool _hideIpAddresses;
    private readonly List<(string Name, Regex Regex, bool HasValueGroup)> _rules = [];
    private readonly Dictionary<(string Prefix, string Value), string> _placeholders = [];
    private readonly Dictionary<string, int> _counters = [];
    private readonly int[] _counts = new int[4];
    private int _hiddenLines;
    private PemBlock? _streamPem;

    /// <exception cref="InvalidRedactionRuleException">An enabled custom rule can't be used.</exception>
    public Redactor(RedactionSettings settings, TimeSpan? customRuleTimeout = null)
    {
        _hideSecrets = settings.HideSecrets;
        _hideEmails = settings.HideEmails;
        _hideIpAddresses = settings.HideIpAddresses;
        foreach (var rule in (settings.CustomRules ?? []).Where(r => r.IsEnabled))
        {
            if (!RedactionRule.TryCreateRegex(rule, customRuleTimeout ?? TimeSpan.FromMilliseconds(250), out var regex, out var error))
            {
                throw new InvalidRedactionRuleException(rule.Name, error!);
            }

            _rules.Add((PlaceholderName(rule.Name), regex!, rule.IsRegex && regex!.GetGroupNames().Contains(RedactionRule.ValueGroup)));
        }
    }

    public RedactionSummary Summary => new(
        _counts[(int)RedactionKind.Secret], _counts[(int)RedactionKind.Email], _counts[(int)RedactionKind.IpAddress],
        _counts[(int)RedactionKind.Custom], _hiddenLines);

    /// <summary>First pass of an operation over several lines: call it for every text before redacting any, so that a
    /// secret recognised in one of them is also hidden where it appears without its key.</summary>
    public void Collect(string text) => Share(FindSecretValues(text));

    /// <inheritdoc cref="Collect(string)"/>
    public void Collect(StructuredLogEvent structured) => Share(SecretsOf(structured));

    private void Share(IReadOnlyList<string> secrets)
    {
        foreach (var secret in Expand(secrets))
        {
            if (secret.Length >= MinSharedSecretLength && !SecretDetector.IsHarmless(secret))
            {
                _shared.Add(secret);
            }
        }
    }

    /// <summary>Looks at a whole line of which only <c>line[start..start+length]</c> will be kept. Null when the line
    /// can't be analysed (a regex timed out): then the excerpt mustn't be copied.</summary>
    public ExcerptRedaction? AnalyzeExcerpt(string line, int start, int length)
    {
        var end = start + length;
        var spans = new List<RedactionSpan>();
        PemBlock? pem = null;
        try
        {
            var lineStart = 0;
            foreach (var part in line.Split('\n'))
            {
                var text = part.TrimEnd('\r');
                foreach (var span in Analyze(text, ref pem, []))
                {
                    var from = Math.Max(start, lineStart + span.Start);
                    var to = Math.Min(end, lineStart + span.End);
                    if (to > from)
                    {
                        spans.Add(span with { Start = from - start, End = to - start, Value = text[span.Start..span.End] });
                    }
                }

                lineStart += part.Length + 1;
            }
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }

        return new ExcerptRedaction(spans, [.. FindSecretValues(line).Distinct(StringComparer.Ordinal)], start > 0, end < line.Length);
    }

    /// <summary>The first pass (see <see cref="Collect(string)"/>) for an excerpted line: the secrets of all of it.</summary>
    public void Collect(ExcerptRedaction excerpted) => Share(excerpted.Secrets);

    /// <summary>Redacts an excerpt, numbering its values as everywhere else in this operation.</summary>
    public string RedactExcerpt(string excerpt, ExcerptRedaction excerpted)
    {
        Share(excerpted.Secrets);

        // A private key's lines share a placeholder within one operation, not with an earlier one.
        var spans = excerpted.Spans.Select(s => s.Block is null ? s : s with { Block = new PemBlock() }).ToList();

        // A secret known from another line may have been cut in two by the edge of the excerpt.
        foreach (var secret in _shared.Values)
        {
            if (excerpted.ClippedStart && excerpted.ClippedEnd && secret.Length > excerpt.Length
                && secret.Contains(excerpt, StringComparison.Ordinal))
            {
                spans.Add(new RedactionSpan(0, excerpt.Length, RedactionKind.Secret, Value: secret));
                continue;
            }

            for (var k = Math.Min(secret.Length - 1, excerpt.Length); excerpted.ClippedStart && k >= MinRepeatedSecretLength; k--)
            {
                if (excerpt.AsSpan().StartsWith(secret.AsSpan(secret.Length - k), StringComparison.Ordinal))
                {
                    spans.Add(new RedactionSpan(0, k, RedactionKind.Secret, Value: secret));
                    break;
                }
            }

            for (var k = Math.Min(secret.Length - 1, excerpt.Length); excerpted.ClippedEnd && k >= MinRepeatedSecretLength; k--)
            {
                if (excerpt.AsSpan().EndsWith(secret.AsSpan(0, k), StringComparison.Ordinal))
                {
                    spans.Add(new RedactionSpan(excerpt.Length - k, excerpt.Length, RedactionKind.Secret, Value: secret));
                    break;
                }
            }
        }

        PemBlock? pem = null;
        return RedactText(excerpt, 0, excerpt.Length, [], ref pem, spans);
    }

    /// <summary>Redacts the next line of a sequence: a private key that starts on one line is hidden on the following
    /// ones too.</summary>
    public string RedactLine(string line, IReadOnlyCollection<string>? knownSecrets = null)
    {
        var sb = new StringBuilder(line.Length);
        AppendLine(sb, line, 0, line.Length, ref _streamPem, Expand(knownSecrets));
        return sb.ToString();
    }

    /// <summary>Ends a run of consecutive lines.</summary>
    public void BreakSequence() => _streamPem = null;

    /// <summary>Redacts a self-contained text, which may have several lines; line endings are kept.</summary>
    public string Redact(string text, IReadOnlyCollection<string>? knownSecrets = null) =>
        RedactRange(text, 0, text.Length, knownSecrets);

    /// <summary>Redacts the part of <paramref name="text"/> that the user selected, detecting with the whole text so that
    /// a value selected without its key is still hidden.</summary>
    public string RedactRange(string text, int start, int length, IReadOnlyCollection<string>? knownSecrets = null)
    {
        Collect(text);
        PemBlock? pem = null;
        return RedactText(text, start, start + length, Expand(knownSecrets), ref pem);
    }

    /// <summary>Hides a whole value (a property with a sensitive name). Unchanged when secrets are not being hidden or
    /// the value is empty, a boolean or null.</summary>
    public string HideValue(string value)
    {
        if (!_hideSecrets || SecretDetector.IsHarmless(value))
        {
            return value;
        }

        _counts[(int)RedactionKind.Secret]++;
        return Placeholder("SECRET", value);
    }

    /// <summary>The secret values detected in <paramref name="text"/>, to hide elsewhere too.</summary>
    public IReadOnlyList<string> FindSecretValues(string text)
    {
        var values = new List<string>();
        if (!_hideSecrets)
        {
            return values;
        }

        var spans = new List<RedactionSpan>();
        foreach (var line in text.Split('\n').Select(l => l.TrimEnd('\r')))
        {
            spans.Clear();
            try
            {
                SecretDetector.Find(line, spans, []);
            }
            catch (RegexMatchTimeoutException)
            {
                // The line itself is hidden when it is redacted.
                continue;
            }

            foreach (var span in spans)
            {
                // A hidden list or object: its values are secret wherever they are.
                if (line[span.Start] is '[' or '{')
                {
                    AddLeaves(line[span.Start..span.End], values);
                }
                else
                {
                    values.Add(line[span.Start..span.End]);
                }
            }
        }

        return values;
    }

    /// <summary>The values of an event that are secret, wherever else in the event (or its raw line) they appear.</summary>
    public IReadOnlyList<string> SecretsOf(StructuredLogEvent structured)
    {
        if (_eventSecrets.TryGetValue(structured, out var cached))
        {
            return cached;
        }

        var secrets = new List<string>();
        if (!_hideSecrets)
        {
            return secrets;
        }

        foreach (var (name, value) in structured.Properties)
        {
            if (SensitiveNames.IsSensitive(name))
            {
                AddLeaves(value, secrets);
            }
            else
            {
                secrets.AddRange(FindSecretValues(value));
            }
        }

        secrets.AddRange(FindSecretValues(structured.RenderedMessage));
        if (structured.Exception is { } exception)
        {
            secrets.AddRange(FindSecretValues(exception));
        }

        _eventSecrets[structured] = secrets;
        return secrets;
    }

    /// <summary>Redacts one field of an event: everything when its name is sensitive.</summary>
    public string RedactField(string name, string value, StructuredLogEvent structured) =>
        _hideSecrets && SensitiveNames.IsSensitive(name) ? HideValue(value) : Redact(value, SecretsOf(structured));

    /// <summary>A copy of the event with its values redacted, so that whatever serialises it stays well formed.</summary>
    public StructuredLogEvent RedactEvent(StructuredLogEvent structured)
    {
        var secrets = Expand(SecretsOf(structured));
        var properties = new Dictionary<string, string>();
        foreach (var (name, value) in structured.Properties)
        {
            var redactedName = RedactWith(name, secrets);
            var key = redactedName;
            for (var i = 2; properties.ContainsKey(key); i++)
            {
                key = $"{redactedName} ({i})";
            }

            properties[key] = _hideSecrets && SensitiveNames.IsSensitive(name) ? HideValue(value) : RedactWith(value, secrets);
        }

        // Continuation lines of this entry follow it, so a private key it opens stays open for them.
        PemBlock? pem = null;
        var message = RedactText(structured.RenderedMessage, 0, structured.RenderedMessage.Length, secrets, ref pem);
        var exception = structured.Exception;
        if (exception is not null)
        {
            PemBlock? exceptionPem = null;
            exception = RedactText(exception, 0, exception.Length, secrets, ref exceptionPem);
            pem ??= exceptionPem;
        }

        _streamPem = pem;
        return structured with
        {
            Level = structured.Level is null ? null : RedactWith(structured.Level, secrets),
            MessageTemplate = structured.MessageTemplate is null ? null : RedactWith(structured.MessageTemplate, secrets),
            RenderedMessage = message,
            Exception = exception,
            Properties = properties,
        };
    }

    private string RedactWith(string text, IReadOnlyList<string> secrets)
    {
        PemBlock? pem = null;
        return RedactText(text, 0, text.Length, secrets, ref pem);
    }

    /// <param name="known">Ranges of <paramref name="text"/> to hide besides what is detected in it.</param>
    private string RedactText(
        string text, int from, int to, IReadOnlyList<string> secrets, ref PemBlock? pem, IReadOnlyList<RedactionSpan>? known = null)
    {
        var sb = new StringBuilder(Math.Max(0, to - from));
        var lineStart = 0;
        while (lineStart <= text.Length)
        {
            var newline = text.IndexOf('\n', lineStart);
            var next = newline < 0 ? text.Length + 1 : newline + 1;
            var lineEnd = newline < 0 ? text.Length : newline;
            if (lineEnd > lineStart && text[lineEnd - 1] == '\r')
            {
                lineEnd--;
            }

            // Lines before the selection are still analysed: they can open a private key.
            var line = text[lineStart..lineEnd];
            var lineFrom = Math.Clamp(from - lineStart, 0, line.Length);
            var lineTo = Math.Clamp(to - lineStart, 0, line.Length);
            var lineKnown = known?
                .Where(s => s.Start < lineStart + line.Length && s.End > lineStart)
                .Select(s => s with { Start = Math.Max(0, s.Start - lineStart), End = Math.Min(line.Length, s.End - lineStart) })
                .ToList();
            AppendLine(sb, line, lineFrom, lineTo, ref pem, secrets, lineKnown);

            var endingFrom = Math.Max(from, lineEnd);
            var endingTo = Math.Min(to, Math.Min(next, text.Length));
            if (endingTo > endingFrom)
            {
                sb.Append(text, endingFrom, endingTo - endingFrom);
            }

            if (next >= to)
            {
                break;
            }

            lineStart = next;
        }

        return sb.ToString();
    }

    /// <summary>Appends <c>line[from..to]</c> with everything that overlaps it replaced by placeholders.</summary>
    private void AppendLine(
        StringBuilder sb, string line, int from, int to, ref PemBlock? pem, IReadOnlyList<string> secrets,
        List<RedactionSpan>? known = null)
    {
        List<RedactionSpan> spans;
        try
        {
            spans = Analyze(line, ref pem, secrets);
            if (known is { Count: > 0 })
            {
                spans = Merge([.. spans, .. known]);
            }
        }
        catch (RegexMatchTimeoutException)
        {
            if (to <= from)
            {
                return;
            }

            if (++_hiddenLines > MaxHiddenLines)
            {
                throw new RedactionException("A redaction rule takes too long to run.");
            }

            sb.Append(HiddenLine);
            return;
        }

        var position = from;
        foreach (var span in spans)
        {
            if (span.End <= from || span.Start >= to)
            {
                continue;
            }

            if (span.Start > position)
            {
                sb.Append(line, position, span.Start - position);
            }

            sb.Append(PlaceholderFor(line, span));
            position = Math.Min(to, span.End);
        }

        if (to > position)
        {
            sb.Append(line, position, to - position);
        }
    }

    private string PlaceholderFor(string line, RedactionSpan span)
    {
        if (span.Block is { } block)
        {
            if (block.Placeholder is null)
            {
                _counts[(int)RedactionKind.Secret]++;
                block.Placeholder = Placeholder("SECRET", $"\0pem{_counters.GetValueOrDefault("SECRET")}");
            }

            return block.Placeholder;
        }

        _counts[(int)span.Kind]++;
        var value = span.Value ?? line[span.Start..span.End];
        return span.Kind switch
        {
            RedactionKind.Secret => Placeholder("SECRET", value),
            RedactionKind.Email => Placeholder("EMAIL", value.ToLowerInvariant()),
            RedactionKind.IpAddress => Placeholder("IP", value),
            _ => Placeholder(span.Name!, value),
        };
    }

    private string Placeholder(string prefix, string value)
    {
        if (!_placeholders.TryGetValue((prefix, value), out var placeholder))
        {
            var number = _counters.GetValueOrDefault(prefix) + 1;
            _counters[prefix] = number;
            _placeholders[(prefix, value)] = placeholder = $"[{prefix}-{number}]";
        }

        return placeholder;
    }

    /// <summary>Runs every detector on the original line and merges what overlaps, sorted by position.</summary>
    private List<RedactionSpan> Analyze(string line, ref PemBlock? pem, IReadOnlyList<string> knownSecrets)
    {
        var spans = new List<RedactionSpan>();
        if (_hideSecrets && FindPrivateKey(line, spans, ref pem))
        {
            return spans;
        }

        var userInfo = new List<RedactionSpan>();
        if (_hideSecrets)
        {
            SecretDetector.Find(line, spans, userInfo);
            FindRepeats(line, spans, knownSecrets);
            _shared.Find(line, spans);
        }

        if (_hideEmails)
        {
            AddressDetector.FindEmails(line, spans, userInfo);
        }

        if (_hideIpAddresses)
        {
            AddressDetector.FindIpAddresses(line, spans);
        }

        foreach (var (name, regex, hasValueGroup) in _rules)
        {
            foreach (Match match in regex.Matches(line))
            {
                Group group = hasValueGroup && match.Groups[RedactionRule.ValueGroup].Success ? match.Groups[RedactionRule.ValueGroup] : match;
                if (group.Length > 0)
                {
                    spans.Add(new RedactionSpan(group.Index, group.Index + group.Length, RedactionKind.Custom, name));
                }
            }
        }

        return Merge(spans);
    }

    private static List<RedactionSpan> Merge(List<RedactionSpan> spans)
    {
        if (spans.Count < 2)
        {
            return spans;
        }

        spans.Sort((a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : a.Kind.CompareTo(b.Kind));
        var merged = new List<RedactionSpan> { spans[0] };
        foreach (var span in spans.Skip(1))
        {
            var last = merged[^1];
            if (span.Start >= last.End)
            {
                merged.Add(span);
                continue;
            }

            var strongest = span.Kind < last.Kind ? span : last;
            merged[^1] = strongest with
            {
                Start = last.Start,
                End = Math.Max(last.End, span.End),
                Block = last.Block ?? span.Block,
                Value = last.Value ?? span.Value,
            };
        }

        return merged;
    }

    /// <summary>Hides every other occurrence, in this line, of a value already known to be secret.</summary>
    private static void FindRepeats(string line, List<RedactionSpan> spans, IReadOnlyList<string> knownSecrets)
    {
        if (spans.Count == 0 && knownSecrets.Count == 0)
        {
            return;
        }

        var index = new SecretIndex();
        HashSet<string>? shortValues = null;
        foreach (var value in spans.Select(s => line[s.Start..s.End]).Concat(knownSecrets))
        {
            if (value.Length >= MinRepeatedSecretLength)
            {
                index.Add(value);
            }
            else if (value.Length >= 2)
            {
                (shortValues ??= new(StringComparer.Ordinal)).Add(value);
            }
        }

        index.Find(line, spans);

        // Very short values would shred the line; they are only hidden where they stand alone.
        if (shortValues is null)
        {
            return;
        }

        var lookup = shortValues.GetAlternateLookup<ReadOnlySpan<char>>();
        for (var start = 0; start < line.Length; start++)
        {
            if (!char.IsLetterOrDigit(line[start]))
            {
                continue;
            }

            var end = start;
            while (end < line.Length && char.IsLetterOrDigit(line[end]))
            {
                end++;
            }

            if (lookup.Contains(line.AsSpan(start, end - start)))
            {
                spans.Add(new RedactionSpan(start, end, RedactionKind.Secret));
            }

            start = end;
        }
    }

    /// <summary>Handles PEM private keys. Returns true when the whole line was dealt with as part of a key's body.</summary>
    private static bool FindPrivateKey(string line, List<RedactionSpan> spans, ref PemBlock? pem)
    {
        var searchFrom = 0;
        if (pem is not null)
        {
            var end = PemEnd().Match(line);
            if (end.Success)
            {
                if (end.Index > 0 && !string.IsNullOrWhiteSpace(line[..end.Index]))
                {
                    spans.Add(new RedactionSpan(0, end.Index, RedactionKind.Secret, Block: pem));
                }

                searchFrom = end.Index + end.Length;
                pem = null;
            }
            else if (FindPemBody(line) is { } bodyStart)
            {
                if (bodyStart < line.Length)
                {
                    spans.Add(new RedactionSpan(bodyStart, line.Length, RedactionKind.Secret, Block: pem));
                }

                return true;
            }
            else
            {
                // The END line was filtered out: stop at the first line that can't belong to the key.
                pem = null;
            }
        }

        for (var begin = PemBegin().Match(line, searchFrom); begin.Success; begin = PemBegin().Match(line, searchFrom))
        {
            var bodyStart = begin.Index + begin.Length;
            var end = PemEnd().Match(line, bodyStart);
            var bodyEnd = end.Success ? end.Index : line.Length;
            var block = new PemBlock();
            if (bodyEnd > bodyStart && !string.IsNullOrWhiteSpace(line[bodyStart..bodyEnd]))
            {
                spans.Add(new RedactionSpan(bodyStart, bodyEnd, RedactionKind.Secret, Block: block));
            }

            if (!end.Success)
            {
                pem = block;
                break;
            }

            searchFrom = end.Index + end.Length;
        }

        // A key copied or excerpted from its middle, without the BEGIN line.
        if (pem is null && searchFrom == 0 && spans.Count == 0 && IsKeyLine(line.AsSpan().Trim()))
        {
            pem = new PemBlock();
            spans.Add(new RedactionSpan(0, line.Length, RedactionKind.Secret, Block: pem));
            return true;
        }

        return false;
    }

    /// <summary>A whole line of base64 as wide as PEM (64) or MIME (76) writes them. Mixed case tells it from a hex
    /// hash.</summary>
    private static bool IsKeyLine(ReadOnlySpan<char> line)
    {
        if (line.Length is not (64 or 76))
        {
            return false;
        }

        bool upper = false, lower = false;
        foreach (var c in line.TrimEnd('='))
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('+' or '/'))
            {
                return false;
            }

            upper |= char.IsAsciiLetterUpper(c);
            lower |= char.IsAsciiLetterLower(c);
        }

        return upper && lower;
    }

    /// <summary>Where the key material starts in a line inside a private key, or null when the line isn't part of one.</summary>
    private static int? FindPemBody(string line)
    {
        var trimmed = line.Trim();
        if (trimmed.Length == 0)
        {
            return line.Length;
        }

        if (PemHeader().IsMatch(trimmed) || PemBase64().IsMatch(trimmed))
        {
            return 0;
        }

        // Each line of the key written with a log prefix ("12:00:01 INFO MIIE…").
        var last = trimmed[(trimmed.LastIndexOfAny([' ', '\t']) + 1)..];
        return last.Length >= 40 && PemBase64().IsMatch(last) ? line.LastIndexOf(last, StringComparison.Ordinal) : null;
    }

    private static List<string> Expand(IReadOnlyCollection<string>? secrets)
    {
        var expanded = new List<string>();
        foreach (var secret in secrets ?? [])
        {
            foreach (var part in secret.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                expanded.Add(part);

                // The same value as it appears inside raw JSON.
                var escaped = part.Replace("\\", "\\\\").Replace("\"", "\\\"");
                if (escaped != part)
                {
                    expanded.Add(escaped);
                }
            }
        }

        return [.. expanded.Distinct(StringComparer.Ordinal)];
    }

    /// <summary>The value itself and, when it is a JSON object or array, every value inside it.</summary>
    private static void AddLeaves(string value, List<string> secrets)
    {
        if (SecretDetector.IsHarmless(value))
        {
            return;
        }

        secrets.Add(value);
        var trimmed = value.TrimStart();
        if (trimmed.Length == 0 || trimmed[0] is not ('{' or '['))
        {
            return;
        }

        try
        {
            using var document = JsonDocument.Parse(value);
            Walk(document.RootElement);
        }
        catch (JsonException)
        {
            // Not JSON after all; the whole value is already listed.
        }

        void Walk(JsonElement element)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var property in element.EnumerateObject())
                    {
                        Walk(property.Value);
                    }

                    break;
                case JsonValueKind.Array:
                    foreach (var item in element.EnumerateArray())
                    {
                        Walk(item);
                    }

                    break;
                case JsonValueKind.String or JsonValueKind.Number:
                    var leaf = element.ToString();
                    if (!SecretDetector.IsHarmless(leaf))
                    {
                        secrets.Add(leaf);
                    }

                    break;
            }
        }
    }

    /// <summary>A rule name as a placeholder prefix that is also valid in file names.</summary>
    private static string PlaceholderName(string? name)
    {
        var cleaned = new string([.. (name ?? string.Empty).Trim().Select(c => char.IsLetterOrDigit(c) ? char.ToUpperInvariant(c) : '_').Take(32)]).Trim('_');
        return cleaned.Length == 0 ? "CUSTOM" : cleaned;
    }

    [GeneratedRegex(@"-----BEGIN [A-Z0-9 ]{0,40}PRIVATE KEY[A-Z ]{0,10}-----", RegexOptions.None, 2000)]
    private static partial Regex PemBegin();

    [GeneratedRegex(@"-----END [A-Z0-9 ]{0,40}PRIVATE KEY[A-Z ]{0,10}-----", RegexOptions.None, 2000)]
    private static partial Regex PemEnd();

    [GeneratedRegex(@"^(?:Proc-Type|DEK-Info|Comment|Version|Charset):", RegexOptions.None, 2000)]
    private static partial Regex PemHeader();

    [GeneratedRegex(@"^[A-Za-z0-9+/=]+$", RegexOptions.None, 2000)]
    private static partial Regex PemBase64();
}
