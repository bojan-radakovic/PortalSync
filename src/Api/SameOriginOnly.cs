namespace Api;

/// <summary>
/// There is no login, so any website open in the same browser could press the buttons of this one, for
/// example pause the portal. Browsers say where a request comes from; other clients, such as curl, do not.
/// </summary>
public static class SameOriginOnly
{
    public static void UseSameOriginOnly(this WebApplication app) => app.Use(async (context, next) =>
    {
        if (ChangesSomething(context.Request) && IsFromAnotherSite(context.Request))
        {
            await Results.Problem("Requests from other sites are refused.", statusCode: StatusCodes.Status403Forbidden)
                .ExecuteAsync(context);
            return;
        }

        await next(context);
    });

    /// <summary>
    /// Another site could show the page in an invisible frame and make people click its buttons. Such a
    /// click comes from the page itself, so only the browser can prevent it, by not showing the frame.
    /// </summary>
    public static void UseNoFrames(this WebApplication app) => app.Use((context, next) =>
    {
        // At the last moment, because the answer to an error starts with empty headers.
        context.Response.OnStarting(() =>
        {
            context.Response.Headers.ContentSecurityPolicy = "frame-ancestors 'none'";
            return Task.CompletedTask;
        });
        return next(context);
    });

    private static bool ChangesSomething(HttpRequest request) =>
        !HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method) && !HttpMethods.IsOptions(request.Method);

    private static bool IsFromAnotherSite(HttpRequest request)
    {
        // Another port of this computer is "same-site", and another origin too.
        if (request.Headers["Sec-Fetch-Site"].ToString() is { Length: > 0 } site)
        {
            return site is not ("same-origin" or "none");
        }

        // Older browsers send only this.
        return request.Headers.Origin.ToString() is { Length: > 0 } origin
            && !origin.Equals($"{request.Scheme}://{request.Host}", StringComparison.OrdinalIgnoreCase);
    }
}
