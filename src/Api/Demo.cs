using System.Text.Json;

namespace Api;

/// <summary>
/// Lets the page change how the fake portal behaves. Exists only when Demo:PortalUrl is set, and the
/// address comes from there only, never from a request.
/// </summary>
public static class DemoEndpoints
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    public static void MapDemo(this WebApplication app)
    {
        if (app.Configuration["Demo:PortalUrl"] is not { Length: > 0 } portalUrl)
        {
            return;
        }

        var chaos = new Uri(new Uri(portalUrl), "/chaos");
        app.MapGet("/demo/chaos", (IHttpClientFactory clients, CancellationToken ct) =>
            ForwardAsync(clients, new HttpRequestMessage(HttpMethod.Get, chaos), ct));
        app.MapPost("/demo/chaos", (JsonElement settings, IHttpClientFactory clients, CancellationToken ct) =>
            ForwardAsync(clients, new HttpRequestMessage(HttpMethod.Post, chaos) { Content = JsonContent.Create(settings) }, ct));
    }

    private static async Task<IResult> ForwardAsync(IHttpClientFactory clients, HttpRequestMessage request, CancellationToken ct)
    {
        using var _ = request;
        using var client = clients.CreateClient();
        client.Timeout = Timeout;
        try
        {
            using var response = await client.SendAsync(request, ct);
            return Results.Content(
                await response.Content.ReadAsStringAsync(ct),
                response.Content.Headers.ContentType?.ToString(),
                statusCode: (int)response.StatusCode);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return Results.Problem("The portal does not answer.", statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }
}
