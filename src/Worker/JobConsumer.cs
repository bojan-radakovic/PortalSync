using Data.Messaging;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Worker;

/// <summary>Reads messages from the queue and hands them to <see cref="JobProcessor"/>.</summary>
public sealed class JobConsumer(
    IConnectionFactory factory, JobProcessor processor, IOptions<WorkerOptions> options, ILogger<JobConsumer> logger)
    : BackgroundService
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

    private readonly Lock _counters = new();
    private int _running;
    private int _handled;

    /// <summary>Messages handled so far, duplicates included.</summary>
    public int Handled => Volatile.Read(ref _handled);

    /// <summary>The most jobs that ran at the same time.</summary>
    public int PeakRunning { get; private set; }

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        await using var connection = await ConnectAsync(stopping);

        // The client handles one message at a time unless the channel says otherwise.
        var parallel = options.Value.MaxParallelJobs;
        await using var channel = await connection.CreateChannelAsync(new CreateChannelOptions(
            publisherConfirmationsEnabled: false,
            publisherConfirmationTrackingEnabled: false,
            consumerDispatchConcurrency: parallel), stopping);

        await JobTopology.DeclareAsync(channel, stopping);
        await channel.BasicQosAsync(prefetchSize: 0, prefetchCount: parallel, global: false, stopping);

        var consumer = new AsyncEventingBasicConsumer(channel);
        consumer.ReceivedAsync += (_, message) => HandleAsync(channel, message, stopping);
        var tag = await channel.BasicConsumeAsync(JobTopology.Queue, autoAck: false, consumer, stopping);
        logger.LogInformation("Waiting for jobs, up to {MaxParallelJobs} at a time", parallel);

        try
        {
            await Task.Delay(Timeout.Infinite, stopping);
        }
        catch (OperationCanceledException)
        {
            // Stop taking messages, then let running jobs store their state and answer.
            await channel.BasicCancelAsync(tag, cancellationToken: CancellationToken.None);
            for (var i = 0; i < 200 && Volatile.Read(ref _running) > 0; i++)
            {
                await Task.Delay(100, CancellationToken.None);
            }
        }
    }

    private async Task<IConnection> ConnectAsync(CancellationToken stopping)
    {
        while (true)
        {
            try
            {
                return await factory.CreateConnectionAsync(stopping);
            }
            catch (Exception e) when (!stopping.IsCancellationRequested)
            {
                logger.LogWarning("RabbitMQ is not available, trying again: {Error}", e.Message);
                await Task.Delay(RetryDelay, stopping);
            }
        }
    }

    private async Task HandleAsync(IChannel channel, BasicDeliverEventArgs message, CancellationToken stopping)
    {
        int running;
        lock (_counters)
        {
            running = ++_running;
            PeakRunning = Math.Max(PeakRunning, running);
        }

        try
        {
            var outcome = await GetOutcomeAsync(message, running, stopping);
            await AnswerAsync(channel, message.DeliveryTag, outcome);
        }
        catch (Exception e)
        {
            // The answer did not reach the broker. It delivers the message again, and the claim handles that.
            logger.LogWarning(e, "Could not answer message {MessageId}", message.BasicProperties.MessageId);
        }
        finally
        {
            lock (_counters)
            {
                _running--;
                _handled++;
            }
        }
    }

    private async Task<MessageOutcome> GetOutcomeAsync(BasicDeliverEventArgs message, int running, CancellationToken stopping)
    {
        if (!Guid.TryParse(message.BasicProperties.MessageId, out var jobId))
        {
            logger.LogError("Message without a job id, moved to the dead-letter queue");
            return MessageOutcome.DeadLetter;
        }

        try
        {
            logger.LogInformation("Received job {JobId}, {Running} running", jobId, running);
            return await processor.ProcessAsync(jobId, stopping);
        }
        catch (Exception e)
        {
            // Not a job failure: the database is down, for example. Wait, so the message does not spin.
            logger.LogError(e, "Could not process job {JobId}, message returned to the queue", jobId);
            if (!stopping.IsCancellationRequested)
            {
                await Task.Delay(RetryDelay, CancellationToken.None);
            }

            return MessageOutcome.Requeue;
        }
    }

    private static ValueTask AnswerAsync(IChannel channel, ulong tag, MessageOutcome outcome) => outcome switch
    {
        MessageOutcome.Ack => channel.BasicAckAsync(tag, multiple: false),
        MessageOutcome.DeadLetter => channel.BasicRejectAsync(tag, requeue: false),
        _ => channel.BasicNackAsync(tag, multiple: false, requeue: true)
    };
}
