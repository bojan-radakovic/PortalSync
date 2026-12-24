using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace E2E.Tests;

/// <summary>
/// The images and the Compose file together, seen from outside: only HTTP and the traces folder.
/// Details are covered by the integration tests. Start it with scripts/e2e.sh.
/// </summary>
public sealed class SystemTests : IAsyncLifetime
{
    private readonly HttpClient _api = new() { BaseAddress = new Uri(Setting("E2E_API")) };
    private readonly HttpClient _portal = new() { BaseAddress = new Uri(Setting("E2E_PORTAL")) };
    private readonly HttpClient _telemetry = new() { BaseAddress = new Uri(Setting("E2E_TELEMETRY")) };

    public async Task InitializeAsync()
    {
        _api.DefaultRequestHeaders.Host = "localhost"; // as on the host: the Api refuses other names
        await SetLayoutAsync(1);
        await PostAsync(_api, "/portal/resume");
    }

    public Task DisposeAsync()
    {
        _api.Dispose();
        _portal.Dispose();
        _telemetry.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Run_completes_and_saves_every_changed_order_once()
    {
        var runId = await StartRunAsync(new { count = 50 });
        var run = await WaitForRunAsync(runId, r => Status(r) != "Running");

        Assert.Equal("Completed", Status(run));
        Assert.Equal(50, Count(run, "Succeeded") + Count(run, "Skipped"));
        var saves = (await _portal.GetFromJsonAsync<JsonElement>("/chaos")).GetProperty("storedSaves").EnumerateObject().ToList();
        Assert.Equal(Count(run, "Succeeded"), saves.Count);
        Assert.All(saves, order => Assert.Equal(1, order.Value.GetInt32()));

        // One trace follows a job through the Api, the queue and the worker.
        var jobs = await _api.GetFromJsonAsync<JsonElement>($"/jobs?runId={runId}&status=Succeeded&pageSize=1");
        var job = await _api.GetFromJsonAsync<JsonElement>($"/jobs/{jobs.GetProperty("items")[0].GetProperty("id").GetString()}");
        var traceId = job.GetProperty("timelineUrl").GetString()!.Split('/')[^1];
        List<string> steps = [];
        await WaitAsync(async () => (steps = await GetStepsAsync(traceId)).Contains("worker: update order"), "the timeline");
        Assert.Contains("api: queue job", steps);
        Assert.Contains("worker: save", steps);
    }

    [Fact]
    public async Task Changed_form_pauses_the_portal_until_it_is_fixed()
    {
        await SetLayoutAsync(2);
        var runId = await StartRunAsync(new { count = 20 });
        await WaitAsync(async () => (await _api.GetFromJsonAsync<JsonElement>("/portal")).GetProperty("isPaused").GetBoolean(), "the pause");
        var run = await WaitForRunAsync(runId, r => Count(r, "InProgress") == 0);

        var failed = run.GetProperty("failedJobs").EnumerateArray().ToList();
        Assert.Equal(20 - failed.Count, Count(run, "Pending"));
        Assert.All(failed, job =>
        {
            Assert.Equal("LayoutChanged", job.GetProperty("errorType").GetString());
            // The path in the answer is the path on the host, from the root of the repository.
            var trace = Path.Combine(Setting("E2E_ROOT"), job.GetProperty("tracePath").GetString()!);
            Assert.True(File.Exists(trace), $"{trace} is missing.");
        });

        // The page and the files behind it: the Api must be allowed to read what the worker wrote.
        Assert.Contains("<title>PortalSync</title>", await _api.GetStringAsync("/"));
        var files = $"/jobs/{failed[0].GetProperty("id").GetString()}";
        Assert.NotEmpty(await _api.GetByteArrayAsync($"{files}/trace"));
        Assert.NotEmpty(await _api.GetByteArrayAsync($"{files}/screenshot"));

        await SetLayoutAsync(1);
        await PostAsync(_api, "/portal/resume");
        run = await WaitForRunAsync(runId, r => Status(r) != "Running");
        Assert.Equal("CompletedWithErrors", Status(run));

        // Only one: a job that succeeds deletes its trace, and scripts/e2e.sh checks the ones that are left.
        await PostAsync(_api, $"/jobs/{failed[0].GetProperty("id").GetString()}/retry");
        run = await WaitForRunAsync(runId, r => Status(r) != "Running");
        Assert.Equal(failed.Count - 1, Count(run, "Failed"));
    }

    /// <summary>The steps that the telemetry dashboard shows for one trace, as "service: step".</summary>
    private async Task<List<string>> GetStepsAsync(string traceId)
    {
        var telemetry = await _telemetry.GetFromJsonAsync<JsonElement>("/api/telemetry/spans?limit=10000");
        return [..
            from resource in telemetry.GetProperty("data").GetProperty("resourceSpans").EnumerateArray()
            let service = resource.GetProperty("resource").GetProperty("attributes").EnumerateArray()
                .First(a => a.GetProperty("key").GetString() == "service.name").GetProperty("value").GetProperty("stringValue")
            from scope in resource.GetProperty("scopeSpans").EnumerateArray()
            from span in scope.GetProperty("spans").EnumerateArray()
            where span.GetProperty("traceId").GetString() == traceId
            select $"{service}: {span.GetProperty("name")}"];
    }

    [Fact]
    public async Task Api_and_telemetry_answer_only_under_the_names_of_this_computer()
    {
        Assert.Equal(HttpStatusCode.OK, await GetAsync(_api, "/jobs", "localhost:5081"));
        Assert.Equal(HttpStatusCode.BadRequest, await GetAsync(_api, "/jobs", "attacker.example"));
        Assert.Equal(HttpStatusCode.OK, await GetAsync(_telemetry, "/api/telemetry/logs", "localhost:18888"));
        Assert.Equal(HttpStatusCode.BadRequest, await GetAsync(_telemetry, "/api/telemetry/logs", "attacker.example:18888"));

        static async Task<HttpStatusCode> GetAsync(HttpClient client, string path, string host)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path) { Headers = { Host = host } };
            using var response = await client.SendAsync(request);
            return response.StatusCode;
        }
    }

    private async Task<string> StartRunAsync(object request)
    {
        using var response = await _api.PostAsJsonAsync("/runs", request);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
    }

    private async Task<JsonElement> WaitForRunAsync(string runId, Func<JsonElement, bool> condition)
    {
        JsonElement run = default;
        await WaitAsync(async () => condition(run = await _api.GetFromJsonAsync<JsonElement>($"/runs/{runId}")), $"run {runId}");
        return run;
    }

    private static async Task WaitAsync(Func<Task<bool>> condition, string what)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        while (!await condition())
        {
            Assert.False(timeout.IsCancellationRequested, $"Timed out waiting for {what}.");
            await Task.Delay(500);
        }
    }

    private Task SetLayoutAsync(int version) => PostAsync(_portal, "/chaos", new { layoutVersion = version });

    private static async Task PostAsync(HttpClient client, string path, object? body = null)
    {
        using var response = await client.PostAsJsonAsync(path, body ?? new { });
        response.EnsureSuccessStatusCode();
    }

    private static string Status(JsonElement run) => run.GetProperty("status").GetString()!;

    private static int Count(JsonElement run, string status) =>
        run.GetProperty("counts").TryGetProperty(status, out var count) ? count.GetInt32() : 0;

    private static string Setting(string name) =>
        Environment.GetEnvironmentVariable(name)
            ?? throw new InvalidOperationException($"{name} is not set. Run these tests with scripts/e2e.sh.");
}
