using Data;
using Microsoft.Extensions.Options;
using Microsoft.Playwright;
using Polly;
using Polly.Retry;

namespace Worker;

/// <summary>Decides what a failure means and whether another attempt can help.</summary>
public static class PortalErrors
{
    public const string RetryPipeline = "portal";

    private const int MaxRetries = 2; // 3 attempts in total

    public static ErrorType Classify(Exception e) => e switch
    {
        PortalException known => known.Type,
        // Playwright has no public types for these: the network failed, or the browser, its tab or its driver died.
        PlaywrightException p when p.Message.Contains("net::ERR_")
            || p.Message.Contains("has been closed")
            || p.Message.Contains("Process exited")
            || p.Message.Contains("Protocol error (Target.") // a dying browser cannot open a context or a tab
            || p.Message.Contains("crashed") => ErrorType.Transient,
        _ => ErrorType.Unexpected
    };

    /// <summary>Every retry starts the whole update again, so an unclear save is checked before it is repeated.</summary>
    public static IServiceCollection AddPortalRetries(this IServiceCollection services) =>
        services.AddResiliencePipeline(RetryPipeline, (builder, context) =>
        {
            var options = context.ServiceProvider.GetRequiredService<IOptions<WorkerOptions>>().Value;
            var logger = context.ServiceProvider.GetRequiredService<ILogger<JobProcessor>>();
            builder.AddRetry(new RetryStrategyOptions
            {
                MaxRetryAttempts = MaxRetries,
                Delay = TimeSpan.FromSeconds(options.RetryDelaySeconds),
                BackoffType = DelayBackoffType.Exponential,
                UseJitter = true,
                ShouldHandle = retry => ValueTask.FromResult(
                    retry.Outcome.Exception is { } e
                    && Classify(e) == ErrorType.Transient
                    && !retry.Context.CancellationToken.IsCancellationRequested), // cancelling closes the browser tab
                OnRetry = retry =>
                {
                    logger.LogWarning("Attempt {Attempt} failed, trying again in {Delay:0.0} s: {Error}",
                        retry.AttemptNumber + 1, retry.RetryDelay.TotalSeconds, retry.Outcome.Exception!.Message);
                    return ValueTask.CompletedTask;
                }
            });
        });
}
