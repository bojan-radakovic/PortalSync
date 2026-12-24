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
            var (context, sessionId) = await session.OpenContextAsync(ct);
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
        await page.OpenAsync("/orders");
        if (await page.WaitForAnyAsync("page-orders", "page-login") == "page-login")
        {
            return null;
        }

        await page.GetByLabel("Order number").FillAsync(orderNumber);
        await page.GetByRole(AriaRole.Button, new() { Name = "Search" }).ClickThroughAsync();
        switch (await page.WaitForAnyAsync("order-status", "order-not-found", "page-login"))
        {
            case "page-login":
                return null;
            case "order-not-found":
                throw new PortalException(ErrorType.OrderNotFound, $"Order {orderNumber} does not exist in the portal.");
        }

        // Check before acting: a repeated job must not save again.
        var current = await page.GetByTestId("order-status").InnerTextAsync();
        if (current.Trim() == target.ToString())
        {
            return new UpdateResult(Changed: false, ConfirmationId: null);
        }

        await page.GetByRole(AriaRole.Link, new() { Name = "Edit" }).ClickThroughAsync();
        if (await page.WaitForAnyAsync("page-order-edit", "page-login") == "page-login")
        {
            return null;
        }

        await page.GetByLabel("Status").SelectOptionAsync(new SelectOptionValue { Label = target.ToString() });
        await page.SubmitAsync(page.GetByRole(AriaRole.Button, new() { Name = "Save" }), beforeSave);
        if (await page.WaitForAnyAsync("page-confirmation", "page-login") == "page-login")
        {
            return null;
        }

        var confirmationId = await page.GetByTestId("confirmation-id").InnerTextAsync();
        return new UpdateResult(Changed: true, confirmationId.Trim());
    }
}
