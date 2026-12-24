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
        ThrowOnServerError(await InTimeAsync(() => page.GotoAsync(url), $"The portal did not answer in time: {url}"));

    /// <summary>Clicks a link or button that opens another page. Playwright waits for that page to start loading.</summary>
    public static async Task ClickThroughAsync(this ILocator link)
    {
        // Wait on its own: a missing link means a changed page, not a slow answer.
        await link.WaitForAsync();
        await InTimeAsync(async () =>
        {
            await link.ClickAsync();
            return true;
        }, "The portal did not open the next page in time.");
    }

    /// <summary>Clicks a button that posts a form, and checks the status of the response.</summary>
    /// <param name="beforeClick">Runs when the button is there, right before the click.</param>
    public static async Task SubmitAsync(this IPage page, ILocator button, Func<Task>? beforeClick = null)
    {
        // Wait on its own: a missing button means a changed page, not a slow answer.
        await button.WaitForAsync();
        if (beforeClick is not null)
        {
            await beforeClick();
        }

        ThrowOnServerError(await InTimeAsync(
            () => page.RunAndWaitForResponseAsync(
                () => button.ClickAsync(),
                response => response.Request is { IsNavigationRequest: true, Method: "POST" }),
            "The portal did not answer a form in time."));
    }

    /// <summary>Waits until one of the test ids is on the page and returns it.</summary>
    public static async Task<string> WaitForAnyAsync(this IPage page, params string[] testIds)
    {
        var found = page.Locator(string.Join(", ", testIds.Select(id => $"[data-testid='{id}']"))).First;
        return await InTimeAsync(
            () => found.GetAttributeAsync("data-testid"), $"None of these appeared in time: {string.Join(", ", testIds)}") ?? "";
    }

    private static async Task<T> InTimeAsync<T>(Func<Task<T>> action, string message)
    {
        try
        {
            return await action();
        }
        catch (TimeoutException)
        {
            throw new PortalException(ErrorType.Transient, message);
        }
    }

    private static void ThrowOnServerError(IResponse? response)
    {
        if (response is { Status: >= 500 })
        {
            throw new PortalException(ErrorType.Transient, $"The portal returned HTTP {response.Status} for {response.Url}.");
        }
    }
}
