using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.WebUtilities;
using SenseNet.Configuration;
using RepositoryUser = SenseNet.ContentRepository.User;

namespace SenseNet.AdminPages.Areas.Admin.Controllers;

[Area("Admin")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class DashboardController : Controller
{
    public override void OnActionExecuting(ActionExecutingContext context)
    {
        if (RepositoryUser.Current is RepositoryUser { Enabled: true } user && user.Id != Identifiers.VisitorUserId)
            return;

        var request = context.HttpContext.Request;
        var loginPath = request.PathBase.Add(AdminPagesExtensions.LoginPath).ToUriComponent();
        var returnUrl = request.PathBase.Add(request.Path).ToUriComponent() + request.QueryString.ToUriComponent();
        context.Result = LocalRedirect(QueryHelpers.AddQueryString(loginPath, "returnUrl", returnUrl));
    }

    public override void OnActionExecuted(ActionExecutedContext context)
    {
        // SnRoles uses ForbidResult. Render a 403 regardless of the host's default authentication scheme.
        if (context.Result is ForbidResult)
            context.Result = StatusCode(StatusCodes.Status403Forbidden);
    }

    [HttpGet]
    public IActionResult Index() => View();

    [HttpGet]
    public IActionResult IndexIntegrity() => View();
}
