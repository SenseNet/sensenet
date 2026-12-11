using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;
using SenseNet.Configuration;
using SenseNet.ContentRepository;
using SenseNet.ContentRepository.Security.ApiKeys;
using SenseNet.ContentRepository.Storage.Security;
using SenseNet.Services.Core.Authentication;
using System.Threading.Channels;
using RepositoryUser = SenseNet.ContentRepository.User;

namespace SenseNet.AdminPages.Areas.Admin.Controllers;

public abstract class AdminControllerBase(AdminPageUserLoader userLoader) : Controller
{
    public sealed override void OnActionExecuting(ActionExecutingContext context)
    {
        var earlyResult = GetEarlyResult();
        if (earlyResult != null)
        {
            context.Result = earlyResult;
            return;
        }
        
        var user = RepositoryUser.Current;
        if (!user.Enabled || user.Id is Identifiers.VisitorUserId or Identifiers.StartupUserId)
        {
            context.Result = AccessDenied();
            return;
        }

        if (user is AdminPageUser)
            return;

        try
        {
            using var x = new SystemAccount();
            if (!user.IsInGroup(Group.Administrators))
                context.Result = AccessDenied();
            return;
        }
        catch // do nothing
        {
        }

        try
        {
            var candidates = userLoader.LoadAsync(default).GetAwaiter().GetResult();
            if (candidates == null)
            {
                context.Result = AccessDenied();
                return;
            }
            var adminPageUser = candidates.FirstOrDefault(u => u.Path.Equals(user.Path, StringComparison.OrdinalIgnoreCase));
            if (adminPageUser == null)
            {
                context.Result = AccessDenied();
                return;
            }
        }
        catch
        {
            context.Result = AccessDenied();
        }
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
