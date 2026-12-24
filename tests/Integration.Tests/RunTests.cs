using System.Net;
using Data;
using Microsoft.EntityFrameworkCore;

namespace Integration.Tests;

[Collection(InfrastructureCollection.Name)]
public sealed class RunTests(Infrastructure infrastructure)
{
    [Fact]
    public async Task Run_of_50_orders_completes_with_one_login()
    {
        await using var system = await TestSystem.StartAsync(infrastructure);
        // A session the portal no longer accepts, so the first jobs all meet the login page.
        await File.WriteAllTextAsync(system.StorageStatePath, """
            {"cookies":[{"name":".AspNetCore.Cookies","value":"expired","domain":"127.0.0.1","path":"/",
            "expires":-1,"httpOnly":true,"secure":false,"sameSite":"Lax"}],"origins":[]}
            """);

        var runId = await system.CreateRunAsync(new { count = 50 });
        await system.StartWorkerAsync();
        await system.WaitForHandledAsync(50);

        var run = await system.GetRunAsync(runId);
        Assert.Empty(run.FailedJobs);
        Assert.Equal("Completed", run.Status);

        var succeeded = await system.QueryAsync(db => db.Jobs.Where(j => j.Status == JobStatus.Succeeded).ToListAsync());
        Assert.All(succeeded, job => Assert.StartsWith("CNF-", job.ConfirmationId));
        Assert.Equal(
            succeeded.ToDictionary(job => job.OrderNumber, _ => 1),
            system.PortalOrders.StoredSaves().ToDictionary());
        var jobs = await system.QueryAsync(db => db.Jobs.ToListAsync());
        Assert.All(jobs, job => Assert.Equal(
            job.TargetStatus.ToString(), system.PortalOrders.Find(job.OrderNumber)!.Status.ToString()));

        Assert.Equal(1, system.Session.Logins);
        Assert.InRange(system.Consumer.PeakRunning, 2, 3);
    }

    [Fact]
    public async Task Same_job_delivered_twice_in_parallel_is_saved_once()
    {
        // The delay keeps the first delivery busy while the second one arrives.
        await using var system = await TestSystem.StartAsync(infrastructure, "--Chaos:DelayMs=300");
        var runId = await system.CreateRunAsync(new { orders = new[] { new { orderNumber = "ORD-0001", targetStatus = "Shipped" } } });
        var jobId = await system.QueryAsync(db => db.Jobs.Select(j => j.Id).SingleAsync());
        await system.PublishAsync(jobId);

        await system.StartWorkerAsync();
        await system.WaitForHandledAsync(2);

        Assert.Equal(2, system.Consumer.PeakRunning); // otherwise this test proves nothing
        Assert.Equal(1, system.PortalOrders.StoredSaves()["ORD-0001"]);
        Assert.Equal(1, (await system.GetRunAsync(runId)).Counts[JobStatus.Succeeded]);
    }

    [Fact]
    public async Task Finished_job_delivered_again_is_ignored()
    {
        await using var system = await TestSystem.StartAsync(infrastructure);
        await system.CreateRunAsync(new { orders = new[] { new { orderNumber = "ORD-0002", targetStatus = "Shipped" } } });
        await system.StartWorkerAsync();
        await system.WaitForHandledAsync(1);
        var before = await system.QueryAsync(db => db.Jobs.SingleAsync());

        await system.PublishAsync(before.Id);
        await system.WaitForHandledAsync(2);

        var after = await system.QueryAsync(db => db.Jobs.SingleAsync());
        Assert.Equal(JobStatus.Succeeded, after.Status);
        Assert.Equal(before.Version, after.Version); // the row was not touched
        Assert.Equal(1, system.PortalOrders.StoredSaves()["ORD-0002"]);
    }

    [Fact]
    public async Task Order_already_at_the_target_is_skipped()
    {
        await using var system = await TestSystem.StartAsync(infrastructure);
        var runId = await system.CreateRunAsync(new { orders = new[] { new { orderNumber = "ORD-0001", targetStatus = "New" } } });
        await system.StartWorkerAsync();
        await system.WaitForHandledAsync(1);

        Assert.Equal(1, (await system.GetRunAsync(runId)).Counts[JobStatus.Skipped]);
        Assert.Empty(system.PortalOrders.StoredSaves());
    }

    [Fact]
    public async Task Unknown_order_fails_and_goes_to_the_dead_letter_queue()
    {
        await using var system = await TestSystem.StartAsync(infrastructure);
        var runId = await system.CreateRunAsync(new { orders = new[] { new { orderNumber = "ORD-9999", targetStatus = "New" } } });
        await system.StartWorkerAsync();
        await system.WaitForHandledAsync(1);

        var run = await system.GetRunAsync(runId);
        Assert.Equal("CompletedWithErrors", run.Status);
        Assert.Equal(ErrorType.OrderNotFound, Assert.Single(run.FailedJobs).ErrorType);
        await TestSystem.WaitAsync(async () => await system.CountDeadLettersAsync() == 1, "the dead letter");
    }

