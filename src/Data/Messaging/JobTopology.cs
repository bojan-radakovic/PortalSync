using RabbitMQ.Client;

namespace Data.Messaging;

/// <summary>Exchanges and queues, declared the same way by the Api and the worker.</summary>
public static class JobTopology
{
    public const string Exchange = "jobs";
    public const string Queue = "order-status-updates";
    public const string DeadLetterExchange = "jobs.dlx";
    public const string DeadLetterQueue = "order-status-updates.dlq";

    public static async Task DeclareAsync(IChannel channel, CancellationToken ct = default)
    {
        await channel.ExchangeDeclareAsync(DeadLetterExchange, ExchangeType.Direct, durable: true, cancellationToken: ct);
        await channel.QueueDeclareAsync(DeadLetterQueue, durable: true, exclusive: false, autoDelete: false,
            new Dictionary<string, object?> { ["x-queue-type"] = "quorum" }, cancellationToken: ct);
        await channel.QueueBindAsync(DeadLetterQueue, DeadLetterExchange, Queue, cancellationToken: ct);

        await channel.ExchangeDeclareAsync(Exchange, ExchangeType.Direct, durable: true, cancellationToken: ct);
        await channel.QueueDeclareAsync(Queue, durable: true, exclusive: false, autoDelete: false,
            new Dictionary<string, object?>
            {
                ["x-queue-type"] = "quorum",
                ["x-dead-letter-exchange"] = DeadLetterExchange
            }, cancellationToken: ct);
        await channel.QueueBindAsync(Queue, Exchange, Queue, cancellationToken: ct);
    }
}
