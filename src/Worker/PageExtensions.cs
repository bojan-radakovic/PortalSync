using Data;
using Microsoft.Playwright;

namespace Worker;

internal static class PageExtensions
{
    /// <summary>Playwright calls take no token, so cancelling closes the context, which ends them.</summary>
    public static CancellationTokenRegistration CloseOn(this IBrowserContext context, CancellationToken ct) =>
        ct.Register(() => _ = context.CloseAsync());

    /// <summary>
    /// Opens a tab. This call can hang when the context closes at the same moment, so it is the one
    /// place where we stop waiting ourselves.
    /// </summary>
    public static Task<IPage> NewPageAsync(this IBrowserContext context, CancellationToken ct) =>
        context.NewPageAsync().WaitAsync(ct);

    /// <summary>Opens a page. Playwright does not throw on HTTP errors, so check the status here.</summary>
    public static async Task OpenAsync(this IPage page, string url) =>
        ThrowOnServerError(await page.GotoAsync(url));

    /// <summary>Clicks a button that posts a form, and checks the status of the response.</summary>
    public static async Task SubmitAsync(this IPage page, ILocator button) =>
        ThrowOnServerError(await page.RunAndWaitForResponseAsync(
            () => button.ClickAsync(),
            response => response.Request is { IsNavigationRequest: true, Method: "POST" }));

    /// <summary>Waits until one of the test ids is on the page and returns it.</summary>
    public static async Task<string> WaitForAnyAsync(this IPage page, params string[] testIds)
    {
        var found = page.Locator(string.Join(", ", testIds.Select(id => $"[data-testid='{id}']"))).First;
        return await found.GetAttributeAsync("data-testid") ?? "";
    }

    private static void ThrowOnServerError(IResponse? response)
    {
        if (response is { Status: >= 500 })
        {
            throw new PortalException(ErrorType.Transient, $"The portal returned HTTP {response.Status} for {response.Url}.");
        }
    }
}
