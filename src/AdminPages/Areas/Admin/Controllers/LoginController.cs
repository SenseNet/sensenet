using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using SenseNet.AdminPages.Areas.Admin.Models;
using SenseNet.Configuration;
using SenseNet.ContentRepository.Security.ApiKeys;
using SenseNet.ContentRepository.Storage.Security;
using SenseNet.Services.Core.Operations;
using RepositoryUser = SenseNet.ContentRepository.User;

namespace SenseNet.AdminPages.Areas.Admin.Controllers;

[Area("Admin")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class LoginController(IApiKeyManager apiKeys, ILogger<LoginController> logger) : Controller
{
    private const string SenseNetAuthCookie = ".sn.auth";
    private string CookiePath => Request.PathBase.Add(AdminPagesExtensions.RootPath).ToUriComponent();

    [HttpGet]
    public IActionResult Index(string? returnUrl)
    {
        var target = GetReturnUrl(returnUrl);
        return IsAdministrator(RepositoryUser.Current as RepositoryUser)
            ? LocalRedirect(target)
            : View(new AdminLoginModel { ReturnUrl = target });
    }

    [HttpPost]
    [ActionName(nameof(Index))]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SignIn([FromForm] AdminLoginModel model, CancellationToken cancellationToken)
    {
        await Task.Delay(Random.Shared.Next(500, 800), cancellationToken);
        var target = GetReturnUrl(model.ReturnUrl);
        if (!ModelState.IsValid)
            return SignInFailed(model.Username, target);

        RepositoryUser? user;
        try
        {
            user = await BsTools.LoginByNameOrEmailAsync<RepositoryUser>(
                model.Username!, model.Password!, null, HttpContext, logger, cancellationToken);
        }
        catch (MissingDomainException)
        {
            return SignInFailed(model.Username, target);
        }
        catch(Exception e)
        {
            //match = PasswordHashProvider.CheckPassword(model.Password, passwordHash, this);
            var q = 1;
            throw;
        }

        if (user is null || !IsAdministrator(user))
            return SignInFailed(model.Username, target);
        var keys = await SystemAccount.ExecuteAsync(() =>
            apiKeys.GetApiKeysByUserAsync(user.Id, cancellationToken));

        var key = keys.MaxBy(candidate => candidate.ExpirationDate);
        if (key is null)
            return SignInFailed(model.Username, target);

        Response.Cookies.Append(ApiKeyCookieMiddleware.CookieName, key.Value, new CookieOptions
        {
            HttpOnly = true,
            Secure = Request.IsHttps,
            SameSite = SameSiteMode.Strict,
            Path = CookiePath,
            Expires = new DateTimeOffset(DateTime.SpecifyKind(key.ExpirationDate, DateTimeKind.Utc))
        });
        ClearSenseNetAuthCookie();
        return LocalRedirect(target);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Logout(CancellationToken cancellationToken)
    {
        if (Request.Cookies.TryGetValue(ApiKeyCookieMiddleware.CookieName, out var key) &&
            !string.IsNullOrWhiteSpace(key))
        {
            try
            {
                // Revoke the presented browser credential, even if another credential resolved the current user.
                using var systemAccount = new SystemAccount();
                if (await apiKeys.GetUserByApiKeyAsync(key, cancellationToken) is not null)
                    await apiKeys.DeleteApiKeyAsync(key, cancellationToken);
            }
            catch (Exception error) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogError("Admin sign-out could not revoke the API key ({ErrorType}).", error.GetType().Name);
                return StatusCode(StatusCodes.Status503ServiceUnavailable, "Sign-out could not be completed. Please try again.");
            }
        }

        Response.Cookies.Delete(ApiKeyCookieMiddleware.CookieName, new CookieOptions { Path = CookiePath });
        ClearSenseNetAuthCookie();
        return LocalRedirect(Request.PathBase.Add(AdminPagesExtensions.LoginPath).ToUriComponent());
    }

    private static bool IsAdministrator(RepositoryUser? user) =>
        user is { Enabled: true } && user.Id != Identifiers.VisitorUserId && user.IsInGroup(Identifiers.AdministratorsGroupId);

    private string GetReturnUrl(string? returnUrl)
    {
        var dashboard = Request.PathBase.Add(AdminPagesExtensions.DashboardPath).ToUriComponent();
        if (returnUrl is null || !Url.IsLocalUrl(returnUrl))
            return dashboard;

        var queryStart = returnUrl.IndexOf('?');
        var path = queryStart < 0 ? returnUrl : returnUrl[..queryStart];
        return AdminPagesExtensions.IsDashboardPath(Request.PathBase, path) ? returnUrl : dashboard;
    }

    private IActionResult SignInFailed(string? username, string returnUrl)
    {
        ModelState.Clear();
        return View(nameof(Index), new AdminLoginModel
        {
            Username = username,
            ReturnUrl = returnUrl,
            Error = "Sign-in failed. Check your credentials and try again."
        });
    }

    private void ClearSenseNetAuthCookie()
    {
        if (Request.Cookies.ContainsKey(SenseNetAuthCookie))
            Response.Cookies.Delete(SenseNetAuthCookie);
    }
}
