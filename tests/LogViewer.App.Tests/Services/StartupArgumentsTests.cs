using LogViewer.App.Services;

namespace LogViewer.App.Tests.Services;

public sealed class StartupArgumentsTests
{
    private const string Base = @"C:\work";

    [Fact]
    public void NoArguments_MeansNoPaths_AndSharedInstance()
    {
        var result = StartupArguments.Parse([], Base);

        Assert.False(result.NewInstance);
        Assert.Empty(result.Paths);
    }

    [Fact]
    public void RelativePaths_AreMadeAbsolute_AgainstTheBaseDirectory()
    {
        var result = StartupArguments.Parse(["a.log", @"sub\b.log", @"..\c.log", @"D:\d.log"], Base);

        Assert.Equal([@"C:\work\a.log", @"C:\work\sub\b.log", @"C:\c.log", @"D:\d.log"], result.Paths);
    }

    [Fact]
    public void BlankEntries_AndExactDuplicates_AreIgnored()
    {
        var result = StartupArguments.Parse(["a.log", "", "   ", @"C:\work\a.log"], Base);

        Assert.Equal([@"C:\work\a.log"], result.Paths);
    }

    [Fact]
    public void NewInstanceOption_IsRecognised_AndOtherOptionsAreIgnored()
    {
        var result = StartupArguments.Parse(["--unknown", "--New-Instance", "a.log"], Base);

        Assert.True(result.NewInstance);
        Assert.Equal([@"C:\work\a.log"], result.Paths);
    }

    [Fact]
    public void DoubleDash_EndsOptions()
    {
        var result = StartupArguments.Parse(["--", "--new-instance"], Base);

        Assert.False(result.NewInstance);
        Assert.Equal([@"C:\work\--new-instance"], result.Paths);
    }

    [Fact]
    public void InvalidPaths_DoNotThrow()
    {
        var result = StartupArguments.Parse(["bad\0path", "a|b?.log", new string('x', 40000)], Base);

        Assert.Equal(3, result.Paths.Count);
    }
}
