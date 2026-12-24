using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using VendorPortal.Chaos;
using VendorPortal.Orders;

namespace VendorPortal.Pages.Orders;

public sealed class EditModel(OrderStore orders, ChaosState chaos) : PageModel
{
    [BindProperty(SupportsGet = true)]
    public string Number { get; set; } = "";

    [BindProperty]
    public OrderStatus? Status { get; set; }

    public IActionResult OnGet()
    {
        if (orders.Find(Number) is not { } order)
        {
            return NotFound();
        }

        Status = order.Status;
        return Page();
    }

    public IActionResult OnPost()
    {
        if (orders.Find(Number) is null)
        {
            return NotFound();
        }

        if (Status is null)
        {
            ModelState.AddModelError(nameof(Status), "Choose a status.");
        }

        if (!ModelState.IsValid)
        {
            return Page();
        }

        var confirmationId = orders.Save(Number, Status!.Value, chaos.Current);
        if (confirmationId is null)
        {
            return new ContentResult
            {
                StatusCode = StatusCodes.Status500InternalServerError,
                ContentType = "text/html",
                Content = "<h1>Something went wrong</h1>"
            };
        }

        // Redirect, so refreshing the confirmation page does not save again.
        return RedirectToPage("/Orders/Confirmation", new { number = Number, id = confirmationId });
    }
}
