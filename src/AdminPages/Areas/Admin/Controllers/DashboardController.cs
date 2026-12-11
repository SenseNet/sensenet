using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;

namespace SenseNet.AdminPages.Areas.Admin.Controllers;

[Area("Admin")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class DashboardController : AdminControllerBase
{
    public DashboardController(AdminPageUserLoader userLoader) : base(userLoader)
    {
    }

    protected override IActionResult AccessDenied()
    {
        var loginPath = Request.PathBase.Add(AdminPagesExtensions.LoginPath).ToUriComponent();
        var returnUrl = Request.PathBase.Add(Request.Path).ToUriComponent() + Request.QueryString.ToUriComponent();
        return LocalRedirect(QueryHelpers.AddQueryString(loginPath, "returnUrl", returnUrl));
    }

    [HttpGet]
    public IActionResult Index() => View();

    [HttpGet]
    public IActionResult IndexIntegrity() => View();
}
