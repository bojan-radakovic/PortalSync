using Data;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace Integration.Tests;

/// <summary>Changed pages, the circuit breaker and the kill switch.</summary>
[Collection(InfrastructureCollection.Name)]
public sealed class PauseTests(Infrastructure infrastructure)
{
    private static readonly string[] Fast =
        ["--Worker:PageTimeoutSeconds=1", "--Worker:PauseCheckSeconds=1", "--Worker:RetryDelaySeconds=0.1"];

    [Fact]
    public async Task Changed_form_pauses_the_portal_and_the_run_can_be_finished_later()
    {
        await using var system = await TestSystem.StartAsync(infrastructure, "--Chaos:LayoutVersion=2");
        var runId = await system.CreateRunAsync(new { count = 50 });
        await system.StartWorkerAsync(Fast);
        await TestSystem.WaitAsync(async () => (await system.GetPortalAsync()).IsPaused, "the pause");
        await Task.Delay(2000); // jobs that had already started may still fail

        var run = await system.GetRunAsync(runId);
        Assert.InRange(run.FailedJobs.Count, 3, 5); // the third failure pauses, two more may be running
        Assert.Equal(50 - run.FailedJobs.Count, run.Counts[JobStatus.Pending]);
        Assert.All(run.FailedJobs, job =>
        {
            Assert.Equal(ErrorType.LayoutChanged, job.ErrorType);
            Assert.Contains("Order number", job.LastError);
            Assert.True(File.Exists(job.TracePath));
        });

        await system.SetChaosAsync(new { layoutVersion = 1 });
        var portal = await system.PostPortalAsync("resume");
        Assert.Equal((false, null, 0), (portal.IsPaused, portal.PausedUntil, portal.ConsecutiveLayoutFailures));
        await WaitForStatusAsync(system, runId, "CompletedWithErrors");

        foreach (var job in run.FailedJobs)
        {
            await system.RetryAsync(job.Id);
        }

        await WaitForStatusAsync(system, runId, "Completed");
        Assert.All(system.PortalOrders.StoredSaves(), order => Assert.Equal(1, order.Value));
    }

