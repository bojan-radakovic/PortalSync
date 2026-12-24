using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using VendorPortal.Orders;

namespace VendorPortal.Pages.Orders;

public sealed class IndexModel(OrderStore orders) : PageModel
{
    [BindProperty(SupportsGet = true)]
    public string? Number { get; set; }

    public Order? Order { get; private set; }

    public void OnGet() => Order = orders.Find(Number?.Trim() ?? "");
}
