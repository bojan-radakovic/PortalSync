using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using Data;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using Worker;

namespace Integration.Tests;

/// <summary>What happens when the database, the broker, the portal or the session file lets us down.</summary>
[Collection(InfrastructureCollection.Name)]
public sealed class FailureTests(Infrastructure infrastructure)
{
    [Fact]
    public async Task Job_is_finished_after_a_short_database_outage()
    {
        await using var system = await TestSystem.StartAsync(infrastructure, "--Chaos:DelayMs=200");
        await system.CreateRunAsync(Order("ORD-0001", "Shipped"));
        await system.StartWorkerAsync();
        await TestSystem.WaitAsync(
            () => system.QueryAsync(db => db.Jobs.AnyAsync(j => j.SaveAttemptedAt != null)), "the save");

        await system.QueryAsync(db => db.Database.ExecuteSqlRawAsync("""ALTER TABLE "Jobs" RENAME TO "Hidden" """));
        await TestSystem.WaitAsync(
            () => Task.FromResult(system.PortalOrders.StoredSaves().Count == 1), "the portal to store the order");
        await Task.Delay(1500); // the worker fails to store its result
        await system.QueryAsync(db => db.Database.ExecuteSqlRawAsync("""ALTER TABLE "Hidden" RENAME TO "Jobs" """));
        await system.WaitForHandledAsync(1);

        var job = await system.QueryAsync(db => db.Jobs.SingleAsync());
        Assert.Equal(JobStatus.Succeeded, job.Status);
        Assert.Equal(2, job.Attempts); // otherwise the outage did not hit the result
        Assert.Equal(1, system.PortalOrders.StoredSaves()["ORD-0001"]);
    }

    [Fact]
    public async Task Consumer_comes_back_after_its_queue_is_deleted()
    {
        await using var system = await TestSystem.StartAsync(infrastructure);
        await system.StartWorkerAsync();
        await TestSystem.WaitAsync(async () => await system.CountConsumersAsync() == 1, "the consumer");

        await system.DeleteQueueAsync();
        await TestSystem.WaitAsync(async () => await system.CountConsumersAsync() == 1, "the consumer to come back");

        await system.CreateRunAsync(Order("ORD-0001", "Shipped"));
        await system.WaitForHandledAsync(1);
        Assert.Equal(1, system.PortalOrders.StoredSaves()["ORD-0001"]);
    }

    [Fact]
    public async Task Jobs_are_saved_once_when_the_broker_connection_is_cut()
    {
        await using var system = await TestSystem.StartAsync(infrastructure, "--Chaos:DelayMs=300");
        await using var broker = new BrokerProxy(infrastructure.RabbitMq);
        var runId = await system.CreateRunAsync(new
        {
            orders = Enumerable.Range(1, 6).Select(i => new { orderNumber = $"ORD-{i:D4}", targetStatus = "Cancelled" })
        });
        await system.StartWorkerAsync($"--ConnectionStrings:RabbitMq={broker.Uri}");
        await TestSystem.WaitAsync(
            () => system.QueryAsync(db => db.Jobs.AnyAsync(j => j.SaveAttemptedAt != null)), "the first save");

        broker.CutConnections();
        await TestSystem.WaitAsync(async () => (await system.GetRunAsync(runId)).Status == "Completed", "the run");

        Assert.InRange(system.Consumer.PeakRunning, 2, 3);
        Assert.All(system.PortalOrders.StoredSaves(), order => Assert.Equal(1, order.Value));
    }

