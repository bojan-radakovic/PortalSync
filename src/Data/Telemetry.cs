using System.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Data;

/// <summary>
/// Follows one job through the Api, the queue, the worker and the portal. Off unless
/// OTEL_EXPORTER_OTLP_ENDPOINT, the standard setting of OpenTelemetry, says where to send the data.
/// </summary>
public static class Telemetry
{
    private static readonly ActivitySource Source = new("PortalSync");

    public static void AddTelemetry(
        this IHostApplicationBuilder builder, string serviceName, Action<TracerProviderBuilder>? configure = null)
    {
        if (string.IsNullOrEmpty(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
        {
            return;
        }

        builder.Logging.AddOpenTelemetry(logs => (logs.IncludeScopes, logs.IncludeFormattedMessage) = (true, true));
        builder.Services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService(serviceName))
            .UseOtlpExporter()
            .WithLogging()
            .WithTracing(tracing =>
            {
                tracing
                    .SetSampler(new ParentBasedSampler(new WorkOnlySampler()))
                    .AddSource(Source.Name, "RabbitMQ.Client.Publisher", "RabbitMQ.Client.Subscriber")
                    .AddNpgsql();
                configure?.Invoke(tracing);
            });
    }

    /// <summary>Starts a new trace for a job: one trace for a whole run would be too long to read.</summary>
    public static Activity? StartJob(Guid jobId)
    {
        var cause = Activity.Current;
        Activity.Current = null;
        return Source.StartActivity(
            "queue job", ActivityKind.Producer, parentContext: default, [new("job.id", jobId)],
            cause is null ? null : [new ActivityLink(cause.Context)]);
    }

    public static Activity? StartStep(string name) => Source.StartActivity(name);

    public static async Task<T> StepAsync<T>(string name, Func<Task<T>> step)
    {
        using var activity = StartStep(name);
        try
        {
            return await step();
        }
        catch (Exception e)
        {
            activity.Fail(e);
            throw;
        }
    }

    /// <summary>Only the messages of our own errors: another one can quote text that was typed into the portal.</summary>
    public static void Fail(this Activity? activity, Exception e) =>
        activity?.SetStatus(ActivityStatusCode.Error, e is IKnownError ? e.Message : e.GetType().Name);

    /// <summary>Leaves out queries nobody asked for, such as looking for a pause every few seconds.</summary>
    private sealed class WorkOnlySampler : Sampler
    {
        public override SamplingResult ShouldSample(in SamplingParameters parameters) =>
            new(parameters.Kind == ActivityKind.Client ? SamplingDecision.Drop : SamplingDecision.RecordAndSample);
    }
}

/// <summary>An error whose message we wrote ourselves, so it holds no secrets.</summary>
public interface IKnownError;
