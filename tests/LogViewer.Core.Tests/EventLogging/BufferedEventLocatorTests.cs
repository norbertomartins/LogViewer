using LogViewer.Core.EventLogging;

namespace LogViewer.Core.Tests.EventLogging;

public sealed class BufferedEventLocatorTests
{
    [Fact]
    public void ResultsAreMatchedByText_NotByNumber_AndIdenticalOnesFromTheNewest()
    {
        (long, string)[] buffer = [(1, "t1 a"), (2, "t2 same"), (3, "t2 same"), (4, "t3 long message here")];

        var found = BufferedEventLocator.Locate(
            buffer,
            [("t0 gone", false), ("t2 same", false), ("t2 same", false), ("t2 same", false), ("\u2026long message\u2026", true), ("t1 a", false)]);

        Assert.Equal([null, null, 2L, 3L, 4L, 1L], found);
    }
}
