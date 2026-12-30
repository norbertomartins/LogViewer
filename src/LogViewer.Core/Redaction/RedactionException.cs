namespace LogViewer.Core.Redaction;

/// <summary>Redaction could not be applied. Callers must not write or copy anything.</summary>
public class RedactionException(string message) : Exception(message);

/// <summary>An enabled custom rule can't be used, so nothing may be redacted with these settings.</summary>
public sealed class InvalidRedactionRuleException(string ruleName, string error)
    : RedactionException($"Invalid redaction rule \"{ruleName}\": {error}")
{
    public string RuleName { get; } = ruleName;
}
