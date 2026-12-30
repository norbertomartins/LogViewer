using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Pipes;
using LogViewer.App.Services;

namespace LogViewer.App.Tests.Services;

public sealed class SingleInstanceServiceTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
    private readonly string _name = "LogViewer.Test." + Guid.NewGuid().ToString("N");

    private SingleInstanceService Create(TimeSpan? budget = null) =>
        new(_name, budget ?? Wait, readTimeout: TimeSpan.FromMilliseconds(300));

    [Fact]
    public void SecondInstance_HandsItsPathsToTheFirst()
    {
        using var first = Create();
        using var second = Create();
        using var received = new BlockingCollection<IReadOnlyList<string>>();

        Assert.Equal(SingleInstanceResult.FirstInstance, first.Negotiate([]));
        first.Attach(received.Add);

        Assert.Equal(SingleInstanceResult.HandedOver, second.Negotiate([@"C:\a.log", @"C:\ção.log"]));
        Assert.True(received.TryTake(out var paths, Wait));
        Assert.Equal([@"C:\a.log", @"C:\ção.log"], paths);
    }

    [Fact]
    public async Task ManyConcurrentClients_AreAllDelivered()
    {
        using var first = Create();
        var received = new ConcurrentBag<string>();
        first.Negotiate([]);
        first.Attach(paths => received.Add(paths[0]));
        var expected = Enumerable.Range(0, 25).Select(i => $"file{i:00}").ToArray();

        var results = await Task.WhenAll(expected.Select(path => Task.Factory.StartNew(
            () =>
            {
                using var client = Create();
                return client.Negotiate([path]);
            },
            TaskCreationOptions.LongRunning)));

        Assert.All(results, result => Assert.Equal(SingleInstanceResult.HandedOver, result));
        Assert.Equal(expected, received.Distinct().Order());
    }

    [Fact]
    public void RequestsBeforeAHandlerIsAttached_AreDeliveredLater_InOrder()
    {
        using var first = Create();
        using var second = Create();
        first.Negotiate([]);

        Assert.Equal(SingleInstanceResult.HandedOver, second.Negotiate(["one"]));
        Assert.Equal(SingleInstanceResult.HandedOver, second.Negotiate(["two"]));
        var received = new List<string>();
        first.Attach(paths => received.AddRange(paths));

        Assert.Equal(["one", "two"], received);
    }

    [Fact]
    public async Task MalformedAndStalledClients_DoNotStopTheListener()
    {
        using var first = Create();
        using var received = new BlockingCollection<IReadOnlyList<string>>();
        first.Negotiate([]);
        first.Attach(received.Add);

        var tooLong = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(tooLong, int.MaxValue);
        byte[] notJson = [3, 0, 0, 0, (byte)'x', (byte)'y', (byte)'z'];
        foreach (var bytes in new[] { tooLong, notJson, [] })
        {
            await using var bad = await ConnectAsync();
            await bad.WriteAsync(bytes);
        }

        await using var stalled = await ConnectAsync();
        using var second = Create();

        Assert.Equal(SingleInstanceResult.HandedOver, second.Negotiate(["good"]));
        Assert.True(received.TryTake(out var paths, Wait));
        Assert.Equal(["good"], paths);
        Assert.Empty(received);
    }

    [Fact]
    public void AfterDispose_ANewInstanceCanBecomeFirst()
    {
        var first = Create();
        first.Negotiate([]);
        first.Dispose();

        using var next = Create();

        Assert.Equal(SingleInstanceResult.FirstInstance, next.Negotiate([]));
    }

    [Fact]
    public void WithoutAListener_TimesOutAndRunsIndependently_WithoutKeepingTheName()
    {
        using var client = Create(TimeSpan.FromMilliseconds(500));
        using (new Mutex(false, $@"Local\{_name}"))
        {
            Assert.Equal(SingleInstanceResult.Independent, client.Negotiate(["a"]));
        }

        using var next = Create();
        Assert.Equal(SingleInstanceResult.FirstInstance, next.Negotiate([]));
    }

    private async Task<NamedPipeClientStream> ConnectAsync()
    {
        var pipe = new NamedPipeClientStream(".", _name, PipeDirection.InOut, PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
        await pipe.ConnectAsync((int)Wait.TotalMilliseconds);
        return pipe;
    }
}
