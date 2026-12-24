using System.Net;
using System.Net.Http.Json;
using Api;
using Data;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Integration.Tests;

/// <summary>The list of jobs and the page that shows it, used as a person would use them.</summary>
[Collection(InfrastructureCollection.Name)]
public sealed class DashboardTests(Infrastructure infrastructure)
{
    [Fact]
    public async Task Jobs_are_found_by_any_part_of_their_order_or_id()
    {
        await using var system = await TestSystem.StartAsync(infrastructure);
        var first = await system.CreateRunAsync(Orders("ORD-0001", "ORD-0012", "50%_OFF\\X"));
        var second = await system.CreateRunAsync(Orders("ORD-0001"));

        Assert.Equal(4, (await SearchAsync(system, "")).Total);
        Assert.Equal(["ORD-0001", "ORD-0001", "ORD-0012"], await FindAsync(system, "search=ord-00"));
        Assert.Equal(["ORD-0012"], await FindAsync(system, "search=%20012%20"));
        Assert.Equal(["ORD-0001"], await FindAsync(system, $"search=0001&runId={second}"));

        // Characters with a meaning in a LIKE pattern are only text here.
        foreach (var text in new[] { "%", "_", "\\", "50%_off\\x" })
        {
            Assert.Equal(["50%_OFF\\X"], await FindAsync(system, $"search={Uri.EscapeDataString(text)}"));
        }

        var job = Assert.Single((await SearchAsync(system, "search=0012")).Items);
        Assert.Equal(first, job.RunId);
        Assert.Equal(job.Id, Assert.Single((await SearchAsync(system, $"search={job.Id.ToString()[20..]}")).Items).Id);
        Assert.Equal(4, (await SearchAsync(system, "status=Pending")).Total);
        Assert.Equal(0, (await SearchAsync(system, "status=Failed")).Total);

        await system.QueryAsync(async db =>
        {
            (await db.Jobs.FindAsync(job.Id))!.ConfirmationId = "CNF-ABC123";
            return await db.SaveChangesAsync();
        });
        Assert.Equal(["ORD-0012"], await FindAsync(system, "search=cnf-abc"));
    }

    [Fact]
    public async Task Pages_hold_every_job_once_newest_run_first()
    {
        await using var system = await TestSystem.StartAsync(infrastructure);
        await system.CreateRunAsync(new { count = 30 });
        await Task.Delay(5); // ids start with the time, in milliseconds
        var newest = await system.CreateRunAsync(new { count = 15 });

        var pages = new List<JobSummary>();
        for (var page = 1; page <= 3; page++)
        {
            pages.AddRange((await SearchAsync(system, $"page={page}&pageSize=20")).Items);
        }

        Assert.Equal(45, pages.DistinctBy(j => j.Id).Count());
        Assert.All(pages.Take(15), job => Assert.Equal(newest, job.RunId));
        Assert.Empty((await SearchAsync(system, "page=1000000&pageSize=100")).Items);

        var runs = await system.Api.GetFromJsonAsync<List<RunSummary>>("/runs", TestSystem.Json);
        Assert.Equal([15, 30], runs!.Select(r => r.Counts[JobStatus.Pending]));

        foreach (var wrong in new[] { "page=0", "pageSize=0", "pageSize=101", "status=Nothing", $"search={new string('x', 101)}" })
        {
            using var response = await system.Api.GetAsync($"/jobs?{wrong}");
            Assert.Equal((wrong, HttpStatusCode.BadRequest), (wrong, response.StatusCode));
        }
    }

