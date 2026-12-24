using System.ComponentModel.DataAnnotations;
using Data;
using Data.Messaging;
using Microsoft.EntityFrameworkCore;
using RabbitMQ.Client;

namespace Worker;

public static class WorkerApp
{
    /// <summary>Builds the worker. Tests use this to start it in process.</summary>
    public static IHost Build(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(args);

        var postgres = Required(builder.Configuration, "Postgres");
        var rabbitMq = Required(builder.Configuration, "RabbitMq");

        builder.Services.AddOptions<WorkerOptions>()
            .BindConfiguration("Worker")
            .Validate(CheckAnnotations)
            .Validate(o => o.ClaimSeconds > o.JobTimeoutSeconds, "Worker:ClaimSeconds must be longer than Worker:JobTimeoutSeconds.")
            .ValidateOnStart();
        builder.Services.AddOptions<PortalOptions>()
            .BindConfiguration("Portal")
            .Validate(CheckAnnotations)
            .ValidateOnStart();

        builder.AddTelemetry("worker");
        builder.Services.AddDbContext<PortalSyncDbContext>(o => o.UseNpgsql(postgres));
        builder.Services.AddSingleton<IConnectionFactory>(new ConnectionFactory
        {
            Uri = new Uri(rabbitMq),
            AutomaticRecoveryEnabled = false // JobConsumer does this itself
        });
        builder.Services.AddSingleton<BrowserHost>();
        builder.Services.AddSingleton<PortalSession>();
        builder.Services.AddSingleton<OrderUpdater>();
        builder.Services.AddPortalRetries();
        builder.Services.AddSingleton<JobProcessor>();
        builder.Services.AddSingleton<JobConsumer>();
        builder.Services.AddHostedService(s => s.GetRequiredService<JobConsumer>());
        builder.Services.AddSingleton<JobPublisher>();
        builder.Services.AddHostedService<JobSweeper>();

        return builder.Build();
    }

    /// <summary>Throws with the name of the wrong setting. The built-in version needs one more package.</summary>
    private static bool CheckAnnotations<T>(T options) where T : class
    {
        Validator.ValidateObject(options, new ValidationContext(options), validateAllProperties: true);
        return true;
    }

    private static string Required(IConfiguration configuration, string name) =>
        configuration.GetConnectionString(name)
            ?? throw new InvalidOperationException($"Set the connection string ConnectionStrings__{name}.");
}
