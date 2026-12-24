using Data;
using Microsoft.Playwright;

namespace Worker.Tests;

public sealed class PortalErrorsTests
{
    [Theory]
    [InlineData("Page.GotoAsync: net::ERR_CONNECTION_REFUSED at http://portal/", ErrorType.Transient)]
    [InlineData("Locator.FillAsync: Target page, context or browser has been closed", ErrorType.Transient)]
    [InlineData("BrowserType.LaunchAsync: Process exited", ErrorType.Transient)]
    [InlineData("Browser.NewContextAsync: Protocol error (Target.createBrowserContext): Failed to create browser context.", ErrorType.Transient)]
    [InlineData("BrowserContext.NewPageAsync: Protocol error (Target.createTarget): Not supported", ErrorType.Transient)]
    [InlineData("Page.GotoAsync: Page crashed", ErrorType.Transient)]
    [InlineData("Locator.ClickAsync: strict mode violation: locator resolved to 2 elements", ErrorType.Unexpected)]
    public void Playwright_errors_are_told_apart_by_message(string message, ErrorType expected) =>
        Assert.Equal(expected, PortalErrors.Classify(new PlaywrightException(message)));

    [Theory]
    [InlineData(ErrorType.Transient)]
    [InlineData(ErrorType.OrderNotFound)]
    [InlineData(ErrorType.SessionError)]
    public void Known_errors_keep_their_type(ErrorType type) =>
        Assert.Equal(type, PortalErrors.Classify(new PortalException(type, "")));

    /// <summary>The steps that can be slow turn a timeout into a transient error themselves.</summary>
    [Fact]
    public void Timeout_of_any_other_step_is_unexpected() =>
        Assert.Equal(ErrorType.Unexpected, PortalErrors.Classify(new TimeoutException()));
}
