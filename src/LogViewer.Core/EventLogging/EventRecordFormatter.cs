using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.Runtime.Versioning;
using System.Text;

namespace LogViewer.Core.EventLogging;

/// <summary>Formats an <see cref="EventRecord"/> into the single-line text shown in the tail view, shared
/// between live tailing (<see cref="WindowsEventLogSource"/>) and full-channel search (<see cref="EventLogSearchService"/>)
/// so both surfaces render events identically.</summary>
[SupportedOSPlatform("windows")]
internal static class EventRecordFormatter
{
    public static string? Format(EventRecord record)
    {
        try
        {
            var timestamp = record.TimeCreated?.ToString("yyyy-MM-dd HH:mm:ss") ?? "?";
            var level = LevelName(record);
            var provider = record.ProviderName ?? "Unknown";
            var message = SafeGet(record.FormatDescription);
            if (string.IsNullOrEmpty(message))
            {
                message = DescribeWithoutMessage(SafeValue<int?>(() => record.Id), SafeValue(() => record.Properties.Select(p => p.Value).ToList()));
            }

            return $"{timestamp} [{level}] {provider}: {message}";
        }
        catch (EventLogException)
        {
            return null;
        }
    }

    /// <summary>The level text shown for (and filtered on) a record.</summary>
    public static string LevelName(EventRecord record) =>
        LevelName(SafeGet(() => record.LevelDisplayName), SafeValue(() => record.Level));

    internal static string LevelName(string? displayName, byte? level) => !string.IsNullOrWhiteSpace(displayName)
        ? displayName
        : level switch
        {
            1 => "Critical",
            2 => "Error",
            3 => "Warning",
            null or 0 or 4 => "Information",
            5 => "Verbose",
            _ => level.Value.ToString(CultureInfo.InvariantCulture),
        };

    /// <summary>Stand-in for a missing description (typically a log from a machine whose provider's message DLL is
    /// not installed here): the event id and its raw property values, on one line.</summary>
    internal static string DescribeWithoutMessage(int? eventId, IReadOnlyList<object?>? values)
    {
        var text = new StringBuilder("(no description available)");
        if (eventId is { } id)
        {
            text.Append(" Event ID ").Append(id.ToString(CultureInfo.InvariantCulture));
        }

        if (values is { Count: > 0 })
        {
            text.Append(": ").AppendJoin(", ", values.Select(DescribeValue));
        }

        return text.ToString();
    }

    private static string DescribeValue(object? value)
    {
        const int MaxBytes = 16;
        var text = value switch
        {
            null => string.Empty,
            byte[] bytes when bytes.Length > MaxBytes => $"0x{Convert.ToHexString(bytes, 0, MaxBytes)}… ({bytes.Length} bytes)",
            byte[] bytes => "0x" + Convert.ToHexString(bytes),
            string[] strings => string.Join("; ", strings),
            _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty,
        };

        return text.ReplaceLineEndings(" ");
    }

    public static string? SafeGet(Func<string?> getter) => SafeValue(getter);

    private static T? SafeValue<T>(Func<T> getter)
    {
        try
        {
            return getter();
        }
        catch (Exception ex) when (ex is EventLogException or UnauthorizedAccessException or IOException or InvalidOperationException)
        {
            return default;
        }
    }
}
