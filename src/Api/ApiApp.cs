using System.Text.Json.Serialization;
using Data;
using Data.Messaging;
using Microsoft.EntityFrameworkCore;
using OpenTelemetry.Trace;
using RabbitMQ.Client;

namespace Api;

public static class ApiApp
{
    /// <summary>Builds the Api. Tests use this to start it in process.</summary>
    public static WebApplication Build(string[] args)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args,
            ApplicationName = typeof(ApiApp).Assembly.GetName().Name
        });

        var postgres = Required(builder.Configuration, "Postgres");
        var rabbitMq = Required(builder.Configuration, "RabbitMq");

        // Only what people start: the page asks for the state every second.
        builder.AddTelemetry("api", tracing => tracing.AddAspNetCoreInstrumentation(
            o => o.Filter = request => HttpMethods.IsPost(request.Request.Method)));
        builder.Services.AddDbContext<PortalSyncDbContext>(o => o.UseNpgsql(postgres));
        builder.Services.AddSingleton<IConnectionFactory>(new ConnectionFactory { Uri = new Uri(rabbitMq) });
        builder.Services.AddSingleton<JobPublisher>();
        builder.Services.AddHostedService<DatabaseMigrator>();
        builder.Services.AddOpenApi();
        builder.Services.AddProblemDetails();
        builder.Services.AddHttpClient();
        builder.Services.ConfigureHttpJsonOptions(o =>
            o.SerializerOptions.Converters.Add(new JsonStringEnumConverter(allowIntegerValues: false)));

        var app = builder.Build();

        app.UseExceptionHandler();
        app.UseNoFrames();
        app.UseSameOriginOnly();
        app.UseDefaultFiles();
        app.UseStaticFiles(new StaticFileOptions
        {
            OnPrepareResponse = file => file.Context.Response.Headers.CacheControl = "no-cache" // the page changes with the Api
        });
        app.MapOpenApi();
        app.UseSwaggerUI(o => o.SwaggerEndpoint("/openapi/v1.json", "PortalSync"));
        app.MapGet("/health", () => Results.Ok()).ExcludeFromDescription();
        app.MapRuns();
        app.MapJobs();
        app.MapPortal();
        app.MapDemo();

        return app;
    }

    private static string Required(IConfiguration configuration, string name) =>
        configuration.GetConnectionString(name)
            ?? throw new InvalidOperationException($"Set the connection string ConnectionStrings__{name}.");
}

/// <summary>Applies migrations before the Api starts to accept requests.</summary>
internal sealed class DatabaseMigrator(IServiceScopeFactory scopes) : IHostedService
{
    public async Task StartAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<PortalSyncDbContext>().Database.MigrateAsync(ct);
    }

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
}
