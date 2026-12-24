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

    /// <summary>
    /// Connects again whenever the consumer is lost. The automatic recovery of the client is off,
    /// because it misses some cases, such as a deleted queue, and two mechanisms would collide.
    /// </summary>
    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        while (!stopping.IsCancellationRequested)
        {
            try
            {
                await ConsumeAsync(stopping);
            }
            catch (Exception) when (stopping.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                logger.LogWarning("RabbitMQ is not available, trying again: {Error}", e.Message);
                await Task.Delay(RetryDelay, stopping);
            }
        }
    }

    /// <summary>Handles messages until the worker stops. Throws when the consumer is lost.</summary>
    private async Task ConsumeAsync(CancellationToken stopping)
    {
        await using var connection = await factory.CreateConnectionAsync(stopping);

        // The client handles one message at a time unless the channel says otherwise.
        var parallel = options.Value.MaxParallelJobs;
        await using var channel = await connection.CreateChannelAsync(new CreateChannelOptions(
            publisherConfirmationsEnabled: false,
            publisherConfirmationTrackingEnabled: false,
            consumerDispatchConcurrency: parallel), stopping);

        var lost = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        channel.ChannelShutdownAsync += (_, reason) =>
        {
            lost.TrySetResult(reason.ReplyText);
            return Task.CompletedTask;
        };

        await JobTopology.DeclareAsync(channel, stopping);
        await channel.BasicQosAsync(prefetchSize: 0, prefetchCount: parallel, global: false, stopping);

        var consumer = new AsyncEventingBasicConsumer(channel);
        consumer.ReceivedAsync += (_, message) => HandleAsync(channel, message, stopping);
        consumer.UnregisteredAsync += (_, _) =>
        {
            lost.TrySetResult("the broker cancelled the consumer");
            return Task.CompletedTask;
        };
        var tag = await channel.BasicConsumeAsync(JobTopology.Queue, autoAck: false, consumer, stopping);
        logger.LogInformation("Waiting for jobs, up to {MaxParallelJobs} at a time", parallel);

        try
        {
            var reason = await lost.Task.WaitAsync(stopping);
            logger.LogWarning("The consumer was lost: {Reason}. Running jobs finish first", reason);

            // Otherwise a new consumer would add its jobs to the ones still running.
            while (Volatile.Read(ref _running) > 0)
            {
                await Task.Delay(100, stopping);
            }

            throw new InvalidOperationException($"The consumer was lost: {reason}");
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            // Stop taking messages, then let running jobs store their state and answer.
            try
            {
                await channel.BasicCancelAsync(tag, cancellationToken: CancellationToken.None);
            }
            catch (Exception e)
            {
                logger.LogWarning("The connection was lost while stopping: {Error}", e.Message);
            }

            for (var i = 0; i < 200 && Volatile.Read(ref _running) > 0; i++)
            {
                await Task.Delay(100, CancellationToken.None);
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

        logger.LogInformation("Received job {JobId}, {Running} running", jobId, running);

        // Try again here and not through the queue: the broker limits how often a message can return.
        for (var retried = message.Redelivered; ; retried = true)
        {
            try
            {
                var outcome = await processor.ProcessAsync(jobId, retried, stopping);
                if (outcome != MessageOutcome.Wait)
                {
                    return outcome;
                }

                logger.LogInformation("Job {JobId} is unfinished and still claimed, waiting", jobId);
            }
            catch (Exception e)
            {
                // Not a job failure: the database is down, for example.
                logger.LogError(e, "Could not process job {JobId}, trying again", jobId);
            }

            await Task.Delay(RetryDelay, stopping).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (stopping.IsCancellationRequested)
            {
                return MessageOutcome.Requeue;
            }
        }
    }

    private static ValueTask AnswerAsync(IChannel channel, ulong tag, MessageOutcome outcome) => outcome switch
    {
        MessageOutcome.Ack => channel.BasicAckAsync(tag, multiple: false),
        MessageOutcome.DeadLetter => channel.BasicRejectAsync(tag, requeue: false),
        _ => channel.BasicNackAsync(tag, multiple: false, requeue: true)
    };
}
