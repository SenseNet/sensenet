using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using SenseNet.Configuration;
using RepositoryUser = SenseNet.ContentRepository.User;

namespace SenseNet.AdminPages.Areas.Admin.Controllers;

public abstract class AdminControllerBase : Controller
{
    public sealed override void OnActionExecuting(ActionExecutingContext context)
    {
        var earlyResult = GetEarlyResult();
        if (earlyResult != null)
        {
            context.Result = earlyResult;
            return;
        }

        if (RepositoryUser.Current is not { Enabled: true } user ||
            user.Id is Identifiers.VisitorUserId or Identifiers.StartupUserId)
            context.Result = AccessDenied();
    }

    public sealed override void OnActionExecuted(ActionExecutedContext context)
    {
        // Render a 403 regardless of the host's default authentication scheme.
        if (context.Result is ForbidResult)
            context.Result = StatusCode(StatusCodes.Status403Forbidden);
    }

    protected virtual IActionResult? GetEarlyResult() => null;

    protected virtual IActionResult AccessDenied() => StatusCode(StatusCodes.Status403Forbidden);
}
