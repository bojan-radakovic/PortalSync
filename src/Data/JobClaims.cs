using Microsoft.EntityFrameworkCore;

namespace Data;

public static class JobClaims
{
    /// <summary>
    /// Takes ownership of a job in one atomic update. Of several workers that try at the same
    /// time, exactly one gets true. A claim that ran out can be taken over.
    /// </summary>
    public static async Task<bool> TryClaimJobAsync(
        this PortalSyncDbContext db, Guid jobId, TimeSpan duration, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var until = now + duration;

        var claimed = await db.Jobs
            .Where(j => j.Id == jobId
                && (j.Status == JobStatus.Pending
                    || (j.Status == JobStatus.InProgress && j.ClaimedUntil < now)))
            .ExecuteUpdateAsync(set => set
                .SetProperty(j => j.Status, JobStatus.InProgress)
                .SetProperty(j => j.ClaimedUntil, until)
                .SetProperty(j => j.UpdatedAt, now), ct);

        return claimed == 1;
    }
}
