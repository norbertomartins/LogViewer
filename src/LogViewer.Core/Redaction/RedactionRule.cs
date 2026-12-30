using System.Text.RegularExpressions;

namespace LogViewer.Core.Redaction;

/// <summary>A user-defined thing to hide. A regex with a named group <c>value</c> hides only that group, otherwise the
/// whole match is hidden.</summary>
public sealed class RedactionRule
{
    public const string ValueGroup = "value";

    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public string Name { get; set; } = string.Empty;

    public string Pattern { get; set; } = string.Empty;

    public bool IsRegex { get; set; }

    public bool IsCaseSensitive { get; set; }

    public bool IsEnabled { get; set; } = true;

    /// <summary>Why the rule can't be used, or null when it can.</summary>
    public static string? Validate(RedactionRule rule) => TryCreateRegex(rule, TimeSpan.FromSeconds(1), out _, out var error) ? null : error;

    internal static bool TryCreateRegex(RedactionRule rule, TimeSpan timeout, out Regex? regex, out string? error)
    {
        regex = null;
        error = null;
        if (string.IsNullOrEmpty(rule.Pattern))
        {
            error = "The pattern is empty.";
            return false;
        }

        var options = RegexOptions.CultureInvariant | (rule.IsCaseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase);
        try
        {
            regex = new Regex(rule.IsRegex ? rule.Pattern : Regex.Escape(rule.Pattern), options, timeout);
            return true;
        }
        catch (ArgumentException ex)
        {
            error = ex.Message;
            return false;
        }
    }
}
