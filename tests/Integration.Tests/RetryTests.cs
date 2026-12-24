using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using Data;
using Microsoft.EntityFrameworkCore;

namespace Integration.Tests;

/// <summary>Runs of 50 orders against a portal that fails on purpose.</summary>
[Collection(InfrastructureCollection.Name)]
public sealed class RetryTests(Infrastructure infrastructure)
{
    private const string FastRetries = "--Worker:RetryDelaySeconds=0.1";

    [Fact]
    public async Task Two_failed_saves_per_order_are_retried()
    {
        await using var system = await TestSystem.StartAsync(infrastructure, "--Chaos:FailFirstSaves=2");
        var run = await RunAsync(system);

        Assert.Equal("Completed", run.Status);
        var jobs = await system.QueryAsync(db => db.Jobs.ToListAsync());
        Assert.All(jobs, job => Assert.Equal(job.Status == JobStatus.Succeeded ? 3 : 1, job.Attempts));
        Assert.All(system.PortalOrders.StoredSaves(), order => Assert.Equal(1, order.Value));
    }

    [Fact]
    public async Task Save_whose_answer_was_lost_is_not_repeated()
    {
        await using var system = await TestSystem.StartAsync(
            infrastructure, "--Chaos:FailFirstSaves=1", "--Chaos:FailureMode=AfterSave");
        var run = await RunAsync(system);

        Assert.Equal("Completed", run.Status);
        Assert.Equal(run.Counts[JobStatus.Succeeded], system.PortalOrders.StoredSaves().Count);
        Assert.All(system.PortalOrders.StoredSaves(), order => Assert.Equal(1, order.Value));
    }

    [Fact]
    public async Task Sessions_that_expire_during_a_run_cost_one_login_each()
    {
        // Sessions of 6 seconds, and pages slow enough for the run to outlast several of them.
        await using var system = await TestSystem.StartAsync(
            infrastructure, "--Portal:SessionMinutes=0.1", "--Chaos:DelayMs=100");
        var watch = Stopwatch.StartNew();
        var run = await RunAsync(system);

        Assert.Equal("Completed", run.Status);
        Assert.All(system.PortalOrders.StoredSaves(), order => Assert.Equal(1, order.Value));
        Assert.InRange(system.Session.Logins, 2, 1 + (int)(watch.Elapsed.TotalSeconds / 6));
    }

    [Fact]
    public async Task Jobs_that_keep_failing_leave_a_trace_and_can_be_retried()
    {
        await using var system = await TestSystem.StartAsync(infrastructure, "--Chaos:FailFirstSaves=3");
        var run = await RunAsync(system);

        Assert.Equal("CompletedWithErrors", run.Status);
        Assert.False(run.Counts.ContainsKey(JobStatus.Succeeded)); // every job that needed a change failed
        Assert.All(run.FailedJobs, job =>
        {
            Assert.Equal(ErrorType.Transient, job.ErrorType);
            Assert.True(File.Exists(job.TracePath));
        });
        Assert.Equal(2 * run.FailedJobs.Count, system.TraceFiles().Count); // with a screenshot each
        Assert.All(run.FailedJobs, job => AssertNoPassword(job.TracePath!));
        await TestSystem.WaitAsync(
            async () => await system.CountDeadLettersAsync() == run.FailedJobs.Count, "the dead letters");

        await system.SetChaosAsync(new { failFirstSaves = 0 });
        var failed = run.FailedJobs[0];
        var answers = await Task.WhenAll(system.RetryAsync(failed.Id), system.RetryAsync(failed.Id));
        Assert.Equal([HttpStatusCode.Accepted, HttpStatusCode.Conflict], answers.Order());
        await system.WaitForHandledAsync(51);

        var job = await system.QueryAsync(db => db.Jobs.SingleAsync(j => j.Id == failed.Id));
        Assert.Equal((JobStatus.Succeeded, 1), (job.Status, job.Attempts));
        Assert.Equal((null, null, null), (job.ErrorType, job.LastError, job.TracePath));
        Assert.DoesNotContain(system.TraceFiles(), file => file.Contains($"{failed.Id}"));

        Assert.Equal(HttpStatusCode.Conflict, await system.RetryAsync(failed.Id));
        Assert.Equal(HttpStatusCode.NotFound, await system.RetryAsync(Guid.NewGuid()));
    }

    private static void AssertNoPassword(string tracePath)
    {
        using var trace = ZipFile.OpenRead(tracePath);
        Assert.All(trace.Entries, entry =>
        {
            using var reader = new StreamReader(entry.Open());
            Assert.DoesNotContain(TestSystem.Password, reader.ReadToEnd());
        });
    }

    private static async Task<Api.RunDetails> RunAsync(TestSystem system)
    {
        var runId = await system.CreateRunAsync(new { count = 50 });
        await system.StartWorkerAsync(FastRetries);
        await system.WaitForHandledAsync(50);
        return await system.GetRunAsync(runId);
    }
}
