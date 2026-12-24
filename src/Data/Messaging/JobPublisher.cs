using RabbitMQ.Client;

namespace Data.Messaging;

/// <summary>Publishes one persistent message per job and waits for the broker to confirm it.</summary>
public sealed class JobPublisher(IConnectionFactory factory) : IAsyncDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly SemaphoreSlim _lock = new(1, 1); // a channel must not be shared by parallel publishers
    private IConnection? _connection;
    private IChannel? _channel;

    /// <summary>
    /// Throws if a message cannot be routed to the queue or is not confirmed in time. A broker that
    /// is low on memory or disk blocks its publishers, and would otherwise block the caller too.
    /// </summary>
    public async Task PublishAsync(IEnumerable<Guid> jobIds, CancellationToken ct = default)
    {
        foreach (var jobId in jobIds)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(Timeout);
            await PublishAsync(jobId, timeout.Token);
        }
    }

    private async Task PublishAsync(Guid jobId, CancellationToken ct)
    {
        using var activity = Telemetry.StartJob(jobId);
        await _lock.WaitAsync(ct);
        try
        {
            var channel = await GetChannelAsync(ct);
            var properties = new BasicProperties { MessageId = jobId.ToString(), Persistent = true };
            await channel.BasicPublishAsync(
                JobTopology.Exchange, JobTopology.Queue, mandatory: true, properties, ReadOnlyMemory<byte>.Empty, ct);
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task<IChannel> GetChannelAsync(CancellationToken ct)
    {
        if (_channel is { IsOpen: true })
        {
            return _channel;
        }

        await CloseAsync();
        _connection = await factory.CreateConnectionAsync(ct);
        var channel = await _connection.CreateChannelAsync(new CreateChannelOptions(
            publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true), ct);
        await JobTopology.DeclareAsync(channel, ct);
        return _channel = channel;
    }

    private async Task CloseAsync()
    {
        if (_channel is not null)
        {
            await _channel.DisposeAsync();
            _channel = null;
        }

        if (_connection is not null)
        {
            await _connection.DisposeAsync();
            _connection = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await CloseAsync();
        _lock.Dispose();
    }
}
