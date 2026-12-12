using System.Net;
using System.Net.Sockets;

namespace CFactory.Host.Tests;

/// <summary>A loopback TCP listener on a free port that reads each request and then hangs or closes without answering.</summary>
public sealed class SilentServer : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly List<TcpClient> _held = [];
    private readonly bool _close;

    public SilentServer(bool close)
    {
        _close = close;
        _listener.Start();
        _ = AcceptAsync();
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync();
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await client.GetStream().ReadAtLeastAsync(new byte[4096], 1, throwOnEndOfStream: false);
                    }
                    catch (Exception ex) when (ex is IOException or ObjectDisposedException)
                    {
                        // The client went away first.
                    }
                    if (_close) client.Dispose();
                    else lock (_held) _held.Add(client);
                });
            }
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            // The listener was stopped.
        }
    }

    public void Dispose()
    {
        _listener.Stop();
        lock (_held)
            foreach (var client in _held) client.Dispose();
    }
}

public class FactoryClientTests
{
    private static readonly TimeSpan ShortTimeout = TimeSpan.FromSeconds(1);

    [Fact]
    public async Task Refused_connection_is_not_running_and_not_healthy()
    {
        using var reserved = TestPorts.ReserveRefused(out var port);
        // A competing listener must not be able to invalidate the refusal fixture.
        using var contender = new TcpListener(IPAddress.Loopback, port);
        Assert.Throws<SocketException>(() => contender.Start());
        using var client = new FactoryClient(port);
        await Assert.ThrowsAsync<FactoryNotRunningException>(() => client.ListRunsAsync());
        Assert.False(await client.IsHealthyAsync());
    }

    [Fact]
    public async Task Timeout_throws_timeout_exception_with_whole_seconds()
    {
        using var server = new SilentServer(close: false);
        using var client = new FactoryClient(server.Port, ShortTimeout);
        var ex = await Assert.ThrowsAsync<FactoryTimeoutException>(() => client.ListRunsAsync());
        Assert.Equal("The factory did not answer within 1 seconds. It may still be working: check with cfactory status.", ex.Message);
    }

    [Fact]
    public async Task Closed_connection_throws_lost_connection()
    {
        using var server = new SilentServer(close: true);
        // This test checks a dropped connection, not the timeout. Allow the loopback
        // server time to accept and close the request even under a loaded test run.
        using var client = new FactoryClient(server.Port, TimeSpan.FromSeconds(30));
        var ex = await Assert.ThrowsAsync<FactoryConnectionLostException>(() => client.ListRunsAsync());
        Assert.StartsWith("Lost the connection to the factory:", ex.Message);
        Assert.IsAssignableFrom<FactoryApiException>(ex);
    }

    [Fact]
    public async Task Health_probe_is_false_for_timeout_and_closed_connection()
    {
        using var silent = new SilentServer(close: false);
        using var closing = new SilentServer(close: true);
        using var slow = new FactoryClient(silent.Port, ShortTimeout);
        using var dropped = new FactoryClient(closing.Port, ShortTimeout);
        Assert.False(await slow.IsHealthyAsync());
        Assert.False(await dropped.IsHealthyAsync());
    }

    [Fact]
    public async Task Caller_cancel_propagates_as_cancellation()
    {
        using var server = new SilentServer(close: false);
        using var client = new FactoryClient(server.Port, TimeSpan.FromSeconds(30));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.ListRunsAsync(cts.Token));
    }
}
