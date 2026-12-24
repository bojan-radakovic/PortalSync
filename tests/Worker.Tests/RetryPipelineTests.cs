using Data;
using Microsoft.Extensions.DependencyInjection;
using Polly;
using Polly.Registry;
using Polly.Retry;
using Polly.Testing;

namespace Worker.Tests;

public sealed class RetryPipelineTests
{
    [Theory]
    [InlineData(ErrorType.Transient, 3)]
    [InlineData(ErrorType.LayoutChanged, 1)]
    [InlineData(ErrorType.OrderNotFound, 1)]
    [InlineData(ErrorType.SessionError, 1)]
    [InlineData(ErrorType.Unexpected, 1)]
    public async Task Only_transient_errors_are_tried_again_and_only_twice(ErrorType type, int expectedAttempts)
    {
        var attempts = 0;
        var error = await Assert.ThrowsAsync<PortalException>(() => RunAsync(_ =>
        {
            attempts++;
            throw new PortalException(type, "test");
        }));

        Assert.Equal((type, expectedAttempts), (error.Type, attempts));
    }

    [Fact]
    public async Task Waits_grow_from_the_configured_delay()
    {
        await using var services = BuildServices(retryDelaySeconds: 7);
        var retry = Assert.IsType<RetryStrategyOptions>(GetPipeline(services).GetPipelineDescriptor().FirstStrategy.Options);

        Assert.Equal((TimeSpan.FromSeconds(7), DelayBackoffType.Exponential, true), (retry.Delay, retry.BackoffType, retry.UseJitter));
    }

    private static async Task RunAsync(Func<CancellationToken, ValueTask> attempt)
    {
        await using var services = BuildServices(retryDelaySeconds: 0);
        await GetPipeline(services).ExecuteAsync(attempt);
    }

    private static ServiceProvider BuildServices(double retryDelaySeconds) =>
        new ServiceCollection()
            .AddLogging()
            .AddSingleton(Microsoft.Extensions.Options.Options.Create(new WorkerOptions { RetryDelaySeconds = retryDelaySeconds }))
            .AddPortalRetries()
            .BuildServiceProvider();

    private static ResiliencePipeline GetPipeline(IServiceProvider services) =>
        services.GetRequiredService<ResiliencePipelineProvider<string>>().GetPipeline(PortalErrors.RetryPipeline);
}
