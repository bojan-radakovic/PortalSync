using Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Worker.Tests;

public sealed class SettingsTests
{
    [Fact]
    public void Default_settings_are_valid() => Assert.Equal(3, Read().MaxParallelJobs);

    [Theory]
    [InlineData("--Worker:MaxParallelJobs=0")]
    [InlineData("--Worker:ClaimSeconds=120")] // as long as the job timeout: a running job could lose its claim
    [InlineData("--Portal:Password=")]
    public void Wrong_setting_stops_the_worker_at_the_start(string setting) =>
        Assert.ThrowsAny<Exception>(() => Read(setting));

    [Theory]
    [InlineData(false, null, false)]
    [InlineData(true, null, true)] // by hand: until a resume
    [InlineData(true, 1, true)]
    [InlineData(true, -1, false)] // ran out: one job may test the portal
    public void Pause_ends_with_its_time_unless_it_was_made_by_hand(bool isPaused, int? minutesLeft, bool expected)
    {
        var now = DateTimeOffset.UtcNow;
        var state = new PortalState { IsPaused = isPaused, PausedUntil = minutesLeft is { } m ? now.AddMinutes(m) : null };
        Assert.Equal(expected, state.IsPausedAt(now));
    }

    private static WorkerOptions Read(params string[] settings)
    {
        using var host = WorkerApp.Build([
            "--ConnectionStrings:Postgres=Host=unused",
            "--ConnectionStrings:RabbitMq=amqp://unused",
            "--Portal:BaseUrl=http://localhost",
            "--Portal:Email=user@portal.test",
            "--Portal:Password=test",
            .. settings]);
        _ = host.Services.GetRequiredService<IOptions<PortalOptions>>().Value;
        return host.Services.GetRequiredService<IOptions<WorkerOptions>>().Value;
    }
}
