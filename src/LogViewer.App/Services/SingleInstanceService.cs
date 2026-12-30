using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace LogViewer.App.Services;

/// <summary>What <see cref="SingleInstanceService.Negotiate"/> decided.</summary>
public enum SingleInstanceResult
{
    /// <summary>This process now listens for later launches.</summary>
    FirstInstance,

    /// <summary>A running instance took the paths; this process should exit.</summary>
    HandedOver,

    /// <summary>Neither worked within the time budget: start as an ordinary window that doesn't listen.</summary>
    Independent,
}

/// <summary>
/// One listening instance per user, session and elevation level. A named mutex (used only through
/// <c>createdNew</c>, never owned, so a killed process leaves nothing behind) says who is first; later launches send
/// their paths to it over a named pipe as a length-prefixed JSON string array and wait for a one-byte ack.
/// </summary>
public sealed class SingleInstanceService : IDisposable
{
    public const int MaxMessageBytes = 1024 * 1024;
    private const byte Ack = 1;
    private const PipeOptions Options = PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous;

    private readonly string _mutexName;
    private readonly string _pipeName;
    private readonly TimeSpan _budget;
    private readonly TimeSpan _readTimeout;
    private readonly Action<Exception>? _onError;
    private readonly CancellationTokenSource _stop = new();
    private readonly object _sync = new();
    private readonly Queue<IReadOnlyList<string>> _pending = new();
    private Action<IReadOnlyList<string>>? _handler;
    private Mutex? _mutex;
    private Task? _listener;

    public SingleInstanceService(
        string instanceName, TimeSpan? budget = null, TimeSpan? readTimeout = null, Action<Exception>? onError = null)
    {
        _mutexName = $@"Local\{instanceName}";
        _pipeName = instanceName;
        _budget = budget ?? TimeSpan.FromSeconds(5);
        _readTimeout = readTimeout ?? TimeSpan.FromSeconds(2);
        _onError = onError;
    }

    /// <summary>Includes elevation so an elevated instance (needed for ETW) and a normal one stay apart.</summary>
    public static string DefaultInstanceName()
    {
        using var identity = WindowsIdentity.GetCurrent();
        using var process = Process.GetCurrentProcess();
        var elevated = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        return $"LogViewer.{identity.User?.Value}.{process.SessionId}.{(elevated ? "elevated" : "normal")}";
    }

    /// <summary>Becomes the first instance or hands <paramref name="paths"/> to it, retrying while the first one is
    /// still starting or already exiting. Never throws.</summary>
    public SingleInstanceResult Negotiate(IReadOnlyList<string> paths)
    {
        var message = JsonSerializer.SerializeToUtf8Bytes(paths);
        var elapsed = Stopwatch.StartNew();
        do
        {
            if (TryBecomeFirst())
            {
                return SingleInstanceResult.FirstInstance;
            }

            // Task.Run: the caller is the UI thread, which this blocks.
            if (Task.Run(() => TrySendAsync(message, _budget - elapsed.Elapsed)).GetAwaiter().GetResult())
            {
                return SingleInstanceResult.HandedOver;
            }

            Thread.Sleep(50);
        }
        while (elapsed.Elapsed < _budget);

        return SingleInstanceResult.Independent;
    }

    /// <summary>Sets who receives forwarded paths, delivering any that arrived earlier. Called on a pool thread.</summary>
    public void Attach(Action<IReadOnlyList<string>> handler)
    {
        lock (_sync)
        {
            _handler = handler;
            while (_pending.TryDequeue(out var paths))
            {
                Deliver(paths);
            }
        }
    }

    public void StopListening()
    {
        if (_listener is null)
        {
            return;
        }

        lock (_sync)
        {
            _stop.Cancel(); // under the lock, so no request is accepted once this returns
        }

        _listener.Wait(TimeSpan.FromSeconds(1));
        _listener = null;
    }

    public void Dispose()
    {
        StopListening();
        _mutex?.Dispose();
        _mutex = null;
    }

