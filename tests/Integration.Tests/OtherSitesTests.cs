using System.Net;
using Microsoft.Playwright;

namespace Integration.Tests;

/// <summary>The Api has no login, so other websites in the same browser must not reach it.</summary>
[Collection(InfrastructureCollection.Name)]
public sealed class OtherSitesTests(Infrastructure infrastructure)
{
    [Theory]
    [InlineData("Sec-Fetch-Site", "cross-site", false)]
    [InlineData("Sec-Fetch-Site", "same-site", false)] // another port of this computer
    [InlineData("Sec-Fetch-Site", "same-origin", true)]
    [InlineData("Origin", "http://attacker.example", false)]
    [InlineData("Origin", "null", false)]
    [InlineData("Origin", "http://localhost:5081", true)]
    [InlineData("User-Agent", "curl", true)]
    public async Task Only_the_page_itself_and_commands_can_change_something(string header, string value, bool allowed)
    {
        await using var system = await TestSystem.StartAsync(infrastructure);

        var status = await SendAsync(system, HttpMethod.Post, "/portal/pause", ("Host", "localhost:5081"), (header, value));

        Assert.Equal(allowed ? HttpStatusCode.OK : HttpStatusCode.Forbidden, status);
        Assert.Equal(allowed, (await system.GetPortalAsync()).IsPaused);
        Assert.Equal(HttpStatusCode.OK, await SendAsync(system, HttpMethod.Get, "/portal", (header, value)));
    }

    [Fact]
    public async Task Form_on_another_website_cannot_pause_the_portal()
    {
        await using var system = await TestSystem.StartAsync(infrastructure);
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync();
        var page = await browser.NewPageAsync();
        await page.SetContentAsync($"""<form method="post" action="{system.Api.BaseAddress}portal/pause"><button>Win a prize</button></form>""");

        var response = await page.RunAndWaitForResponseAsync(
            () => page.GetByRole(AriaRole.Button).ClickAsync(), answer => answer.Url.EndsWith("/portal/pause"));

        Assert.Equal(403, response.Status);
        Assert.False((await system.GetPortalAsync()).IsPaused);
    }

    [Fact]
    public async Task Another_website_cannot_show_the_page_in_a_frame()
    {
        await using var system = await TestSystem.StartAsync(infrastructure);
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync();
        var page = await browser.NewPageAsync();

        await page.SetContentAsync($"""<iframe src="{system.Api.BaseAddress}"></iframe>"""); // waits for the frame too

        Assert.Equal(0, await page.FrameLocator("iframe").Locator("#pause").CountAsync());
        foreach (var path in new[] { "/", "/swagger/index.html", "/jobs", "/jobs?page=0", "/nothing" })
        {
            using var response = await system.Api.GetAsync(path);
            Assert.Equal((path, "frame-ancestors 'none'"),
                (path, string.Join(' ', response.Headers.GetValues("Content-Security-Policy"))));
        }
    }

    private static async Task<HttpStatusCode> SendAsync(
        TestSystem system, HttpMethod method, string path, params (string Name, string Value)[] headers)
    {
        using var request = new HttpRequestMessage(method, path);
        foreach (var (name, value) in headers)
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        using var response = await system.Api.SendAsync(request);
        return response.StatusCode;
    }
}
