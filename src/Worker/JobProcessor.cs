using Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Polly.Registry;

namespace Worker;

/// <summary>What to do with the message of a processed job.</summary>
public enum MessageOutcome
{
    Ack,
    DeadLetter,
    Requeue,

    /// <summary>The portal is paused: put the message back and stop taking new ones.</summary>
    Paused,

    /// <summary>Keep the message and try again soon, for example when the database does not answer.</summary>
    Wait
}

/// <summary>Runs one job from claim to stored result.</summary>
public sealed class JobProcessor(
    IServiceScopeFactory scopes, OrderUpdater updater, ResiliencePipelineProvider<string> pipelines,
    IOptions<WorkerOptions> options, ILogger<JobProcessor> logger)
{
    private const int LayoutFailureLimit = 3;
    private static readonly TimeSpan ReleaseDelay = TimeSpan.FromSeconds(2);

    /// <param name="retried">
    /// The message was handled before without an answer, so it may be the only one of this job.
    /// </param>
    public async Task<MessageOutcome> ProcessAsync(Guid jobId, bool retried, CancellationToken stopping)
    {
        var claimedUntil = JobClaims.EndOfClaim(TimeSpan.FromSeconds(options.Value.ClaimSeconds));
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<PortalSyncDbContext>();

            var portal = await db.GetPortalStateAsync(stopping);
            if (!portal.IsPaused)
            {
                return await ClaimAndRunAsync(db, jobId, claimedUntil, trial: null, retried, stopping);
            }

            // Once the breaker's pause has run out, one job at a time tests the portal.
            if (portal.IsPausedAt(DateTimeOffset.UtcNow) || !await db.TryStartTrialAsync(claimedUntil, stopping))
            {
                return MessageOutcome.Paused;
            }

            logger.LogInformation("The pause is over, job {JobId} tests the portal", jobId);
            var outcome = await ClaimAndRunAsync(db, jobId, claimedUntil, claimedUntil, retried, stopping);
            await ReleaseAsync(jobId, claimedUntil, stopping); // the trial, unless its result already ended it
            return outcome;
        }
        catch (Exception e)
        {
            if (!stopping.IsCancellationRequested)
            {
                // Not a failure of the job: the database is down, for example.
                logger.LogError(e, "Could not process job {JobId}, trying again", jobId);
            }

            await ReleaseAsync(jobId, claimedUntil, stopping);
            return MessageOutcome.Wait;
        }
    }

    /// <summary>
    /// Gives up the claim and the trial, if they are still ours. Tries until the database answers,
    /// otherwise this worker would wait for itself until they run out.
    /// </summary>
    private async Task ReleaseAsync(Guid jobId, DateTimeOffset claimedUntil, CancellationToken stopping)
    {
        while (true)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<PortalSyncDbContext>();
                await db.ReleaseJobAsync(jobId, claimedUntil, CancellationToken.None);
                await db.EndTrialAsync(claimedUntil, CancellationToken.None);
                return;
            }
            catch (Exception e)
            {
                logger.LogWarning("Could not release job {JobId}: {Error}", jobId, e.Message);
            }

            await Task.Delay(ReleaseDelay, stopping).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (stopping.IsCancellationRequested || DateTimeOffset.UtcNow > claimedUntil)
            {
                return;
            }
        }
    }

    private async Task<MessageOutcome> ClaimAndRunAsync(
        PortalSyncDbContext db, Guid jobId, DateTimeOffset claimedUntil, DateTimeOffset? trial, bool retried,
        CancellationToken stopping)
    {
        if (!await db.TryClaimJobAsync(jobId, claimedUntil, stopping))
        {
            // Released since we tried: nobody else may have a message for it. A job that another worker
            // still owns must not keep a place here: if that worker is gone, the sweeper brings the job back.
            if (retried && await db.Jobs.AnyAsync(j => j.Id == jobId && j.Status == JobStatus.Pending, stopping))
            {
                return MessageOutcome.Wait;
            }

            logger.LogInformation("Job {JobId} is finished or belongs to another worker, message ignored", jobId);
            return MessageOutcome.Ack;
        }

        // The job is ours. From here on, store the result even if the worker is stopping.
        var job = await db.Jobs.SingleAsync(j => j.Id == jobId, CancellationToken.None);
        using var logScope = logger.BeginScope(
            "RunId={RunId} JobId={JobId} OrderNumber={OrderNumber}", job.RunId, job.Id, job.OrderNumber);

        var outcome = await RunAsync(db, job, stopping);

        job.ClaimedUntil = null;
        job.UpdatedAt = DateTimeOffset.UtcNow;
        try
        {
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateConcurrencyException)
        {
            logger.LogWarning("The claim was lost, so the result {Status} was not stored", job.Status);
            return MessageOutcome.Wait; // until the job is finished
        }

        await UpdateBreakerAsync(db, job, trial);
        return outcome;
    }

    /// <summary>The result of the job is stored by now, so a failure here is only logged.</summary>
    private async Task UpdateBreakerAsync(PortalSyncDbContext db, Job job, DateTimeOffset? trial)
    {
        try
        {
            if (job is { Status: JobStatus.Succeeded, ConfirmationId: not null })
            {
                await db.RecordSaveAsync(trial);
            }
            else if (job is { Status: JobStatus.Failed, ErrorType: ErrorType.LayoutChanged })
            {
                var until = DateTimeOffset.UtcNow.AddSeconds(options.Value.LayoutPauseSeconds);
                if (await db.RecordLayoutFailureAsync(LayoutFailureLimit, until))
                {
                    logger.LogError("The pages of the portal have changed, so it is paused until {PausedUntil}. "
                        + "Update the worker, or resume once the portal is fixed", until);
                }
            }
        }
        catch (Exception e)
        {
            logger.LogError(e, "Could not update the state of the portal");
        }
    }

    private async Task<MessageOutcome> RunAsync(PortalSyncDbContext db, Job job, CancellationToken stopping)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        timeout.CancelAfter(TimeSpan.FromSeconds(options.Value.JobTimeoutSeconds));

        using var timeline = Telemetry.StartStep("update order");
        timeline?.SetTag("job.id", job.Id).SetTag("run.id", job.RunId)
            .SetTag("order.number", job.OrderNumber).SetTag("order.target", job.TargetStatus);
        job.TimelineId = timeline?.TraceId.ToString();

        var databaseFailed = false;
        var tracePath = TraceFiles.Trace(options.Value.TracesPath, job.RunId, job.Id);

        try
        {
            var result = await pipelines.GetPipeline(PortalErrors.RetryPipeline).ExecuteAsync(async ct =>
            {
                job.Attempts++;
                AttemptTrace.Delete(tracePath, logger); // of an earlier attempt
                return await Telemetry.StepAsync($"attempt {job.Attempts}", () =>
                    updater.UpdateAsync(job.OrderNumber, job.TargetStatus, tracePath, MarkSaveAttempt, ct));
            }, timeout.Token);

            AttemptTrace.Delete(tracePath, logger); // of the page that asked for a login
            job.ConfirmationId = result.ConfirmationId;
            // Already at the target after a save of ours: that save worked, only its answer was lost.
            var succeeded = result.Changed || job.SaveAttemptedAt is not null;
            job.Status = succeeded ? JobStatus.Succeeded : JobStatus.Skipped;
            timeline?.SetTag("job.status", job.Status);
            logger.LogInformation("Job {Status}, confirmation id {ConfirmationId}", job.Status, job.ConfirmationId ?? "none");
            return MessageOutcome.Ack;
        }
        catch (Exception) when (stopping.IsCancellationRequested)
        {
            logger.LogInformation("The worker is stopping, job returned to the queue");
            AttemptTrace.Delete(tracePath, logger);
            job.Status = JobStatus.Pending;
            return MessageOutcome.Requeue;
        }
        catch (Exception e) when (!databaseFailed) // that is not a failure of the job, so the message is tried again
        {
            job.Status = JobStatus.Failed;
            job.TracePath = File.Exists(tracePath) ? tracePath : null;
            (job.ErrorType, job.LastError) = timeout.IsCancellationRequested && e is not PortalException
                ? (ErrorType.Transient, "The job took too long.")
                : (PortalErrors.Classify(e), e.Message);
            timeline?.SetTag("job.status", job.Status).SetTag("job.error", job.ErrorType);
            timeline.Fail(e);
            logger.LogError(e, "Job failed as {ErrorType}", job.ErrorType);
            return MessageOutcome.DeadLetter;
        }

        async Task MarkSaveAttempt()
        {
            job.SaveAttemptedAt = DateTimeOffset.UtcNow;
            try
            {
                await db.SaveChangesAsync(timeout.Token);
            }
            catch (Exception) when (!timeout.IsCancellationRequested)
            {
                databaseFailed = true;
                throw;
            }
        }
    }
}
