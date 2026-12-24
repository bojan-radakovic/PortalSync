using Data;
using Data.Messaging;
using Microsoft.EntityFrameworkCore;

namespace Api;

public sealed record JobSummary(
    Guid Id, Guid RunId, string OrderNumber, OrderStatus TargetStatus, JobStatus Status, int Attempts,
    ErrorType? ErrorType, string? ConfirmationId, DateTimeOffset UpdatedAt);

public sealed record JobPage(IReadOnlyList<JobSummary> Items, int Total, int Page, int PageSize);

/// <param name="TimelineUrl">Every step of the job in the telemetry dashboard, if there is one.</param>
/// <param name="SaveAttemptedAt">When the worker last clicked Save, whether or not that worked.</param>
public sealed record JobDetails(
    Guid Id, Guid RunId, string OrderNumber, OrderStatus TargetStatus, JobStatus Status, int Attempts,
    ErrorType? ErrorType, string? LastError, string? ConfirmationId, DateTimeOffset? SaveAttemptedAt,
    DateTimeOffset UpdatedAt, string? TracePath, bool HasTrace, bool HasScreenshot, string? TimelineUrl);

public static class JobEndpoints
{
    private const int MaxPageSize = 100;
    private const int MaxPage = 1_000_000;
    private const int MaxSearchLength = 100;

    public static void MapJobs(this WebApplication app)
    {
        app.MapGet("/jobs", SearchAsync)
            .Produces<JobPage>()
            .ProducesValidationProblem();
        app.MapGet("/jobs/{id:guid}", GetAsync)
            .Produces<JobDetails>()
            .Produces(StatusCodes.Status404NotFound);
        app.MapGet("/jobs/{id:guid}/trace", (Guid id, PortalSyncDbContext db, IConfiguration settings, HttpResponse response, CancellationToken ct) =>
            SendFileAsync(id, trace => trace, "application/zip", db, settings, response, ct));
        app.MapGet("/jobs/{id:guid}/screenshot", (Guid id, PortalSyncDbContext db, IConfiguration settings, HttpResponse response, CancellationToken ct) =>
            SendFileAsync(id, TraceFiles.Screenshot, "image/png", db, settings, response, ct));
        app.MapPost("/jobs/{id:guid}/retry", RetryAsync)
            .Produces(StatusCodes.Status202Accepted)
            .Produces(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
    }

    /// <summary>Newest first. The search finds a part of an order number, a confirmation id or a job id.</summary>
    private static async Task<IResult> SearchAsync(
        PortalSyncDbContext db, CancellationToken ct, string? search = null, JobStatus? status = null, Guid? runId = null,
        int page = 1, int pageSize = 25)
    {
        var errors = new Dictionary<string, string[]>();
        if (page is < 1 or > MaxPage)
        {
            errors["page"] = [$"page must be between 1 and {MaxPage}."];
        }

        if (pageSize is < 1 or > MaxPageSize)
        {
            errors["pageSize"] = [$"pageSize must be between 1 and {MaxPageSize}."];
        }

        if (search?.Length > MaxSearchLength)
        {
            errors["search"] = [$"search must have at most {MaxSearchLength} characters."];
        }

        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        var jobs = db.Jobs.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(search))
        {
            // The text is searched as it is: % and _ are not wildcards for the user.
            var text = search.Trim().Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_");
            var pattern = $"%{text}%";
            jobs = jobs.Where(j => EF.Functions.ILike(j.OrderNumber, pattern, @"\")
                || EF.Functions.ILike(j.ConfirmationId!, pattern, @"\")
                || EF.Functions.ILike(j.Id.ToString(), pattern, @"\"));
        }

        if (status is not null)
        {
            jobs = jobs.Where(j => j.Status == status);
        }

        if (runId is not null)
        {
            jobs = jobs.Where(j => j.RunId == runId);
        }

        var total = await jobs.CountAsync(ct);
        var items = await jobs
            .OrderByDescending(j => j.Id) // starts with the time it was made, and never changes: rows do not jump
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(j => new JobSummary(
                j.Id, j.RunId, j.OrderNumber, j.TargetStatus, j.Status, j.Attempts, j.ErrorType, j.ConfirmationId, j.UpdatedAt))
            .ToListAsync(ct);
        return Results.Ok(new JobPage(items, total, page, pageSize));
    }

    private static async Task<IResult> GetAsync(
        Guid id, PortalSyncDbContext db, IConfiguration settings, CancellationToken ct)
    {
        if (await db.Jobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == id, ct) is not { } job)
        {
            return Results.NotFound();
        }

        var trace = FindTrace(job, settings);
        return Results.Ok(new JobDetails(
            job.Id, job.RunId, job.OrderNumber, job.TargetStatus, job.Status, job.Attempts, job.ErrorType, job.LastError,
            job.ConfirmationId, job.SaveAttemptedAt, job.UpdatedAt, job.TracePath,
            HasTrace: File.Exists(trace), HasScreenshot: trace is not null && File.Exists(TraceFiles.Screenshot(trace)),
            TimelineUrl: job.TimelineId is { } timeline && settings["Telemetry:DashboardUrl"] is { Length: > 0 } dashboard
                ? $"{dashboard.TrimEnd('/')}/traces/detail/{timeline}"
                : null));
    }

    /// <summary>A trace can hold a session of the portal, so no cache may keep it.</summary>
    private static async Task<IResult> SendFileAsync(
        Guid id, Func<string, string> choose, string type, PortalSyncDbContext db, IConfiguration settings,
        HttpResponse response, CancellationToken ct)
    {
        var job = await db.Jobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == id, ct);
        if (job is null || FindTrace(job, settings) is not { } trace || !File.Exists(choose(trace)))
        {
            return Results.NotFound();
        }

        var file = Path.GetFullPath(choose(trace));
        response.Headers.CacheControl = "no-store";
        return Results.File(file, type, type == "image/png" ? null : $"{job.OrderNumber}-{Path.GetFileName(file)}");
    }

    /// <summary>Only a failed job has a trace: the files of a running one belong to the worker.</summary>
    private static string? FindTrace(Job job, IConfiguration settings) =>
        job is { Status: JobStatus.Failed, TracePath: not null }
            ? TraceFiles.Trace(settings["Traces:Path"] ?? "traces", job.RunId, job.Id)
            : null;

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
