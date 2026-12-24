using Data;
using Data.Messaging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Worker;

/// <summary>
/// Publishes jobs again that nobody would finish: the Api stopped before it published them, or a
/// worker crashed. An extra message for a job that is still in the queue does no harm, because the
/// claim ignores it.
/// </summary>
public sealed class JobSweeper(
    IServiceScopeFactory scopes, JobPublisher publisher, IOptions<WorkerOptions> options, ILogger<JobSweeper> logger)
    : BackgroundService
{
    private const int MaxJobsPerSweep = 100;

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(options.Value.SweepSeconds));
        do
        {
            try
            {
                await SweepAsync(stopping);
            }
            catch (Exception) when (stopping.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                logger.LogWarning("Could not look for stuck jobs, trying again later: {Error}", e.Message);
            }
        }
        while (await timer.WaitForNextTickAsync(stopping));
    }

    private async Task SweepAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PortalSyncDbContext>();
        if ((await db.GetPortalStateAsync(ct)).IsPausedAt(DateTimeOffset.UtcNow))
        {
            return; // jobs are supposed to wait now
        }

        var publishedBefore = DateTimeOffset.UtcNow.AddSeconds(-options.Value.StuckAfterSeconds);

        var jobIds = await db.Jobs.Stuck(publishedBefore)
            .OrderBy(j => j.LastPublishedAt)
            .Select(j => j.Id)
            .Take(MaxJobsPerSweep)
            .ToListAsync(ct);

        foreach (var jobId in jobIds)
        {
            // Checks again: another worker may have taken the job in the meantime.
            if (await db.TryMarkPublishedAsync(jobId, publishedBefore, ct))
            {
                await publisher.PublishAsync([jobId], ct);
                logger.LogWarning("Job {JobId} was stuck, published again", jobId);
            }
        }
    }
}
