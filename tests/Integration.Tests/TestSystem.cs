using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Api;
using Data;
using Data.Messaging;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using RabbitMQ.Client;
using VendorPortal;
using VendorPortal.Orders;
using Worker;

namespace Integration.Tests;

/// <summary>Portal and Api on real ports, with a new database and empty queues. The worker starts on demand.</summary>
public sealed class TestSystem : IAsyncDisposable
{
    private const string Email = "worker@portal.test";
    public const string Password = "integration-test";

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _postgres;
    private readonly string _rabbitMq;
    private readonly WebApplication _portal;
    private WebApplication _api = null!; // built once the address of the portal is known
    private IHost? _worker;

    private TestSystem(string postgres, string rabbitMq, string[] portalSettings)
    {
        _postgres = postgres;
        _rabbitMq = rabbitMq;
        _portal = PortalApp.Build([
            "--urls=http://127.0.0.1:0", $"--Portal:Email={Email}", $"--Portal:Password={Password}",
            "--Portal:SessionMinutes=10", .. portalSettings]);
    }

    public string StorageStatePath { get; } = Path.Combine(Path.GetTempPath(), $"portalsync-{Guid.NewGuid():N}.json");

    public string TracesPath { get; } = Path.Combine(KeptTraces ?? Path.GetTempPath(), $"portalsync-traces-{Guid.NewGuid():N}");

    /// <summary>Set in CI, which uploads the traces when a test fails.</summary>
    private static string? KeptTraces => Environment.GetEnvironmentVariable("TEST_TRACES");

    public HttpClient Api { get; } = new();

    public OrderStore PortalOrders => _portal.Services.GetRequiredService<OrderStore>();

    public JobConsumer Consumer => _worker!.Services.GetRequiredService<JobConsumer>();

    public BrowserHost Browsers => _worker!.Services.GetRequiredService<BrowserHost>();

    public PortalSession Session => _worker!.Services.GetRequiredService<PortalSession>();

    private string[] ConnectionStrings =>
        [$"--ConnectionStrings:Postgres={_postgres}", $"--ConnectionStrings:RabbitMq={_rabbitMq}"];

    /// <param name="portalSettings">Later settings win, so these can replace the usual ones.</param>
    public static Task<TestSystem> StartAsync(Infrastructure infrastructure, params string[] portalSettings) =>
        StartAsync(infrastructure, infrastructure.RabbitMq, portalSettings);

    public static async Task<TestSystem> StartAsync(
        Infrastructure infrastructure, string apiRabbitMq, string[] portalSettings)
    {
        var postgres = new NpgsqlConnectionStringBuilder(infrastructure.Postgres)
        {
            Database = $"test_{Guid.NewGuid():N}"
        };
        var system = new TestSystem(postgres.ConnectionString, infrastructure.RabbitMq, portalSettings);

        await system.WithChannelAsync(async channel =>
        {
            await JobTopology.DeclareAsync(channel);
            await channel.QueuePurgeAsync(JobTopology.Queue);
            return await channel.QueuePurgeAsync(JobTopology.DeadLetterQueue);
        });
        await system._portal.StartAsync();
        system._api = ApiApp.Build([
            "--urls=http://127.0.0.1:0", .. system.ConnectionStrings, $"--ConnectionStrings:RabbitMq={apiRabbitMq}",
            $"--Traces:Path={system.TracesPath}", $"--Demo:PortalUrl={system._portal.Urls.Single()}"]);
        await system._api.StartAsync();
        system.Api.BaseAddress = new Uri(system._api.Urls.Single());
        return system;
    }

    /// <summary>Later settings win, so <paramref name="settings"/> can replace the usual ones.</summary>
    public IHost BuildWorker(params string[] settings) => WorkerApp.Build([
        .. ConnectionStrings, $"--Portal:BaseUrl={_portal.Urls.Single()}", $"--Portal:Email={Email}",
        $"--Portal:Password={Password}", $"--Worker:StorageStatePath={StorageStatePath}",
        $"--Worker:TracesPath={TracesPath}", .. settings]);

    public async Task StartWorkerAsync(params string[] settings)
    {
        _worker = BuildWorker(settings);
        await _worker.StartAsync();
    }

