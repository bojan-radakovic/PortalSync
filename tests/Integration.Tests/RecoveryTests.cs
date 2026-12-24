using Data;
using Microsoft.EntityFrameworkCore;

namespace Integration.Tests;

/// <summary>Jobs without a message in the queue. Only the sweeper can bring them back.</summary>
[Collection(InfrastructureCollection.Name)]
public sealed class RecoveryTests(Infrastructure infrastructure)
{
    private static readonly string[] FastSweeps = ["--Worker:SweepSeconds=1", "--Worker:StuckAfterSeconds=60"];

    [Fact]
    public async Task Job_of_a_crashed_worker_whose_save_worked_is_not_saved_again()
    {
        await using var system = await StartWithJobAsync();
        system.PortalOrders.Save("ORD-0001", VendorPortal.Orders.OrderStatus.Shipped, new());
        var past = DateTimeOffset.UtcNow.AddMinutes(-10);
        await system.QueryAsync(db => db.Jobs.ExecuteUpdateAsync(set => set
            .SetProperty(j => j.Status, JobStatus.InProgress)
            .SetProperty(j => j.ClaimedUntil, past)
            .SetProperty(j => j.SaveAttemptedAt, past)
            .SetProperty(j => j.LastPublishedAt, past)));

        await system.StartWorkerAsync(FastSweeps);
        await system.WaitForHandledAsync(1);

        var job = await system.QueryAsync(db => db.Jobs.SingleAsync());
        Assert.Equal((JobStatus.Succeeded, null), (job.Status, job.ConfirmationId));
        Assert.Equal(1, system.PortalOrders.StoredSaves()["ORD-0001"]);
    }

    [Fact]
    public async Task Job_that_was_never_published_is_picked_up()
    {
        await using var system = await StartWithJobAsync();
        await system.QueryAsync(db => db.Jobs.ExecuteUpdateAsync(set => set
            .SetProperty(j => j.LastPublishedAt, DateTimeOffset.UtcNow.AddMinutes(-10))));

        await system.StartWorkerAsync(FastSweeps);
        await system.WaitForHandledAsync(1);

        Assert.Equal(JobStatus.Succeeded, await system.QueryAsync(db => db.Jobs.Select(j => j.Status).SingleAsync()));
    }

    [Theory]
    [InlineData(JobStatus.Pending, -10, null, true)]
    [InlineData(JobStatus.Pending, 0, null, false)] // published just now
    [InlineData(JobStatus.InProgress, -10, -1, true)]
    [InlineData(JobStatus.InProgress, -10, 1, false)] // a worker still owns it
    [InlineData(JobStatus.Failed, -10, null, false)]
    [InlineData(JobStatus.Succeeded, -10, null, false)]
    public async Task Only_stuck_jobs_are_published_again_and_only_once(
        JobStatus status, int publishedMinutes, int? claimedMinutes, bool stuck)
    {
        await using var system = await StartWithJobAsync();
        var now = DateTimeOffset.UtcNow;
        await system.QueryAsync(db => db.Jobs.ExecuteUpdateAsync(set => set
            .SetProperty(j => j.Status, status)
            .SetProperty(j => j.LastPublishedAt, now.AddMinutes(publishedMinutes))
            .SetProperty(j => j.ClaimedUntil, claimedMinutes == null ? null : now.AddMinutes(claimedMinutes.Value))));
        var jobId = await system.QueryAsync(db => db.Jobs.Select(j => j.Id).SingleAsync());

        var marks = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ =>
            system.QueryAsync(db => db.TryMarkPublishedAsync(jobId, now.AddMinutes(-5)))));

        Assert.Equal(stuck ? 1 : 0, marks.Count(won => won));
    }

    /// <summary>One job in the database and none in the queue.</summary>
    private async Task<TestSystem> StartWithJobAsync()
    {
        var system = await TestSystem.StartAsync(infrastructure);
        await system.CreateRunAsync(new { orders = new[] { new { orderNumber = "ORD-0001", targetStatus = "Shipped" } } });
        await system.DeleteQueueAsync();
        return system;
    }
}
