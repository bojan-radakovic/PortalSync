using Data;
using Microsoft.Playwright;

namespace Worker;

/// <param name="Changed">False when the order already had the target status.</param>
public sealed record UpdateResult(bool Changed, string? ConfirmationId);

/// <summary>Changes the status of one order by driving the portal in a browser.</summary>
public sealed class OrderUpdater(PortalSession session, ILogger<OrderUpdater> logger)
{
    /// <param name="tracePath">Gets the trace of this attempt, unless it succeeds.</param>
    /// <param name="beforeSave">Runs right before Save is clicked.</param>
    public async Task<UpdateResult> UpdateAsync(
        string orderNumber, OrderStatus target, string tracePath, Func<Task> beforeSave, CancellationToken ct)
    {
        for (var refreshed = false; ; refreshed = true)
        {
            var (context, sessionId) = await Telemetry.StepAsync("open the browser session", () => session.OpenContextAsync(ct));
            await using (context)
            {
                await using var trace = await AttemptTrace.StartAsync(context, tracePath, logger, ct);
                try
                {
                    var page = await context.NewPageAsync(ct);
                    if (await TryUpdateAsync(page, orderNumber, target, beforeSave) is { } result)
                    {
                        return result;
                    }
                }
                catch
                {
                    await trace.SaveAsync();
                    throw;
                }

                await trace.SaveAsync(); // the login that follows is never recorded, so keep what led to it
            }

            if (refreshed)
            {
                throw new PortalException(ErrorType.SessionError, "The portal asked for a login again right after one.");
            }

            await session.RefreshAsync(sessionId, ct);
        }
    }

    /// <summary>Returns null when the portal shows the login page. The caller then starts over.</summary>
    private static async Task<UpdateResult?> TryUpdateAsync(
        IPage page, string orderNumber, OrderStatus target, Func<Task> beforeSave)
    {
        var first = await Telemetry.StepAsync("open the orders page", async () =>
        {
            await page.OpenAsync("/orders");
            return await page.WaitForAnyAsync("page-orders", "page-login");
        });
        if (first == "page-login")
        {
            return null;
        }

        var found = await Telemetry.StepAsync("find the order", async () =>
        {
            await page.FillFieldAsync("Order number", orderNumber);
            await (await page.ButtonAsync("Search")).ClickThroughAsync();
            return await page.WaitForAnyAsync("order-status", "order-not-found", "page-login");
        });
        switch (found)
        {
            case "page-login":
                return null;
            case "order-not-found":
                throw new PortalException(ErrorType.OrderNotFound, $"Order {orderNumber} does not exist in the portal.");
        }

        // Check before acting: a repeated job must not save again.
        if (await page.TextAsync("order-status") == target.ToString())
        {
            return new UpdateResult(Changed: false, ConfirmationId: null);
        }

        var form = await Telemetry.StepAsync("open the form", async () =>
        {
            await (await page.LinkAsync("Edit")).ClickThroughAsync();
            return await page.WaitForAnyAsync("page-order-edit", "page-login");
        });
        if (form == "page-login")
        {
            return null;
        }

        var saved = await Telemetry.StepAsync("save", async () =>
        {
            await page.SelectOptionInFieldAsync("Status", target.ToString());
            var save = await page.ButtonAsync("Save");
            await beforeSave();
            await page.SubmitAsync(save);
            return await page.WaitForAnyAsync("page-confirmation", "page-login");
        });
        if (saved == "page-login")
        {
            return null;
        }

        return new UpdateResult(Changed: true, await page.TextAsync("confirmation-id"));
    }
}
