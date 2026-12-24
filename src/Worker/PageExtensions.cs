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
    public static Task ClickThroughAsync(this ILocator link) => InTimeAsync(async () =>
    {
        await link.ClickAsync();
        return true;
    }, "The portal did not open the next page in time.");

    public static Task FillFieldAsync(this IPage page, string label, string text) =>
        UseAsync($"field \"{label}\"", () => Field(page, label).FillAsync(text));

    public static Task SelectOptionInFieldAsync(this IPage page, string label, string option) =>
        UseAsync($"option \"{option}\" of field \"{label}\"",
            () => Field(page, label).SelectOptionAsync(new SelectOptionValue { Label = option }));

    public static Task<ILocator> ButtonAsync(this IPage page, string name) =>
        ClickableAsync(page.GetByRole(AriaRole.Button, new() { Name = name, Exact = true }), $"button \"{name}\"");

    public static Task<ILocator> LinkAsync(this IPage page, string name) =>
        ClickableAsync(page.GetByRole(AriaRole.Link, new() { Name = name, Exact = true }), $"link \"{name}\"");

    public static async Task<string> TextAsync(this IPage page, string testId)
    {
        var text = "";
        await UseAsync($"text \"{testId}\"", async () => text = await page.GetByTestId(testId).InnerTextAsync());
        return text.Trim();
    }

    // Exact, or a new field such as "Status note" would match "Status" too.
    private static ILocator Field(IPage page, string label) => page.GetByLabel(label, new() { Exact = true });

    /// <summary>Checks everything a click needs without clicking, so a slow answer to the real click is told apart.</summary>
    private static async Task<ILocator> ClickableAsync(ILocator control, string description)
    {
        await UseAsync(description, () => control.ClickAsync(new() { Trial = true }));
        return control;
    }

    /// <summary>Clicks a button that posts a form, and checks the status of the response.</summary>
    public static async Task SubmitAsync(this IPage page, ILocator button) =>
        ThrowOnServerError(await InTimeAsync(
            () => page.RunAndWaitForResponseAsync(
                () => button.ClickAsync(),
                response => response.Request is { IsNavigationRequest: true, Method: "POST" }),
            "The portal did not answer a form in time."));

    /// <summary>
    /// Waits until one of the test ids is on the page and returns it. It also waits for the rest of the
    /// page: the marker can arrive first, and the controls would then look as if they were missing.
    /// </summary>
    public static async Task<string> WaitForAnyAsync(this IPage page, params string[] testIds)
    {
        var found = page.Locator(string.Join(", ", testIds.Select(id => $"[data-testid='{id}']"))).First;
        var marker = await InTimeAsync(
            () => found.GetAttributeAsync("data-testid"), $"None of these appeared in time: {string.Join(", ", testIds)}");
        await InTimeAsync(async () =>
        {
            await page.WaitForLoadStateAsync(LoadState.DOMContentLoaded);
            return true;
        }, "The portal did not finish a page in time.");
        return marker ?? "";
    }

    /// <summary>
    /// Use this only after <see cref="WaitForAnyAsync"/>. The whole page is there then, so a control that is
    /// missing, disabled, there twice or of another kind means a changed page. The original error is left
    /// out, because it can quote the typed text.
    /// </summary>
    private static async Task UseAsync(string description, Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception e) when (e is TimeoutException or PlaywrightException && PortalErrors.Classify(e) == ErrorType.Unexpected)
        {
            throw new PortalException(ErrorType.LayoutChanged, $"The page was found, but its {description} cannot be used.");
        }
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
