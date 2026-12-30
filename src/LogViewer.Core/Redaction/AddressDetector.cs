using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace LogViewer.Core.Redaction;

/// <summary>Finds email and IP addresses in one line. Loopback and unspecified addresses are left visible.</summary>
internal static class AddressDetector
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);

    private static readonly Regex Email = Create(@"[\p{L}\p{N}._%+\-]+@(?:[\p{L}\p{N}\-]+\.)+\p{L}{2,}");

    private static readonly Regex IpV4 = Create(@"[0-9]{1,3}(?:\.[0-9]{1,3}){3}");

    private static readonly Regex IpV6Candidate = Create(@"[0-9A-Fa-f]*:[0-9A-Fa-f:.]*:[0-9A-Fa-f.]*(?:%[\p{L}\p{N}_.\-]+)?");

    // "icon@2x.png" and "pkg@1.2.3.tgz" are file names.
    private static readonly Regex FileNameDomain = Create(@"^(?:[0-9]+x|[0-9]+(?:\.[0-9]+)+(?:-[A-Za-z0-9.]+)?)\.(?:png|jpe?g|gif|svg|webp|tgz|tar\.gz|gz|zip)$");

    private static Regex Create(string pattern) =>
        new(pattern, RegexOptions.NonBacktracking | RegexOptions.CultureInvariant, Timeout);

    public static void FindEmails(string line, List<RedactionSpan> spans, List<RedactionSpan> userInfo)
    {
        if (!line.Contains('@'))
        {
            return;
        }

        var next = 0;
        foreach (Match match in Email.Matches(line))
        {
            var start = match.Index;
            var end = start + match.Length;

            // In raw JSON "\nbob@x.com" the 'n' belongs to the escape, not to the address.
            if (start > 0 && line[start - 1] == '\\' && line[start] is 'n' or 'r' or 't')
            {
                start++;
            }

            // Both lists are in line order, so one pass over the URLs' user info is enough.
            while (next < userInfo.Count && userInfo[next].End <= start)
            {
                next++;
            }

            var isUserInfo = next < userInfo.Count && userInfo[next].Start < end;
            if (!isUserInfo && !FileNameDomain.IsMatch(match.Value[(match.Value.IndexOf('@') + 1)..]))
            {
                spans.Add(new RedactionSpan(start, end, RedactionKind.Email));
            }
        }
    }

    public static void FindIpAddresses(string line, List<RedactionSpan> spans)
    {
        if (line.Contains('.'))
        {
            foreach (Match match in IpV4.Matches(line))
            {
                if (IsIpV4(line, match.Index, match.Index + match.Length))
                {
                    spans.Add(new RedactionSpan(match.Index, match.Index + match.Length, RedactionKind.IpAddress));
                }
            }
        }

        var colon = line.IndexOf(':');
        if (colon < 0 || colon == line.LastIndexOf(':'))
        {
            return;
        }

        foreach (Match match in IpV6Candidate.Matches(line))
        {
            var start = match.Index;
            var end = start + match.Length;

            // Punctuation around the address: "addr:fe80::1", "from fe80::1: timeout".
            if (end - start > 1 && line[start] == ':' && line[start + 1] != ':')
            {
                start++;
            }

            while (end - start > 1 && (line[end - 1] == '.' || (line[end - 1] == ':' && line[end - 2] != ':')))
            {
                end--;
            }

            if ((start > 0 && IsWordChar(line[start - 1])) || (end < line.Length && IsWordChar(line[end]))
                || !IPAddress.TryParse(line.AsSpan(start, end - start), out var address)
                || address.AddressFamily != AddressFamily.InterNetworkV6
                || IsLocal(address))
            {
                continue;
            }

            spans.Add(new RedactionSpan(start, end, RedactionKind.IpAddress));
        }
    }

    private static bool IsIpV4(string line, int start, int end)
    {
        // Part of a longer dotted number (1.2.3.4.5) or a version ("v1.2.3.4", "Version=8.0.0.0").
        if (start > 0 && (char.IsAsciiDigit(line[start - 1]) || (line[start - 1] == '.' && start > 1 && char.IsAsciiDigit(line[start - 2]))))
        {
            return false;
        }

        if (end < line.Length && (char.IsAsciiDigit(line[end]) || (line[end] == '.' && end + 1 < line.Length && char.IsAsciiDigit(line[end + 1]))))
        {
            return false;
        }

        if (start > 0 && line[start - 1] is 'v' or 'V' && (start == 1 || !char.IsLetter(line[start - 2])))
        {
            return false;
        }

        var before = line.AsSpan(Math.Max(0, start - 10), Math.Min(10, start)).TrimEnd(" =:\"");
        // An object identifier ("OID 1.3.6.1") is not an address either.
        if (before.EndsWith("version", StringComparison.OrdinalIgnoreCase)
            || (before.EndsWith("oid", StringComparison.OrdinalIgnoreCase) && (before.Length == 3 || !char.IsLetter(before[^4]))))
        {
            return false;
        }

        foreach (var part in line.AsSpan(start, end - start).ToString().Split('.'))
        {
            if (int.Parse(part, System.Globalization.CultureInfo.InvariantCulture) > 255)
            {
                return false;
            }
        }

        return !IPAddress.TryParse(line.AsSpan(start, end - start), out var address) || !IsLocal(address);
    }

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';

    private static bool IsLocal(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        return IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.GetAddressBytes().All(b => b == 0);
    }
}