    private bool TryBecomeFirst()
    {
        try
        {
            var mutex = new Mutex(initiallyOwned: false, _mutexName, out var createdNew);
            if (!createdNew)
            {
                // Keeping the handle would keep the name alive after its owner exits.
                mutex.Dispose();
                return false;
            }

            _mutex = mutex;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or WaitHandleCannotBeOpenedException)
        {
            return false;
        }

        // Created here rather than inside the task, so the pipe exists as soon as this returns.
        var server = TryCreateServer();
        _listener = Task.Run(() => ListenAsync(server, _stop.Token));
        return true;
    }

    private NamedPipeServerStream? TryCreateServer()
    {
        try
        {
            return new NamedPipeServerStream(
                _pipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, Options);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _onError?.Invoke(ex);
            return null;
        }
    }

    private async Task ListenAsync(NamedPipeServerStream? server, CancellationToken stop)
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                if (server is null)
                {
                    await Task.Delay(500, stop).ConfigureAwait(false);
                    server = TryCreateServer();
                    continue;
                }

                try
                {
                    await server.WaitForConnectionAsync(stop).ConfigureAwait(false);
                }
                catch (IOException)
                {
                    // The client gave up before it was accepted.
                    await server.DisposeAsync().ConfigureAwait(false);
                    server = TryCreateServer();
                    continue;
                }

                // The next instance exists before this client is served, so no client finds the pipe missing, and
                // each one is served on its own so a stalled client delays nobody.
                var connected = server;
                server = TryCreateServer();
                _ = ServeAsync(connected, stop);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            server?.Dispose();
        }
    }

    private async Task ServeAsync(NamedPipeServerStream pipe, CancellationToken stop)
    {
        await using (pipe.ConfigureAwait(false))
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
                timeout.CancelAfter(_readTimeout);

                var header = new byte[sizeof(int)];
                await pipe.ReadExactlyAsync(header, timeout.Token).ConfigureAwait(false);
                var length = BinaryPrimitives.ReadInt32LittleEndian(header);
                if (length is <= 0 or > MaxMessageBytes)
                {
                    return;
                }

                var body = new byte[length];
                await pipe.ReadExactlyAsync(body, timeout.Token).ConfigureAwait(false);
                var paths = JsonSerializer.Deserialize<string?[]>(body);
                if (paths is null)
                {
                    return;
                }

                lock (_sync)
                {
                    if (stop.IsCancellationRequested)
                    {
                        return; // no ack: the client keeps trying
                    }

                    var valid = paths.OfType<string>().ToArray();
                    if (_handler is null)
                    {
                        _pending.Enqueue(valid);
                    }
                    else
                    {
                        Deliver(valid);
                    }
                }

                // Taken, so say so even if the app starts closing right now.
                using var ackTimeout = new CancellationTokenSource(_readTimeout);
                await pipe.WriteAsync(new[] { Ack }, ackTimeout.Token).ConfigureAwait(false);

                // Closing the server end discards unread data, so wait for the client to close first.
                _ = await pipe.ReadAsync(header, timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or JsonException or OperationCanceledException)
            {
                // Malformed, stalled or vanished client: drop it.
            }
        }
    }

    private void Deliver(IReadOnlyList<string> paths)
    {
        try
        {
            _handler!(paths);
        }
        catch (Exception ex)
        {
            _onError?.Invoke(ex);
        }
    }

    private async Task<bool> TrySendAsync(byte[] message, TimeSpan remaining)
    {
        try
        {
            var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, Options);
            await using (pipe.ConfigureAwait(false))
            {
                await pipe.ConnectAsync(250).ConfigureAwait(false);

                // Lets the running instance take the foreground; only this (just launched) process can grant it.
                if (GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var serverProcessId))
                {
                    _ = AllowSetForegroundWindow(serverProcessId);
                }

                using var timeout = new CancellationTokenSource(
                    remaining > TimeSpan.FromMilliseconds(500) ? remaining : TimeSpan.FromMilliseconds(500));
                var header = new byte[sizeof(int)];
                BinaryPrimitives.WriteInt32LittleEndian(header, message.Length);
                await pipe.WriteAsync(header, timeout.Token).ConfigureAwait(false);
                await pipe.WriteAsync(message, timeout.Token).ConfigureAwait(false);

                var reply = new byte[1];
                return await pipe.ReadAsync(reply, timeout.Token).ConfigureAwait(false) == 1 && reply[0] == Ack;
            }
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            return false;
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint processId);
}
