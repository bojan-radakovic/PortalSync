using Microsoft.EntityFrameworkCore;

namespace Data;

public static class StuckJobs
{
    /// <summary>Jobs that wait for a worker, or lost theirs, and were not published for a while.</summary>
    public static IQueryable<Job> Stuck(this IQueryable<Job> jobs, DateTimeOffset publishedBefore)
    {
        var now = DateTimeOffset.UtcNow;
        return jobs.Where(j => j.LastPublishedAt < publishedBefore
            && (j.Status == JobStatus.Pending
                || (j.Status == JobStatus.InProgress && j.ClaimedUntil < now)));
    }

    /// <summary>Of several workers that sweep at the same time, exactly one gets true for a job.</summary>
    public static async Task<bool> TryMarkPublishedAsync(
        this PortalSyncDbContext db, Guid jobId, DateTimeOffset publishedBefore, CancellationToken ct = default) =>
        await db.Jobs.Where(j => j.Id == jobId).Stuck(publishedBefore)
            .ExecuteUpdateAsync(set => set.SetProperty(j => j.LastPublishedAt, DateTimeOffset.UtcNow), ct) == 1;
}