    [Theory]
    [InlineData(0)] // while the browser starts
    [InlineData(1500)] // while a page is open
    public async Task Job_interrupted_by_a_worker_shutdown_is_finished_by_the_next_worker(int delayMs)
    {
        await using var system = await TestSystem.StartAsync(infrastructure, "--Chaos:DelayMs=500");
        await system.CreateRunAsync(new { orders = new[] { new { orderNumber = "ORD-0003", targetStatus = "New" } } });
        await system.StartWorkerAsync();
        await TestSystem.WaitAsync(
            () => system.QueryAsync(db => db.Jobs.AnyAsync(j => j.Status == JobStatus.InProgress)), "the job to start");

        await Task.Delay(delayMs);
        // Docker kills a container after 10 seconds, which would leave the job InProgress.
        await system.StopWorkerAsync().WaitAsync(TimeSpan.FromSeconds(8));
        Assert.Equal(JobStatus.Pending, await system.QueryAsync(db => db.Jobs.Select(j => j.Status).SingleAsync()));
        Assert.Empty(system.TraceFiles());

        await system.StartWorkerAsync();
        await system.WaitForHandledAsync(1);
        Assert.Equal(JobStatus.Succeeded, await system.QueryAsync(db => db.Jobs.Select(j => j.Status).SingleAsync()));
        Assert.Equal(1, system.PortalOrders.StoredSaves()["ORD-0003"]);
    }

    [Fact]
    public async Task Only_one_of_many_parallel_claims_wins()
    {
        await using var system = await TestSystem.StartAsync(infrastructure);
        await system.CreateRunAsync(new { count = 1 });
        var jobId = await system.QueryAsync(db => db.Jobs.Select(j => j.Id).SingleAsync());

        var claims = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ =>
            system.QueryAsync(db => db.TryClaimJobAsync(jobId, JobClaims.EndOfClaim(TimeSpan.FromSeconds(1))))));
        Assert.Single(claims, won => won);

        await Task.Delay(1500);
        Assert.True(await system.QueryAsync(db => db.TryClaimJobAsync(jobId, JobClaims.EndOfClaim(TimeSpan.FromMinutes(1)))), "An expired claim can be taken over.");
        Assert.False(await system.QueryAsync(db => db.TryClaimJobAsync(jobId, JobClaims.EndOfClaim(TimeSpan.FromMinutes(1)))));
    }

    [Fact]
    public async Task Only_the_owner_of_a_claim_can_release_it()
    {
        await using var system = await TestSystem.StartAsync(infrastructure);
        await system.CreateRunAsync(new { count = 1 });
        var jobId = await system.QueryAsync(db => db.Jobs.Select(j => j.Id).SingleAsync());
        var until = JobClaims.EndOfClaim(TimeSpan.FromMinutes(1));
        Assert.True(await system.QueryAsync(db => db.TryClaimJobAsync(jobId, until)));

        await ReleaseAsync(until.AddSeconds(1));
        Assert.Equal(JobStatus.InProgress, await system.QueryAsync(db => db.Jobs.Select(j => j.Status).SingleAsync()));

        await ReleaseAsync(until);
        Assert.Equal(JobStatus.Pending, await system.QueryAsync(db => db.Jobs.Select(j => j.Status).SingleAsync()));

        Task ReleaseAsync(DateTimeOffset claim) => system.QueryAsync(async db =>
        {
            await db.ReleaseJobAsync(jobId, claim);
            return true;
        });
    }

    [Theory]
    [InlineData("""{}""")]
    [InlineData("""{"count":0}""")]
    [InlineData("""{"count":201}""")]
    [InlineData("""{"count":1,"orders":[{"orderNumber":"ORD-0001","targetStatus":"New"}]}""")]
    [InlineData("""{"orders":[]}""")]
    [InlineData("""{"orders":[null]}""")]
    [InlineData("""{"orders":[{"orderNumber":" ","targetStatus":"New"}]}""")]
    [InlineData("""{"orders":[{"orderNumber":"ORD-0001"}]}""")]
    [InlineData("""{"orders":[{"orderNumber":"ORD-0001","targetStatus":"Lost"}]}""")]
    [InlineData("""{"orders":[{"orderNumber":"ORD-0001","targetStatus":1}]}""")]
    [InlineData("""{"orders":[{"orderNumber":"ORD-0001","targetStatus":"New"},{"orderNumber":" ord-0001","targetStatus":"Shipped"}]}""")]
    public async Task Invalid_run_is_rejected(string body)
    {
        await using var system = await TestSystem.StartAsync(infrastructure);

        using var response = await system.Api.PostAsync("/runs", new StringContent(body, null, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, await system.QueryAsync(db => db.Runs.CountAsync()));
    }
}
