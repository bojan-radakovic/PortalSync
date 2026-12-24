using Data;
using Microsoft.Extensions.DependencyInjection;
using Polly.Registry;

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

    private static async Task RunAsync(Func<CancellationToken, ValueTask> attempt)
    {
        await using var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(Microsoft.Extensions.Options.Options.Create(new WorkerOptions { RetryDelaySeconds = 0 }))
            .AddPortalRetries()
            .BuildServiceProvider();
        await services.GetRequiredService<ResiliencePipelineProvider<string>>()
            .GetPipeline(PortalErrors.RetryPipeline)
            .ExecuteAsync(attempt);
    }
}
