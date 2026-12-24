using Data;
using Data.Messaging;
using Microsoft.EntityFrameworkCore;

namespace Api;

public static class JobEndpoints
{
    public static void MapJobs(this WebApplication app) =>
        app.MapPost("/jobs/{id:guid}/retry", RetryAsync)
            .Produces(StatusCodes.Status202Accepted)
            .Produces(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

    private static async Task<IResult> RetryAsync(
        Guid id, PortalSyncDbContext db, JobPublisher publisher, ILogger<Job> logger, CancellationToken ct)
    {
        var job = await db.Jobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == id, ct);
        if (job is null)
        {
            return Results.NotFound();
        }

        // One atomic update, so two retries at the same time publish the job once.
        // SaveAttemptedAt stays: an earlier save may have worked.
        var now = DateTimeOffset.UtcNow;
        var reset = await db.Jobs
            .Where(j => j.Id == id && j.Status == JobStatus.Failed)
            .ExecuteUpdateAsync(set => set
                .SetProperty(j => j.Status, JobStatus.Pending)
                .SetProperty(j => j.Attempts, 0)
                .SetProperty(j => j.ErrorType, (ErrorType?)null)
                .SetProperty(j => j.LastError, (string?)null)
                .SetProperty(j => j.TracePath, (string?)null)
                .SetProperty(j => j.ClaimedUntil, (DateTimeOffset?)null)
                .SetProperty(j => j.LastPublishedAt, now)
                .SetProperty(j => j.UpdatedAt, now), ct);
        if (reset == 0)
        {
            return Results.Problem("Only a failed job can be retried.", statusCode: StatusCodes.Status409Conflict);
        }

        try
        {
            await publisher.PublishAsync([id], CancellationToken.None);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Job {JobId} was reset, but not published", id);
            return Results.Problem(
                $"Job {id} was reset, but not published. The worker picks it up later.",
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        return Results.Accepted($"/runs/{job.RunId}");
    }
}