    public async Task StopWorkerAsync()
    {
        if (_worker is not null)
        {
            await _worker.StopAsync();
            await ((IAsyncDisposable)_worker).DisposeAsync();
            _worker = null;
        }
    }

    public async Task<Guid> CreateRunAsync(object request)
    {
        using var response = await Api.PostAsJsonAsync("/runs", request, Json);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<RunCreated>(Json))!.Id;
    }

    public async Task<HttpStatusCode> RetryAsync(Guid jobId)
    {
        using var response = await Api.PostAsync($"/jobs/{jobId}/retry", null);
        return response.StatusCode;
    }

    public async Task<PortalDetails> GetPortalAsync() => (await Api.GetFromJsonAsync<PortalDetails>("/portal", Json))!;

    public async Task<PortalDetails> PostPortalAsync(string action)
    {
        using var response = await Api.PostAsync($"/portal/{action}", null);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<PortalDetails>(Json))!;
    }

    public async Task SetChaosAsync(object settings)
    {
        using var response = await Api.PostAsJsonAsync($"{_portal.Urls.Single()}/chaos", settings);
        response.EnsureSuccessStatusCode();
    }

    public async Task<RunDetails> GetRunAsync(Guid id) => (await Api.GetFromJsonAsync<RunDetails>($"/runs/{id}", Json))!;

    public Task PublishAsync(params Guid[] jobIds) =>
        _api.Services.GetRequiredService<JobPublisher>().PublishAsync(jobIds);

    public async Task<T> QueryAsync<T>(Func<PortalSyncDbContext, Task<T>> query)
    {
        await using var db = new PortalSyncDbContext(
            new DbContextOptionsBuilder<PortalSyncDbContext>().UseNpgsql(_postgres).Options);
        return await query(db);
    }

    public IReadOnlyList<string> TraceFiles() => Directory.Exists(TracesPath)
        ? Directory.GetFiles(TracesPath, "*", SearchOption.AllDirectories)
        : [];

    public Task<uint> CountDeadLettersAsync() =>
        WithChannelAsync(channel => channel.MessageCountAsync(JobTopology.DeadLetterQueue));

    /// <summary>Takes every message and disconnects without an answer, as a crashed worker does.</summary>
    public Task<int> CrashWithEveryMessageAsync() => WithChannelAsync(async channel =>
    {
        var messages = 0;
        while (await channel.BasicGetAsync(JobTopology.Queue, autoAck: false) is not null)
        {
            messages++;
        }

        return messages;
    });

    public Task<uint> DeleteQueueAsync() => WithChannelAsync(channel => channel.QueueDeleteAsync(JobTopology.Queue));

    public Task<uint> CountMessagesAsync() => WithChannelAsync(channel => channel.MessageCountAsync(JobTopology.Queue));

    public Task<uint> CountConsumersAsync() => WithChannelAsync(async channel =>
    {
        await JobTopology.DeclareAsync(channel);
        return await channel.ConsumerCountAsync(JobTopology.Queue);
    });

    /// <summary>Waits until the worker has answered this many messages, duplicates included.</summary>
    public Task WaitForHandledAsync(int messages) =>
        WaitAsync(() => Task.FromResult(Consumer.Handled >= messages), $"{messages} handled messages");

    public static async Task WaitAsync(Func<Task<bool>> condition, string what)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120)); // machines can be busy
        while (!await condition())
        {
            Assert.False(timeout.IsCancellationRequested, $"Timed out waiting for {what}.");
            await Task.Delay(100);
        }
    }

    private async Task<T> WithChannelAsync<T>(Func<IChannel, Task<T>> action)
    {
        await using var connection = await new ConnectionFactory { Uri = new Uri(_rabbitMq) }.CreateConnectionAsync();
        await using var channel = await connection.CreateChannelAsync();
        return await action(channel);
    }

    public async ValueTask DisposeAsync()
    {
        await StopWorkerAsync();
        await _api.DisposeAsync();
        await _portal.DisposeAsync();
        await QueryAsync(db => db.Database.EnsureDeletedAsync());
        Api.Dispose();
        File.Delete(StorageStatePath);
        if (KeptTraces is null && Directory.Exists(TracesPath))
        {
            Directory.Delete(TracesPath, recursive: true);
        }
    }
}