    [Fact]
    public async Task Person_sees_a_changed_form_and_finishes_the_run_from_the_page()
    {
        await using var system = await TestSystem.StartAsync(infrastructure);
        await system.StartWorkerAsync("--Worker:PageTimeoutSeconds=1", "--Worker:PauseCheckSeconds=1");
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync();
        var page = await browser.NewPageAsync();
        page.SetDefaultTimeout(30_000);
        SetDefaultExpectTimeout(30_000);
        var errors = new List<string>();
        page.PageError += (_, error) => errors.Add(error);
        page.Console += (_, message) =>
        {
            if (message.Type == "error")
            {
                errors.Add(message.Text);
            }
        };

        await page.GotoAsync(system.Api.BaseAddress!.ToString());
        await page.GetByRole(AriaRole.Button, new() { Name = "Changed form" }).ClickAsync();
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = "Changed form", Pressed = true })).ToBeVisibleAsync();
        await page.GetByLabel("Random order changes").FillAsync("40");
        await page.GetByRole(AriaRole.Button, new() { Name = "Start run" }).ClickAsync();
        await Expect(page.GetByText("Portal paused for")).ToBeVisibleAsync();

        await page.GetByLabel("Status", new() { Exact = true }).SelectOptionAsync("Failed");
        var failedJob = page.GetByRole(AriaRole.Row).Filter(new() { HasText = "Page changed" }).First;
        await failedJob.ClickAsync();
        var details = page.GetByRole(AriaRole.Dialog);
        await Expect(details).ToContainTextAsync("its field \"Order number\" cannot be used");
        await page.WaitForFunctionAsync("() => document.querySelector('#screenshot img').naturalWidth > 0");
        var trace = await page.RunAndWaitForDownloadAsync(() => details.GetByText("Download trace").ClickAsync());
        Assert.EndsWith(".zip", trace.SuggestedFilename);
        Assert.True(new FileInfo(await trace.PathAsync()).Length > 1000);
        var jobId = await details.Locator("dd[data-id='Job id']").TextContentAsync();
        await details.GetByRole(AriaRole.Button, new() { Name = "Close" }).ClickAsync();

        await page.GetByRole(AriaRole.Button, new() { Name = "Normal" }).ClickAsync();
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = "Normal", Pressed = true })).ToBeVisibleAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "Resume" }).ClickAsync();
        await Expect(page.Locator("#runs")).ToContainTextAsync("Completed with errors");

        await page.GetByLabel("Search jobs").FillAsync(jobId!);
        await Expect(page.Locator("#total")).ToHaveTextAsync("1 job");
        await page.GetByRole(AriaRole.Row).Last.ClickAsync();
        await details.GetByRole(AriaRole.Button, new() { Name = "Retry job" }).ClickAsync();
        await Expect(details.Locator("dd[data-id='Status']")).ToHaveTextAsync(new System.Text.RegularExpressions.Regex("Succeeded|Skipped"));
        await Expect(details.GetByText("Download trace")).ToBeHiddenAsync();
        using var gone = await system.Api.GetAsync($"/jobs/{jobId}/trace");
        Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
        Assert.Empty(errors);
    }

    [Fact]
    public async Task Order_number_is_shown_as_text_and_never_as_html()
    {
        await using var system = await TestSystem.StartAsync(infrastructure);
        const string order = "<IMG SRC=X ONERROR=DOCUMENT.TITLE=1>";
        await system.CreateRunAsync(Orders(order));
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync();
        var page = await browser.NewPageAsync();

        await page.GotoAsync(system.Api.BaseAddress!.ToString());
        await page.GetByRole(AriaRole.Button, new() { Name = order }).ClickAsync();

        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = order })).ToBeVisibleAsync();
        Assert.Equal(0, await page.Locator("img[src=X i]").CountAsync());
    }

    [Fact]
    public async Task Fast_clicks_on_previous_stop_at_the_first_page()
    {
        await using var system = await TestSystem.StartAsync(infrastructure);
        await system.CreateRunAsync(new { count = 30 });
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync();
        var page = await browser.NewPageAsync();

        await page.GotoAsync(system.Api.BaseAddress!.ToString());
        await page.GetByRole(AriaRole.Button, new() { Name = "Next" }).ClickAsync();
        await Expect(page.Locator("#page")).ToHaveTextAsync("Page 2 of 2");
        await page.EvaluateAsync("() => { const previous = document.getElementById('previous'); previous.click(); previous.click(); }");

        await Expect(page.Locator("#page")).ToHaveTextAsync("Page 1 of 2");
        await Expect(page.Locator("#message")).ToBeHiddenAsync();
    }

    [Fact]
    public async Task Page_works_while_the_portal_does_not_answer()
    {
        await using var system = await TestSystem.StartAsync(infrastructure);
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync();
        var page = await browser.NewPageAsync();
        await page.RouteAsync("**/demo/chaos", _ => Task.CompletedTask); // never answered

        await page.GotoAsync(system.Api.BaseAddress!.ToString());
        await page.GetByRole(AriaRole.Button, new() { Name = "Pause" }).ClickAsync();

        await Expect(page.Locator("#portal")).ToHaveTextAsync("Portal paused until you resume");
    }

    private static object Orders(params string[] numbers) =>
        new { orders = numbers.Select(n => new { orderNumber = n, targetStatus = "Shipped" }) };

    private static async Task<JobPage> SearchAsync(TestSystem system, string query) =>
        (await system.Api.GetFromJsonAsync<JobPage>($"/jobs?{query}", TestSystem.Json))!;

    private static async Task<IEnumerable<string>> FindAsync(TestSystem system, string query) =>
        (await SearchAsync(system, query)).Items.Select(j => j.OrderNumber).Order();
}
