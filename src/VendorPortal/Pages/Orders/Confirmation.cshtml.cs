using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using VendorPortal.Orders;

namespace VendorPortal.Pages.Orders;

public sealed class ConfirmationModel(OrderStore orders) : PageModel
{
    [BindProperty(SupportsGet = true)]
    public string Number { get; set; } = "";

    [BindProperty(SupportsGet = true)]
    public string Id { get; set; } = "";

    // Only the latest confirmation of an order can be opened.
    public IActionResult OnGet() =>
        orders.Find(Number)?.ConfirmationId == Id ? Page() : NotFound();
}
