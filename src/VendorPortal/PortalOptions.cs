using System.ComponentModel.DataAnnotations;

namespace VendorPortal;

public sealed class PortalOptions
{
    [Required]
    public string Email { get; init; } = "";

    [Required]
    public string Password { get; init; } = "";

    [Range(1, 1440)]
    public int SessionMinutes { get; init; } = 2;
}
