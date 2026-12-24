using Microsoft.EntityFrameworkCore;

namespace Data;

public static class JobClaims
{
    /// <summary>The end of a claim that starts now, in the precision of PostgreSQL. It also identifies the claim.</summary>
    public static DateTimeOffset EndOfClaim(TimeSpan duration)
    {
        var end = DateTimeOffset.UtcNow + duration;
        return end.AddTicks(-(end.Ticks % TimeSpan.TicksPerMicrosecond));
    }

    /// <summary>
    /// Takes ownership of a job in one atomic update. Of several workers that try at the same
    /// time, exactly one gets true. A claim that ran out can be taken over.
    /// </summary>
    public static async Task<bool> TryClaimJobAsync(
        this PortalSyncDbContext db, Guid jobId, DateTimeOffset until, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;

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

    /// <summary>Gives an unfinished job back. Does nothing if the claim now belongs to someone else.</summary>
    public static Task ReleaseJobAsync(
        this PortalSyncDbContext db, Guid jobId, DateTimeOffset until, CancellationToken ct = default) =>
        db.Jobs
            .Where(j => j.Id == jobId && j.Status == JobStatus.InProgress && j.ClaimedUntil == until)
            .ExecuteUpdateAsync(set => set
                .SetProperty(j => j.Status, JobStatus.Pending)
                .SetProperty(j => j.ClaimedUntil, (DateTimeOffset?)null)
                .SetProperty(j => j.UpdatedAt, DateTimeOffset.UtcNow), ct);
}
