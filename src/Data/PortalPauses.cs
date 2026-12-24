using Microsoft.EntityFrameworkCore;

namespace Data;

/// <summary>
/// The kill switch and the circuit breaker, in one database row shared by all workers. Every change is
/// one atomic update. A pause without an end was made by hand, and only a resume ends it.
/// </summary>
public static class PortalPauses
{
    public static Task<PortalState> GetPortalStateAsync(this PortalSyncDbContext db, CancellationToken ct = default) =>
        db.PortalStates.AsNoTracking().SingleAsync(ct);

    public static Task PauseByHandAsync(this PortalSyncDbContext db, CancellationToken ct = default) =>
        db.PortalStates.ExecuteUpdateAsync(set => set
            .SetProperty(s => s.IsPaused, true)
            .SetProperty(s => s.PausedUntil, (DateTimeOffset?)null), ct);

    public static Task ResumeAsync(this PortalSyncDbContext db, CancellationToken ct = default) =>
        db.PortalStates.ExecuteUpdateAsync(set => set
            .SetProperty(s => s.IsPaused, false)
            .SetProperty(s => s.PausedUntil, (DateTimeOffset?)null)
            .SetProperty(s => s.ConsecutiveLayoutFailures, 0), ct);

    /// <summary>
    /// After the breaker's pause ran out, lets one job through to test the portal and keeps the pause for
    /// everyone else until <paramref name="until"/>. Exactly one of several callers gets true. If its worker
    /// crashes, the time runs out and the next job is the test.
    /// </summary>
    public static async Task<bool> TryStartTrialAsync(
        this PortalSyncDbContext db, DateTimeOffset until, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        return await db.PortalStates.Where(s => s.IsPaused && s.PausedUntil <= now)
            .ExecuteUpdateAsync(set => set.SetProperty(s => s.PausedUntil, until), ct) == 1;
    }

    /// <summary>The trial neither saved nor met a changed page, so the next job is another trial.</summary>
    public static Task EndTrialAsync(this PortalSyncDbContext db, DateTimeOffset trial, CancellationToken ct = default) =>
        db.PortalStates.Where(s => s.IsPaused && s.PausedUntil == trial)
            .ExecuteUpdateAsync(set => set.SetProperty(s => s.PausedUntil, DateTimeOffset.UtcNow), ct);

    /// <summary>Resets the count. A successful trial also ends the pause it belongs to.</summary>
    public static Task RecordSaveAsync(
        this PortalSyncDbContext db, DateTimeOffset? trial, CancellationToken ct = default) =>
        db.PortalStates
            .Where(s => (!s.IsPaused && s.ConsecutiveLayoutFailures != 0)
                || (s.IsPaused && trial != null && s.PausedUntil == trial))
            .ExecuteUpdateAsync(set => set
                .SetProperty(s => s.IsPaused, false)
                .SetProperty(s => s.PausedUntil, (DateTimeOffset?)null)
                .SetProperty(s => s.ConsecutiveLayoutFailures, 0), ct);

    /// <summary>
    /// Counts a changed page and pauses at the limit, or at once when the breaker already paused before.
    /// It never touches a pause made by hand. Returns true when the portal is paused by this.
    /// </summary>
    public static async Task<bool> RecordLayoutFailureAsync(
        this PortalSyncDbContext db, int limit, DateTimeOffset pauseUntil, CancellationToken ct = default)
    {
        await db.PortalStates.ExecuteUpdateAsync(set => set
            .SetProperty(s => s.ConsecutiveLayoutFailures, s => s.ConsecutiveLayoutFailures + 1), ct);
        return await db.PortalStates
            .Where(s => (!s.IsPaused && s.ConsecutiveLayoutFailures >= limit) || (s.IsPaused && s.PausedUntil != null))
            .ExecuteUpdateAsync(set => set
                .SetProperty(s => s.IsPaused, true)
                .SetProperty(s => s.PausedUntil, pauseUntil), ct) == 1;
    }
}
