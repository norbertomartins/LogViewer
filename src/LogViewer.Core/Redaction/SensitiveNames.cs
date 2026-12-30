namespace LogViewer.Core.Redaction;

/// <summary>Decides whether a key or property name (snake, camel or kebab case, with any prefix) names a secret.</summary>
public static class SensitiveNames
{
    private static readonly string[] Suffixes =
    [
        "password", "passwd", "pwd", "passphrase", "secret", "secretkey", "apikey", "accesskey", "accesskeyid",
        "privatekey", "accountkey", "sharedaccesssignature", "token", "cookie", "sessionid", "credential",
        "credentials", "authorization", "amzsignature", "passwords", "secrets", "apikeys", "accesskeys", "privatekeys",
    ];

    // "Token" names that are not secrets (CancellationToken, PublicKeyToken in assembly names, paging cursors).
    private static readonly string[] HarmlessSuffixes =
    [
        "cancellationtoken", "continuationtoken", "pagetoken", "synctoken", "publickeytoken", "concurrencytoken",
    ];

    public static bool IsSensitive(string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        var segment = name.AsSpan(name.LastIndexOf('.') + 1);
        Span<char> buffer = segment.Length <= 128 ? stackalloc char[segment.Length] : new char[segment.Length];
        var length = 0;
        foreach (var c in segment)
        {
            if (char.IsLetterOrDigit(c))
            {
                buffer[length++] = char.ToLowerInvariant(c);
            }
        }

        var normalized = new string(buffer[..length]).TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9');
        if (normalized == "sig")
        {
            return true;
        }

        return Suffixes.Any(s => normalized.EndsWith(s, StringComparison.Ordinal))
            && !HarmlessSuffixes.Any(s => normalized.EndsWith(s, StringComparison.Ordinal));
    }
}
