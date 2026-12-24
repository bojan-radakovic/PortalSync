using Data;

namespace Api;

/// <param name="PausedUntil">Empty for a pause made by hand, which lasts until a resume.</param>
public sealed record PortalDetails(bool IsPaused, DateTimeOffset? PausedUntil, int ConsecutiveLayoutFailures);

/// <summary>The kill switch. Workers finish the jobs they already started.</summary>
public static class PortalEndpoints
{
    public static void MapPortal(this WebApplication app)
    {
        app.MapGet("/portal", DescribeAsync);

        app.MapPost("/portal/pause", async (PortalSyncDbContext db, CancellationToken ct) =>
        {
            await db.PauseByHandAsync(ct);
            return await DescribeAsync(db, ct);
        });

        // Failed jobs stay failed: retry them one by one.
        app.MapPost("/portal/resume", async (PortalSyncDbContext db, CancellationToken ct) =>
        {
            await db.ResumeAsync(ct);
            return await DescribeAsync(db, ct);
        });
    }

    private static async Task<PortalDetails> DescribeAsync(PortalSyncDbContext db, CancellationToken ct)
    {
        var state = await db.GetPortalStateAsync(ct);
        var paused = state.IsPausedAt(DateTimeOffset.UtcNow);
        return new PortalDetails(paused, paused ? state.PausedUntil : null, state.ConsecutiveLayoutFailures);
    }
}