    [Fact]
    public async Task After_a_pause_one_job_at_a_time_tests_the_portal()
    {
        await using var system = await TestSystem.StartAsync(infrastructure, "--Chaos:LayoutVersion=2");
        var runId = await system.CreateRunAsync(new { count = 40 });
        await system.StartWorkerAsync([.. Fast, "--Worker:LayoutPauseSeconds=3"]);
        await TestSystem.WaitAsync(async () => (await system.GetPortalAsync()).IsPaused, "the pause");
        await Task.Delay(1500);
        var failed = (await system.GetRunAsync(runId)).FailedJobs.Count;

        for (var trial = 1; trial <= 2; trial++)
        {
            await TestSystem.WaitAsync(
                async () => (await system.GetRunAsync(runId)).FailedJobs.Count > failed, $"trial {trial}");
            await Task.Delay(1000); // a second job would fail in this time too
            Assert.Equal(++failed, (await system.GetRunAsync(runId)).FailedJobs.Count);
        }

        // The form is back: the next trial ends the pause without any help.
        await system.SetChaosAsync(new { layoutVersion = 1 });
        await WaitForStatusAsync(system, runId, "CompletedWithErrors");
        Assert.InRange((await system.GetRunAsync(runId)).FailedJobs.Count, failed, failed + 1);
        Assert.Equal(0, (await system.GetPortalAsync()).ConsecutiveLayoutFailures);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // a trial lasts as long as a claim, 3 minutes, if nobody ends it
    public async Task Trial_without_a_clear_result_makes_room_for_the_next_one(bool databaseTrouble)
    {
        await using var system = await TestSystem.StartAsync(infrastructure);
        await system.QueryAsync(db => db.PortalStates.ExecuteUpdateAsync(set => set
            .SetProperty(s => s.IsPaused, true)
            .SetProperty(s => s.PausedUntil, DateTimeOffset.UtcNow.AddSeconds(-1))
            .SetProperty(s => s.ConsecutiveLayoutFailures, 3)));
        if (databaseTrouble)
        {
            // The first save attempt and the first try to end a trial fail.
            await system.QueryAsync(db => db.Database.ExecuteSqlRawAsync("""
                CREATE SEQUENCE saves;
                CREATE SEQUENCE ends;
                CREATE FUNCTION fail_once() RETURNS trigger LANGUAGE plpgsql AS
                  $$ BEGIN IF nextval(TG_ARGV[0]::regclass) = 1 THEN RAISE 'database trouble'; END IF; RETURN NEW; END $$;
                CREATE TRIGGER fail_save BEFORE UPDATE ON "Jobs" FOR EACH ROW
                  WHEN (OLD."SaveAttemptedAt" IS NULL AND NEW."SaveAttemptedAt" IS NOT NULL) EXECUTE FUNCTION fail_once('saves');
                CREATE TRIGGER fail_end BEFORE UPDATE ON "PortalStates" FOR EACH ROW
                  WHEN (NEW."PausedUntil" < OLD."PausedUntil") EXECUTE FUNCTION fail_once('ends');
                """));
        }

        var runId = await system.CreateRunAsync(new
        {
            orders = new[]
            {
                new { orderNumber = "ORD-9999", targetStatus = "Shipped" }, // does not exist: says nothing about the pages
                new { orderNumber = "ORD-0001", targetStatus = "Shipped" }
            }
        });
        await system.StartWorkerAsync([.. Fast, "--Worker:MaxParallelJobs=1"]);
        await WaitForStatusAsync(system, runId, "CompletedWithErrors");

        Assert.Equal(ErrorType.OrderNotFound, Assert.Single((await system.GetRunAsync(runId)).FailedJobs).ErrorType);
        Assert.Equal(1, system.PortalOrders.StoredSaves()["ORD-0001"]);
        await TestSystem.WaitAsync(async () => await system.CountDeadLettersAsync() == 1, "the dead letter");
        var portal = await system.GetPortalAsync();
        Assert.Equal((false, 0), (portal.IsPaused, portal.ConsecutiveLayoutFailures));
    }

    [Fact]
    public async Task Pause_made_by_hand_holds_the_jobs_until_a_resume()
    {
        await using var system = await TestSystem.StartAsync(infrastructure, "--Chaos:DelayMs=200");
        var runId = await system.CreateRunAsync(new { count = 20 });
        await system.StartWorkerAsync([.. Fast, "--Worker:SweepSeconds=1", "--Worker:StuckAfterSeconds=1"]);
        await system.WaitForHandledAsync(1);

        var portal = await system.PostPortalAsync("pause");
        Assert.Equal((true, null), (portal.IsPaused, portal.PausedUntil));
        await TestSystem.WaitAsync(async () => await system.CountConsumersAsync() == 0, "the consumer to stop");
        var before = await system.GetRunAsync(runId);
        Assert.False(before.Counts.ContainsKey(JobStatus.InProgress)); // started jobs were finished
        var waiting = await system.CountMessagesAsync();

        await Task.Delay(3000);
        Assert.Equal(before.Counts, (await system.GetRunAsync(runId)).Counts);
        Assert.Equal(waiting, await system.CountMessagesAsync()); // the sweeper rests too

        await system.PostPortalAsync("resume");
        await WaitForStatusAsync(system, runId, "Completed");
        Assert.All(system.PortalOrders.StoredSaves(), order => Assert.Equal(1, order.Value));
    }

    [Fact]
    public async Task Slow_portal_is_never_a_changed_form()
    {
        await using var system = await TestSystem.StartAsync(infrastructure, "--Chaos:DelayMs=1500");
        var runId = await system.CreateRunAsync(new { count = 6 });
        await system.StartWorkerAsync(Fast);
        await system.WaitForHandledAsync(6);

        Assert.All((await system.GetRunAsync(runId)).FailedJobs, job => Assert.Equal(ErrorType.Transient, job.ErrorType));
        var portal = await system.GetPortalAsync();
        Assert.Equal((false, 0), (portal.IsPaused, portal.ConsecutiveLayoutFailures));
    }

    [Theory]
    [InlineData("page-orders")]
    [InlineData("page-login")] // the login form can change too
    public async Task Page_without_its_controls_has_changed(string marker)
    {
        await using var portal = WebApplication.Create(["--urls=http://127.0.0.1:0"]);
        portal.MapFallback(() => Results.Content($"<body data-testid='{marker}'></body>", "text/html"));
        await AssertFailureAsync(portal, ErrorType.LayoutChanged, layoutFailures: 1);
    }

    private const string StatusField = """
        <label for="s">Status</label><select id="s"><option>New</option><option>Shipped</option></select>
        """;

    private const string SaveButton = "<button>Save</button>";

    [Theory]
    [InlineData("""<label for="s">Status</label><select id="s"><option>Dispatched</option></select>""" + SaveButton)]
    [InlineData("""<label for="s">Status</label><select id="s" disabled><option>Shipped</option></select>""" + SaveButton)]
    [InlineData("""<label for="s">Status</label><input id="s">""" + SaveButton)]
    [InlineData(StatusField + """<label for="t">Status</label><input id="t">""" + SaveButton)]
    [InlineData(StatusField + "<button disabled>Save</button>")]
    [InlineData(StatusField + SaveButton + SaveButton)]
    public async Task Control_that_cannot_be_used_means_a_changed_form(string form)
    {
        await using var portal = PortalWithEditForm(form);
        await AssertFailureAsync(portal, ErrorType.LayoutChanged, layoutFailures: 1);
    }

    [Fact]
    public async Task Extra_controls_with_similar_names_do_no_harm()
    {
        await using var portal = PortalWithEditForm(
            StatusField + """<label for="n">Status note</label><input id="n"><button>Save draft</button>""" + SaveButton);
        await portal.StartAsync();
        await using var system = await TestSystem.StartAsync(infrastructure);
        await system.CreateRunAsync(new { orders = new[] { new { orderNumber = "ORD-0001", targetStatus = "Shipped" } } });
        await system.StartWorkerAsync([.. Fast, $"--Portal:BaseUrl={portal.Urls.Single()}"]);
        await system.WaitForHandledAsync(1);

        var job = await system.QueryAsync(db => db.Jobs.SingleAsync());
        Assert.Equal((JobStatus.Succeeded, "CNF-1"), (job.Status, job.ConfirmationId));
    }

    private static WebApplication PortalWithEditForm(string form)
    {
        var portal = WebApplication.Create(["--urls=http://127.0.0.1:0"]);
        portal.MapGet("/orders", (string? number) => Page("page-orders", """
            <form><label for="o">Order number</label><input id="o" name="number"><button>Search</button></form>
            """ + (number is null ? "" : """<span data-testid="order-status">New</span> <a href="/edit">Edit</a>""")));
        portal.MapGet("/edit", () => Page("page-order-edit", $"""<form method="post">{form}</form>"""));
        portal.MapPost("/edit", () => Page("page-confirmation", """<b data-testid="confirmation-id">CNF-1</b>"""));
        return portal;

        static IResult Page(string marker, string content) =>
            Results.Content($"""<body data-testid="{marker}">{content}</body>""", "text/html");
    }

    [Fact]
    public async Task Half_a_page_after_a_click_is_slow_and_not_changed()
    {
        await using var portal = WebApplication.Create(["--urls=http://127.0.0.1:0"]);
        portal.MapGet("/orders", async (HttpContext context, string? number) =>
        {
            context.Response.ContentType = "text/html";
            if (number is null)
            {
                await context.Response.WriteAsync("""
                    <body data-testid="page-orders">
                      <form><label>Order number <input name="number"></label><button>Search</button></form>
                    </body>
                    """);
                return;
            }

            // The marker is there, the Edit link is still on its way.
            await context.Response.WriteAsync("""<body><span data-testid="order-status">New</span>""");
            await context.Response.Body.FlushAsync();
            await Task.Delay(TimeSpan.FromSeconds(30), context.RequestAborted);
        });
        await AssertFailureAsync(portal, ErrorType.Transient, layoutFailures: 0);
    }

    private async Task AssertFailureAsync(WebApplication portal, ErrorType expected, int layoutFailures)
    {
        await portal.StartAsync();
        await using var system = await TestSystem.StartAsync(infrastructure);
        var runId = await system.CreateRunAsync(new { orders = new[] { new { orderNumber = "ORD-0001", targetStatus = "Shipped" } } });
        await system.StartWorkerAsync([.. Fast, $"--Portal:BaseUrl={portal.Urls.Single()}"]);
        await system.WaitForHandledAsync(1);

        Assert.Equal(expected, Assert.Single((await system.GetRunAsync(runId)).FailedJobs).ErrorType);
        Assert.Equal(layoutFailures, (await system.GetPortalAsync()).ConsecutiveLayoutFailures);
    }

    [Fact]
    public async Task Breaker_counts_pauses_and_respects_a_pause_made_by_hand()
    {
        await using var system = await TestSystem.StartAsync(infrastructure);
        var later = JobClaims.EndOfClaim(TimeSpan.FromMinutes(5));

        Assert.False(await FailAsync());
        Assert.False(await FailAsync());
        await SaveAsync(trial: null);
        Assert.Equal(0, (await system.GetPortalAsync()).ConsecutiveLayoutFailures); // a save starts the count again

        // Parallel failures are all counted.
        Assert.Contains(true, await Task.WhenAll(FailAsync(), FailAsync(), FailAsync()));
        var portal = await system.GetPortalAsync();
        Assert.Equal((true, later, 3), (portal.IsPaused, portal.PausedUntil, portal.ConsecutiveLayoutFailures));
        await SaveAsync(trial: null); // of a job that had started before the pause
        Assert.True((await system.GetPortalAsync()).IsPaused);

        await system.PostPortalAsync("pause");
        Assert.False(await FailAsync());
        portal = await system.GetPortalAsync();
        Assert.Equal((true, null), (portal.IsPaused, portal.PausedUntil)); // not shortened to 5 minutes

        // The breaker's pause ran out: one trial wins, and only that one can end the pause.
        await system.PostPortalAsync("resume");
        await Task.WhenAll(FailAsync(), FailAsync(), FailAsync());
        await system.QueryAsync(db => db.PortalStates.ExecuteUpdateAsync(
            set => set.SetProperty(s => s.PausedUntil, DateTimeOffset.UtcNow.AddSeconds(-1))));
        var trials = Enumerable.Range(1, 5).Select(i => later.AddSeconds(i)).ToList();
        var won = await Task.WhenAll(trials.Select(until => system.QueryAsync(db => db.TryStartTrialAsync(until))));
        var trial = trials[Array.IndexOf(won, Assert.Single(won, w => w))];
        await SaveAsync(trial.AddSeconds(10));
        Assert.True((await system.GetPortalAsync()).IsPaused);
        await SaveAsync(trial);
        Assert.False((await system.GetPortalAsync()).IsPaused);

        Task<bool> FailAsync() => system.QueryAsync(db => db.RecordLayoutFailureAsync(3, later));
        Task SaveAsync(DateTimeOffset? trial) => system.QueryAsync(async db =>
        {
            await db.RecordSaveAsync(trial);
            return true;
        });
    }

    private static Task WaitForStatusAsync(TestSystem system, Guid runId, string status) =>
        TestSystem.WaitAsync(async () => (await system.GetRunAsync(runId)).Status == status, $"the run to be {status}");
}
