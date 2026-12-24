using System.Net;
using System.Net.Sockets;

namespace Integration.Tests;

/// <summary>Sits between a client and RabbitMQ, so a test can block or cut the connection.</summary>
public sealed class BrokerProxy : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly Uri _broker;
    private readonly List<TcpClient> _open = [];
    private volatile TaskCompletionSource _gate = new();

    public BrokerProxy(string brokerUri)
    {
        _broker = new Uri(brokerUri);
        _gate.SetResult();
        _listener.Start();
        Uri = new UriBuilder(_broker) { Host = "127.0.0.1", Port = ((IPEndPoint)_listener.LocalEndpoint).Port }.ToString();
        _ = AcceptAsync();
    }

    public string Uri { get; }

    /// <summary>Stops reading from the client. A broker that is low on memory or disk does the same.</summary>
    public void Block() => _gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Unblock() => _gate.TrySetResult();

    public void CutConnections()
    {
        lock (_open)
        {
            _open.ForEach(client => client.Dispose());
            _open.Clear();
        }
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync();
                var server = new TcpClient();
                await server.ConnectAsync(_broker.Host, _broker.Port > 0 ? _broker.Port : 5672);
                lock (_open)
                {
                    _open.AddRange([client, server]);
                }

                _ = CopyAsync(client, server, waitAtGate: true);
                _ = CopyAsync(server, client, waitAtGate: false);
            }
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException)
        {
            // The test is over.
        }
    }

    private async Task CopyAsync(TcpClient from, TcpClient to, bool waitAtGate)
    {
        using (from)
        using (to)
        {
            try
            {
                var buffer = new byte[16 * 1024];
                while (await from.GetStream().ReadAsync(buffer) is > 0 and var read)
                {
                    if (waitAtGate)
                    {
                        await _gate.Task;
                    }

                    await to.GetStream().WriteAsync(buffer.AsMemory(0, read));
                }
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
            {
                // The connection was cut.
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        Unblock();
        _listener.Dispose();
        CutConnections();
        return ValueTask.CompletedTask;
    }
}
