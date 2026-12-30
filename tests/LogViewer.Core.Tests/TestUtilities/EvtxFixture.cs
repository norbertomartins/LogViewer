using System.Diagnostics.Eventing.Reader;
using System.IO;
using System.Runtime.Versioning;

namespace LogViewer.Core.Tests.TestUtilities;

/// <summary>Creates real <c>.evtx</c> files at test time by exporting the newest records of the Application channel.
/// Never commit one: it holds this machine's data. A failed export throws, so dependent tests fail visibly.</summary>
[SupportedOSPlatform("windows")]
public static class EvtxFixture
{
    public static string Export(string directory, int records = 40)
    {
        using var reader = new EventLogReader(
            new EventLogQuery("Application", PathType.LogName) { ReverseDirection = true });
        using var newest = reader.ReadEvent()
            ?? throw new InvalidOperationException("The Application event log is empty.");
        var last = newest.RecordId ?? throw new InvalidOperationException("Event without a record id.");

        var path = Path.Combine(directory, $"export-{Guid.NewGuid():N}.evtx");
        EventLogSession.GlobalSession.ExportLog(
            "Application",
            PathType.LogName,
            $"*[System[EventRecordID > {last - records} and EventRecordID <= {last}]]",
            path);
        return path;
    }
}
