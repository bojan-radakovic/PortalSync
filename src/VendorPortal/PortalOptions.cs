using System.ComponentModel.DataAnnotations;

namespace VendorPortal;

public sealed class PortalOptions
{
    [Required]
    public string Email { get; init; } = "";

    [Required]
    public string Password { get; init; } = "";

    /// <summary>Fractions are allowed, so tests do not wait a whole minute for a session to expire.</summary>
    [Range(0.05, 1440.0)]
    public double SessionMinutes { get; init; } = 2;
}
