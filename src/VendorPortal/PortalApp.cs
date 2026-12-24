using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.Options;
using VendorPortal.Chaos;
using VendorPortal.Orders;

namespace VendorPortal;

public static class PortalApp
{
    /// <summary>Builds the portal. Tests use this to start it in process.</summary>
    public static WebApplication Build(string[] args)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args,
            // Without this, Razor Pages are not found when another assembly starts the app.
            ApplicationName = typeof(PortalApp).Assembly.GetName().Name
        });

        builder.Services.AddOptions<PortalOptions>()
            .BindConfiguration("Portal")
            .ValidateDataAnnotations()
            .ValidateOnStart();

        var initialChaos = builder.Configuration.GetSection("Chaos").Get<ChaosSettings>() ?? new ChaosSettings();
        Validator.ValidateObject(initialChaos, new ValidationContext(initialChaos), validateAllProperties: true);

        builder.Services.AddSingleton(new ChaosState(initialChaos));
        builder.Services.AddSingleton<OrderStore>();
        builder.Services.ConfigureHttpJsonOptions(o =>
            o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));

        builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie();
        builder.Services.AddOptions<CookieAuthenticationOptions>(CookieAuthenticationDefaults.AuthenticationScheme)
            .Configure<IOptions<PortalOptions>>((cookie, portal) =>
            {
                cookie.LoginPath = "/login";
                cookie.ExpireTimeSpan = TimeSpan.FromMinutes(portal.Value.SessionMinutes);
                cookie.SlidingExpiration = false; // sessions must really expire
            });

        builder.Services.AddRazorPages(o => o.Conventions.AuthorizeFolder("/Orders"));

        var app = builder.Build();

        app.UseStaticFiles();

        app.UseWhen(
            context => !context.Request.Path.StartsWithSegments("/chaos")
                && !context.Request.Path.StartsWithSegments("/health"),
            pages => pages.Use(async (context, next) =>
            {
                var delayMs = context.RequestServices.GetRequiredService<ChaosState>().Current.DelayMs;
                await Task.Delay(delayMs, context.RequestAborted);
                await next(context);
            }));

        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();

        app.MapRazorPages();
        app.MapGet("/", () => Results.Redirect("/orders"));
        app.MapGet("/health", () => Results.Ok());
        app.MapChaos();

        return app;
    }
}