    [Fact]
    public async Task Blocked_broker_does_not_block_the_api()
    {
        await using var broker = new BrokerProxy(infrastructure.RabbitMq);
        await using var system = await TestSystem.StartAsync(infrastructure, broker.Uri, []);
        await system.CreateRunAsync(new { count = 1 });

        broker.Block();
        var watch = Stopwatch.StartNew();
        var responses = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ =>
            system.Api.PostAsJsonAsync("/runs", new { count = 3 }))).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.All(responses, response => Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode));
        Assert.InRange(watch.Elapsed.TotalSeconds, 5, 15);

        broker.Unblock();
        await system.CreateRunAsync(new { count = 200 });
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"cookies":[{"name":1}]}""")]
    public async Task Broken_session_file_leads_to_a_new_login(string content)
    {
        await using var system = await TestSystem.StartAsync(infrastructure);
        await File.WriteAllTextAsync(system.StorageStatePath, content);
        await system.CreateRunAsync(Order("ORD-0001", "Shipped"));
        await system.StartWorkerAsync();
        await system.WaitForHandledAsync(1);

        Assert.Equal(JobStatus.Succeeded, await system.QueryAsync(db => db.Jobs.Select(j => j.Status).SingleAsync()));
        Assert.Equal(1, system.Session.Logins);
    }

    [Fact]
    public async Task Workers_that_share_a_session_file_can_log_in_at_the_same_time()
    {
        await using var system = await TestSystem.StartAsync(infrastructure);
        using var first = system.BuildWorker();
        using var second = system.BuildWorker();
        var sessions = new[] { first, second }.Select(w => w.Services.GetRequiredService<PortalSession>()).ToList();

        for (var i = 0; i < 15; i++)
        {
            await Task.WhenAll(sessions.Select(s => s.RefreshAsync(s.Logins, CancellationToken.None)));
        }

        var files = Directory.GetFiles(Path.GetTempPath(), Path.GetFileName(system.StorageStatePath) + "*");
        Assert.Equal([system.StorageStatePath], files); // no temporary files left
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(system.StorageStatePath));
        }
    }

    [Fact]
    public async Task Password_does_not_leak_when_the_login_form_is_broken()
    {
        await using var portal = WebApplication.Create(["--urls=http://127.0.0.1:0"]);
        // Playwright fails at once on this "field", and its message quotes the text it tried to type.
        portal.MapFallback(() => Results.Content("""
            <body data-testid="page-login">
              <label>Email <input></label>
              <div aria-label="Password">Down for maintenance</div>
            </body>
            """, "text/html"));
        await portal.StartAsync();
        var steps = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "PortalSync",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = steps.Enqueue
        };
        ActivitySource.AddActivityListener(listener);

        await using var system = await TestSystem.StartAsync(infrastructure);
        var runId = await system.CreateRunAsync(Order("ORD-0001", "Shipped"));
        await system.StartWorkerAsync($"--Portal:BaseUrl={portal.Urls.Single()}");
        await system.WaitForHandledAsync(1);

        Assert.Contains(steps, step => step is { OperationName: "log in", Status: ActivityStatusCode.Error });
        Assert.All(steps, step => Assert.DoesNotContain(TestSystem.Password,
            $"{step.StatusDescription} {string.Join(' ', step.TagObjects)} {string.Join(' ', step.Events.SelectMany(e => e.Tags))}"));

        Assert.DoesNotContain(TestSystem.Password, await system.Api.GetStringAsync($"/runs/{runId}"));
        Assert.Equal(ErrorType.LayoutChanged, Assert.Single((await system.GetRunAsync(runId)).FailedJobs).ErrorType);

        // The worker logs the whole exception.
        var error = await Assert.ThrowsAsync<PortalException>(() => system.Session.RefreshAsync(0, CancellationToken.None));
        Assert.DoesNotContain(TestSystem.Password, error.ToString());
    }

    [Fact]
    public async Task Database_error_right_before_the_save_does_not_fail_the_job()
    {
        await using var system = await TestSystem.StartAsync(infrastructure);
        // Only the first try to store SaveAttemptedAt fails. A sequence keeps counting after a rollback.
        await system.QueryAsync(db => db.Database.ExecuteSqlRawAsync("""
            CREATE SEQUENCE tries;
            CREATE FUNCTION fail_once() RETURNS trigger LANGUAGE plpgsql AS
              $$ BEGIN IF nextval('tries') = 1 THEN RAISE 'database trouble'; END IF; RETURN NEW; END $$;
            CREATE TRIGGER fail_once BEFORE UPDATE ON "Jobs" FOR EACH ROW
              WHEN (OLD."SaveAttemptedAt" IS NULL AND NEW."SaveAttemptedAt" IS NOT NULL) EXECUTE FUNCTION fail_once();
            """));
        await system.CreateRunAsync(Order("ORD-0001", "Shipped"));
        await system.StartWorkerAsync(); // a claim lasts 3 minutes, longer than this test waits
        await system.WaitForHandledAsync(1);

        Assert.Equal(JobStatus.Succeeded, await system.QueryAsync(db => db.Jobs.Select(j => j.Status).SingleAsync()));
        Assert.Equal(1, system.PortalOrders.StoredSaves()["ORD-0001"]);
    }

    [Fact]
    public async Task Job_survives_a_crashed_browser()
    {
        await using var system = await TestSystem.StartAsync(infrastructure, "--Chaos:DelayMs=300");
        await system.CreateRunAsync(Order("ORD-0001", "Shipped"));
        await system.StartWorkerAsync("--Worker:RetryDelaySeconds=0.1");
        await TestSystem.WaitAsync(() => Task.FromResult(system.Session.Logins == 1), "the login");

        await (await system.Browsers.GetAsync(CancellationToken.None)).CloseAsync();
        await system.WaitForHandledAsync(1);

        var job = await system.QueryAsync(db => db.Jobs.SingleAsync());
        Assert.Equal((JobStatus.Succeeded, 2), (job.Status, job.Attempts));
        Assert.Empty(system.TraceFiles()); // the first attempt left one, the second succeeded
    }

    [Fact]
    public async Task Browser_that_dies_while_the_session_is_restored_does_not_cost_the_session()
    {
        await using var system = await TestSystem.StartAsync(infrastructure);
        await system.StartWorkerAsync();
        await system.CreateRunAsync(Order("ORD-0001", "Shipped"));
        await system.WaitForHandledAsync(1);

        for (var i = 0; i < 30; i++) // the browser dies at a different moment each time
        {
            var closing = (await system.Browsers.GetAsync(CancellationToken.None)).CloseAsync();
            try
            {
                var (context, _) = await system.Session.OpenContextAsync(CancellationToken.None);
                Assert.NotEmpty(await context.CookiesAsync()); // never a context without the login
                await context.CloseAsync();
            }
            catch (PlaywrightException e)
            {
                Assert.Equal(ErrorType.Transient, PortalErrors.Classify(e)); // tried again
            }

            await closing;
        }
    }

    [Fact]
    public async Task Jobs_survive_a_crashed_playwright_driver()
    {
        await using var system = await TestSystem.StartAsync(infrastructure);
        await system.StartWorkerAsync("--Worker:RetryDelaySeconds=0.1");
        await system.CreateRunAsync(Order("ORD-0001", "Shipped"));
        await system.WaitForHandledAsync(1);

        // Only the driver of this test run: other programs use node too.
        var drivers = Process.GetProcessesByName("node").Concat(Process.GetProcessesByName("node-MainThread"))
            .Where(p => p.MainModule?.FileName.StartsWith(AppContext.BaseDirectory) == true).ToList();
        Assert.NotEmpty(drivers);
        drivers.ForEach(driver => driver.Kill());

        await system.CreateRunAsync(Order("ORD-0002", "Shipped"));
        await system.WaitForHandledAsync(2);
        Assert.Equal(2, await system.QueryAsync(db => db.Jobs.CountAsync(j => j.Status == JobStatus.Succeeded)));
    }

    [Theory]
    [InlineData("search")]
    [InlineData("edit")]
    public async Task Page_that_is_slow_after_a_click_is_tried_again(string slowPage)
    {
        var stuck = false; // only the first request for the slow page
        await using var portal = WebApplication.Create(["--urls=http://127.0.0.1:0"]);
        portal.MapGet("/orders", async (string? number, CancellationToken ct) =>
        {
            if (number is not null && slowPage == "search" && !stuck)
            {
                stuck = true;
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
            }

            var order = number is null ? "" : $"""
                <span data-testid="order-status">{(stuck ? "Shipped" : "New")}</span> <a href="/edit">Edit</a>
                """;
            return Results.Content($"""
                <body data-testid="page-orders">
                  <form><label>Order number <input name="number"></label><button>Search</button></form>{order}
                </body>
                """, "text/html");
        });
        portal.MapGet("/edit", async (CancellationToken ct) =>
        {
            stuck = true;
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
        });
        await portal.StartAsync();

        await using var system = await TestSystem.StartAsync(infrastructure);
        await system.CreateRunAsync(Order("ORD-0001", "Shipped"));
        await system.StartWorkerAsync(
            $"--Portal:BaseUrl={portal.Urls.Single()}", "--Worker:PageTimeoutSeconds=2", "--Worker:RetryDelaySeconds=0.1");
        await system.WaitForHandledAsync(1);

        Assert.True(stuck);
        var job = await system.QueryAsync(db => db.Jobs.SingleAsync());
        Assert.Equal((JobStatus.Skipped, 2), (job.Status, job.Attempts));
    }

    [Fact]
    public async Task Job_that_runs_out_of_time_leaves_a_private_trace()
    {
        await using var system = await TestSystem.StartAsync(infrastructure);
        await system.StartWorkerAsync("--Worker:JobTimeoutSeconds=5");
        // Log in first. Otherwise the trace saved before the login would hide a missing one.
        await system.CreateRunAsync(Order("ORD-0002", "New"));
        await system.WaitForHandledAsync(1);
        Assert.Equal(1, system.Session.Logins);

        await system.SetChaosAsync(new { delayMs = 3000 });
        var runId = await system.CreateRunAsync(Order("../../ORD-0001", "Shipped"));
        await system.WaitForHandledAsync(2);

        var failed = Assert.Single((await system.GetRunAsync(runId)).FailedJobs);
        Assert.Equal((ErrorType.Transient, "The job took too long."), (failed.ErrorType, failed.LastError));
        Assert.Equal(Path.Combine(system.TracesPath, $"{runId}", $"{failed.Id}.zip"), failed.TracePath);
        using var trace = await ZipFile.OpenReadAsync(failed.TracePath!); // a complete file
        Assert.Contains(trace.Entries, entry => entry.Name.EndsWith(".trace"));
        Assert.True(File.Exists(Path.ChangeExtension(failed.TracePath, ".png")));
        if (!OperatingSystem.IsWindows())
        {
            var user = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            Assert.Equal(user, File.GetUnixFileMode(system.TracesPath));
            Assert.Equal(user, File.GetUnixFileMode(Path.GetDirectoryName(failed.TracePath)!));
        }
    }

    [Fact]
    public async Task Failure_before_recording_starts_does_not_show_an_older_trace()
    {
        await using var system = await TestSystem.StartAsync(infrastructure);
        var runId = await system.CreateRunAsync(Order("ORD-9999", "Shipped"));
        await system.StartWorkerAsync();
        await system.WaitForHandledAsync(1);
        var failed = Assert.Single((await system.GetRunAsync(runId)).FailedJobs);
        Assert.NotNull(failed.TracePath);

        await system.Browsers.DisposeAsync(); // no browser, so nothing to record
        Assert.Equal(HttpStatusCode.Accepted, await system.RetryAsync(failed.Id));
        await system.WaitForHandledAsync(2);

        failed = Assert.Single((await system.GetRunAsync(runId)).FailedJobs);
        Assert.Equal(ErrorType.Unexpected, failed.ErrorType);
        Assert.Null(failed.TracePath);
    }

    private static object Order(string orderNumber, string targetStatus) =>
        new { orders = new[] { new { orderNumber, targetStatus } } };
}
