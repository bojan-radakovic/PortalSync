using Data;
using Data.Messaging;
using Microsoft.EntityFrameworkCore;

namespace Api;

/// <summary>Send either <c>orders</c> or <c>count</c>, not both.</summary>
public sealed record CreateRunRequest(IReadOnlyList<OrderChange>? Orders, int? Count);

/// <summary>Both are required. TargetStatus is nullable so that leaving it out is not read as New.</summary>
public sealed record OrderChange(string OrderNumber, OrderStatus? TargetStatus);

public sealed record RunCreated(Guid Id, int Jobs);

public sealed record RunSummary(Guid Id, DateTimeOffset CreatedAt, string Status, IReadOnlyDictionary<JobStatus, int> Counts);

public sealed record RunDetails(
    Guid Id, DateTimeOffset CreatedAt, string Status, IReadOnlyDictionary<JobStatus, int> Counts, IReadOnlyList<FailedJob> FailedJobs);

public sealed record FailedJob(Guid Id, string OrderNumber, ErrorType? ErrorType, string? LastError, string? TracePath);

public static class RunEndpoints
{
    /// <summary>The portal is seeded with ORD-0001 to ORD-0200.</summary>
    private const int SeededOrders = 200;

    private const int ListedRuns = 20;

    public static void MapRuns(this WebApplication app)
    {
        app.MapPost("/runs", CreateAsync)
            .Produces<RunCreated>(StatusCodes.Status201Created)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        app.MapGet("/runs", ListAsync);
        app.MapGet("/runs/{id:guid}", GetAsync)
            .Produces<RunDetails>()
            .Produces(StatusCodes.Status404NotFound);
    }

    private static async Task<IResult> CreateAsync(
        CreateRunRequest request, PortalSyncDbContext db, JobPublisher publisher, ILogger<Run> logger, CancellationToken ct)
    {
        if (Validate(request) is { } error)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["request"] = [error] });
        }

        var now = DateTimeOffset.UtcNow;
        var changes = request.Orders ?? PickRandomOrders(request.Count!.Value);
        var run = new Run { Id = Guid.CreateVersion7(), CreatedAt = now };
        run.Jobs.AddRange(changes.Select(change => new Job
        {
            Id = Guid.CreateVersion7(),
            OrderNumber = Normalize(change.OrderNumber),
            TargetStatus = change.TargetStatus!.Value,
            LastPublishedAt = now,
            UpdatedAt = now
        }));

        db.Runs.Add(run);
        await db.SaveChangesAsync(ct);

        // From here on the job rows belong to the workers: publish, but do not touch them again.
        try
        {
            await publisher.PublishAsync(run.Jobs.Select(j => j.Id), CancellationToken.None);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Run {RunId} was saved, but not all of its jobs were published", run.Id);
            return Results.Problem(
                $"Run {run.Id} was saved, but not all of its jobs were published. The worker picks them up later.",
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        return Results.Created($"/runs/{run.Id}", new RunCreated(run.Id, run.Jobs.Count));
    }

    private static async Task<IResult> GetAsync(Guid id, PortalSyncDbContext db, CancellationToken ct)
    {
        var run = await db.Runs.AsNoTracking().Include(r => r.Jobs).SingleOrDefaultAsync(r => r.Id == id, ct);
        if (run is null)
        {
            return Results.NotFound();
        }

        var counts = run.Jobs.GroupBy(j => j.Status).ToDictionary(g => g.Key, g => g.Count());
        var failed = run.Jobs
            .Where(j => j.Status == JobStatus.Failed)
            .OrderBy(j => j.OrderNumber)
            .Select(j => new FailedJob(j.Id, j.OrderNumber, j.ErrorType, j.LastError, j.TracePath))
            .ToList();

        return Results.Ok(new RunDetails(run.Id, run.CreatedAt, DescribeStatus(counts), counts, failed));
    }

    /// <summary>The newest runs, without their jobs.</summary>
    private static async Task<IReadOnlyList<RunSummary>> ListAsync(PortalSyncDbContext db, CancellationToken ct)
    {
        var runs = await db.Runs.AsNoTracking().OrderByDescending(r => r.CreatedAt).Take(ListedRuns).ToListAsync(ct);
        var ids = runs.Select(r => r.Id).ToList();
        var counts = await db.Jobs
            .Where(j => ids.Contains(j.RunId))
            .GroupBy(j => new { j.RunId, j.Status })
            .Select(g => new { g.Key.RunId, g.Key.Status, Count = g.Count() })
            .ToListAsync(ct);
        return
        [
            .. from run in runs
               let ofRun = counts.Where(c => c.RunId == run.Id).ToDictionary(c => c.Status, c => c.Count)
               select new RunSummary(run.Id, run.CreatedAt, DescribeStatus(ofRun), ofRun)
        ];
    }

    private static string DescribeStatus(IReadOnlyDictionary<JobStatus, int> counts) =>
        counts.ContainsKey(JobStatus.Pending) || counts.ContainsKey(JobStatus.InProgress) ? "Running"
        : counts.ContainsKey(JobStatus.Failed) ? "CompletedWithErrors"
        : "Completed";

    private static string? Validate(CreateRunRequest request)
    {
        if (request.Orders is null == request.Count is null)
        {
            return "Send either orders or count.";
        }

        if (request.Count is < 1 or > SeededOrders)
        {
            return $"count must be between 1 and {SeededOrders}.";
        }

        if (request.Orders is not { } orders)
        {
            return null;
        }

        if (orders.Count == 0)
        {
            return "orders must not be empty.";
        }

        if (orders.Any(o => o is null || string.IsNullOrWhiteSpace(o.OrderNumber) || Normalize(o.OrderNumber).Length > 50))
        {
            return "Every order needs an orderNumber of at most 50 characters.";
        }

        if (orders.Any(o => o.TargetStatus is null))
        {
            return "Every order needs a targetStatus.";
        }

        var repeated = orders.GroupBy(o => Normalize(o.OrderNumber)).FirstOrDefault(g => g.Count() > 1);
        return repeated is null ? null : $"Order {repeated.Key} is in the request more than once.";
    }

    private static string Normalize(string orderNumber) => orderNumber.Trim().ToUpperInvariant();

    private static List<OrderChange> PickRandomOrders(int count) =>
        Random.Shared.GetItems(Enum.GetValues<OrderStatus>(), count)
            .Zip(Enumerable.Range(1, SeededOrders).OrderBy(_ => Random.Shared.Next()),
                (status, number) => new OrderChange($"ORD-{number:D4}", status))
            .ToList();
}
