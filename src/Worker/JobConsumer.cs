using Data;
using Data.Messaging;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Worker;

/// <summary>Reads messages from the queue and hands them to <see cref="JobProcessor"/>.</summary>
public sealed class JobConsumer(
    IConnectionFactory factory, JobProcessor processor, IServiceScopeFactory scopes, IOptions<WorkerOptions> options,
    ILogger<JobConsumer> logger)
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
                await WaitWhilePausedAsync(stopping);
                await ConsumeAsync(stopping);
            }
            catch (Exception) when (stopping.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                logger.LogWarning("Cannot take jobs from the queue, trying again: {Error}", e.Message);
                await Task.Delay(RetryDelay, stopping);
            }
        }
    }

    /// <summary>Without a consumer, the messages wait in the queue.</summary>
    private async Task WaitWhilePausedAsync(CancellationToken stopping)
    {
        for (var logged = false; ; logged = true)
        {
            await using (var scope = scopes.CreateAsyncScope())
            {
                var portal = await scope.ServiceProvider.GetRequiredService<PortalSyncDbContext>().GetPortalStateAsync(stopping);
                if (!portal.IsPausedAt(DateTimeOffset.UtcNow))
                {
                    return;
                }

                if (!logged)
                {
                    logger.LogWarning("The portal is paused until {PausedUntil}", portal.PausedUntil?.ToString("u") ?? "it is resumed");
                }
            }

            await Task.Delay(TimeSpan.FromSeconds(options.Value.PauseCheckSeconds), stopping);
        }
    }

    /// <summary>Handles messages until the worker stops or the portal is paused. Throws when the consumer is lost.</summary>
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
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.ReceivedAsync += (_, message) => HandleAsync(channel, message, paused, cancelled.Task, stopping);
        consumer.UnregisteredAsync += (_, _) =>
        {
            lost.TrySetResult("the broker cancelled the consumer");
            return Task.CompletedTask;
        };
        var tag = await channel.BasicConsumeAsync(JobTopology.Queue, autoAck: false, consumer, stopping);
        logger.LogInformation("Waiting for jobs, up to {MaxParallelJobs} at a time", parallel);

        try
        {
            if (await Task.WhenAny(lost.Task, paused.Task).WaitAsync(stopping) == paused.Task)
            {
                await channel.BasicCancelAsync(tag, cancellationToken: stopping);
                cancelled.TrySetResult();
                await WaitForRunningJobsAsync(stopping);
                return;
            }

            var reason = await lost.Task;
            cancelled.TrySetResult();
            logger.LogWarning("The consumer was lost: {Reason}. Running jobs finish first", reason);

            // Otherwise a new consumer would add its jobs to the ones still running.
            await WaitForRunningJobsAsync(stopping);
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

            cancelled.TrySetResult();
            for (var i = 0; i < 200 && Volatile.Read(ref _running) > 0; i++)
            {
                await Task.Delay(100, CancellationToken.None);
            }
        }
        finally
        {
            cancelled.TrySetResult(); // whatever happened, no message handler may wait forever
        }
    }

    private async Task WaitForRunningJobsAsync(CancellationToken stopping)
    {
        while (Volatile.Read(ref _running) > 0)
        {
            await Task.Delay(100, stopping);
        }
    }

    /// <param name="paused">Set when a job was refused because the portal is paused.</param>
    /// <param name="cancelled">Done when the consumer gets no more messages.</param>
    private async Task HandleAsync(
        IChannel channel, BasicDeliverEventArgs message, TaskCompletionSource paused, Task cancelled, CancellationToken stopping)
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
            if (outcome == MessageOutcome.Paused)
            {
                // Put the message back only then, or the broker would deliver it here again at once.
                paused.TrySetResult();
                await cancelled;
            }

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

        // Try again here and not through the queue, where the message would come back at once.
        for (var retried = message.Redelivered; ; retried = true)
        {
            var outcome = await processor.ProcessAsync(jobId, retried, stopping);
            if (outcome != MessageOutcome.Wait)
            {
                return outcome;
            }

            logger.LogInformation("Job {JobId} is unfinished, trying again soon", jobId);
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
