using System.ComponentModel.DataAnnotations;
using VendorPortal.Orders;

namespace VendorPortal.Chaos;

/// <summary>Demo and test controls. A real portal has nothing like this.</summary>
public static class ChaosEndpoints
{
    /// <summary>Settings left out of the request keep their current value.</summary>
    public sealed record ChaosUpdate(
        int? FailFirstSaves,
        double? FailureRate,
        FailureMode? FailureMode,
        int? DelayMs,
        int? LayoutVersion);

    public static void MapChaos(this WebApplication app)
    {
        app.MapGet("/chaos", (ChaosState chaos, OrderStore orders) => Describe(chaos, orders));

        app.MapPost("/chaos", (ChaosUpdate update, ChaosState chaos, OrderStore orders) =>
        {
            var current = chaos.Current;
            var next = new ChaosSettings
            {
                FailFirstSaves = update.FailFirstSaves ?? current.FailFirstSaves,
                FailureRate = update.FailureRate ?? current.FailureRate,
                FailureMode = update.FailureMode ?? current.FailureMode,
                DelayMs = update.DelayMs ?? current.DelayMs,
                LayoutVersion = update.LayoutVersion ?? current.LayoutVersion
            };

            var errors = new List<ValidationResult>();
            if (!Validator.TryValidateObject(next, new ValidationContext(next), errors, validateAllProperties: true))
            {
                return Results.ValidationProblem(errors.ToDictionary(
                    e => e.MemberNames.First(),
                    e => new[] { e.ErrorMessage ?? "Invalid value." }));
            }

            chaos.Current = next;
            orders.ResetCounters();
            return Results.Ok(Describe(chaos, orders));
        });
    }

    private static object Describe(ChaosState chaos, OrderStore orders) =>
        new { Settings = chaos.Current, StoredSaves = orders.StoredSaves() };
}
