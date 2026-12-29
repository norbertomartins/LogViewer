using LogViewer.Core.Diagnostics;
using LogViewer.Core.Tests.TestUtilities;

namespace LogViewer.Core.Tests.Diagnostics;

public sealed class ErrorLogTests
{
    [Fact]
    public void Write_AppendsTimestampVersionSourceAndTheFullException_CreatingTheFolder()
    {
        using var fixture = new TempFileFixture();
        var log = new ErrorLog(Path.Combine(Path.GetDirectoryName(fixture.FilePath)!, "logs", "errors.log"), "1.2.3");

        log.Write("Dispatcher", new InvalidOperationException("outer", new FormatException("inner")));
        log.Write("MCP start", "port in use");

        var text = File.ReadAllText(log.Path);
        Assert.Contains($"{DateTime.Now.Year}-", text);
        Assert.Contains("[1.2.3] Dispatcher", text);
        Assert.Contains("InvalidOperationException: outer", text);
        Assert.Contains("FormatException: inner", text);
        Assert.Contains("MCP start", text);
    }

    [Fact]
    public void Write_RotatesToASingleOldFileAtTheSizeCap()
    {
        using var fixture = new TempFileFixture("errors.log");
        var log = new ErrorLog(fixture.FilePath, "1", maxBytes: 300);

        for (var i = 0; i < 3; i++)
        {
            log.Write("s", $"entry{i} " + new string('x', 200));
        }

        Assert.Contains("entry2", File.ReadAllText(log.Path));
        Assert.DoesNotContain("entry1", File.ReadAllText(log.Path));
        Assert.Contains("entry1", File.ReadAllText(log.Path + ".old"));
        Assert.Equal(2, Directory.GetFiles(Path.GetDirectoryName(log.Path)!).Length);
    }

    [Fact]
    public void Write_DoesNotThrow_WhenTheFileCannotBeWritten()
    {
        using var fixture = new TempFileFixture();
        fixture.WriteAllText("a file where the folder should be");

        new ErrorLog(Path.Combine(fixture.FilePath, "errors.log"), "1").Write("s", new InvalidOperationException());
    }

    [Fact]
    public void Write_FromManyThreads_KeepsEveryEntry()
    {
        using var fixture = new TempFileFixture("errors.log");
        var log = new ErrorLog(fixture.FilePath, "1");

        Parallel.For(0, 100, i => log.Write("s", $"entry-{i};"));

        var text = File.ReadAllText(log.Path);
        Assert.All(Enumerable.Range(0, 100), i => Assert.Contains($"entry-{i};", text));
    }
}
