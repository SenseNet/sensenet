using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing.Matching;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using SenseNet.AdminPages.Areas.Admin.Models;
using SenseNet.Configuration;
using SenseNet.ContentRepository.Security.ApiKeys;
using SenseNet.ContentRepository.Storage.DataModel;
using SenseNet.ContentRepository.Storage.Security;
using SenseNet.Services.Core.Authentication;
using SenseNet.Services.Core.Operations;
using System.Globalization;
using System.Threading.Channels;
using static System.Runtime.InteropServices.JavaScript.JSType;
using RepositoryUser = SenseNet.ContentRepository.User;

namespace SenseNet.AdminPages.Areas.Admin.Controllers;

[Area("Admin")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class LoginController(IApiKeyManager apiKeys, AdminPageUserLoader userLoader, ILogger<LoginController> logger,
    PasswordValidationLimiter passwordValidationLimiter) : Controller
{
    private const string SenseNetAuthCookie = ".sn.auth";
    private const string CookiePath = "/";
    private const int ApiKeyCookieLifetimeMinutes = 120;

    private class AdminPagesPasswordSaltProvider(AdminPageUserData user) : IPasswordSaltProvider
    {
        public string GetPasswordSalt()
        {
            return user.CreationDate.ToString("yyyyMMddHHmmssff", CultureInfo.InvariantCulture);
        }
    }

    [HttpGet]
    public async Task<IActionResult> Index(string? returnUrl)
    {
        var target = GetReturnUrl(returnUrl);
        return await IsAdministrator(RepositoryUser.Current as RepositoryUser, HttpContext.RequestAborted)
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

        ApiKey? key;
        try
        {
            var user = await BsTools.LoginByNameOrEmailAsync<RepositoryUser>(
                model.Username!, model.Password!, null, HttpContext, logger, cancellationToken);
            if (user is null || !await IsAdministrator(user, HttpContext.RequestAborted))
                return SignInFailed(model.Username, target);

            var keys = await SystemAccount.ExecuteAsync(() =>
                apiKeys.GetApiKeysByUserAsync(user.Id, cancellationToken));
            key = keys.MaxBy(candidate => candidate.ExpirationDate);
        }
        catch (MissingDomainException)
        {
            return SignInFailed(model.Username, target);
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Standard admin sign-in failed ({ErrorType}): {Message}", error.GetType().Name, error.Message);
            key = await CustomLogin(model.Username!, model.Password!, cancellationToken);
        }

        if (key is null)
            return SignInFailed(model.Username, target);

        if (Request.Cookies.ContainsKey(ApiKeyCookieMiddleware.CookieName))
            DeleteLegacyApiKeyCookie();

        var cookieOptions = CreateApiKeyCookieOptions(CookiePath);
        cookieOptions.Expires = DateTimeOffset.UtcNow.AddMinutes(ApiKeyCookieLifetimeMinutes);
        Response.Cookies.Append(ApiKeyCookieMiddleware.CookieName, key.Value, cookieOptions);
        ClearSenseNetAuthCookie();
        return LocalRedirect(target);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public IActionResult Logout()
    {
        Response.Cookies.Delete(ApiKeyCookieMiddleware.CookieName, CreateApiKeyCookieOptions(CookiePath));
        DeleteLegacyApiKeyCookie();
        ClearSenseNetAuthCookie();
        return LocalRedirect(Request.PathBase.Add(AdminPagesExtensions.LoginPath).ToUriComponent());
    }

    private async Task<ApiKey?> CustomLogin(string username, string password, CancellationToken cancel)
    {
        // Load configured users
        IReadOnlyList<AdminPageUserData> candidates;
        try
        {
            candidates = await userLoader.LoadAsync(cancel);
        }
        catch (Exception error) when (!cancel.IsCancellationRequested)
        {
            logger.LogWarning("Configured admin page users could not be loaded ({ErrorType}).", error.GetType().Name);
            return null;
        }

        var user = FindConfiguredUser(candidates, username);
        if (user is not { Enabled: true })
        {
            logger.LogInformation("Login failed: {LoginName}", username);
            return null;
        }

        PasswordValidationLimiter.Attempt attempt;
        try
        {
            attempt = passwordValidationLimiter.CheckAttempt(user.NodeId);
        }
        catch (PasswordValidationThrottledException)
        {
            logger.LogInformation("Login failed: {LoginName}", username);
            return null;
        }

        // Check password
        var saltProvider = new AdminPagesPasswordSaltProvider(user);
        if (!PasswordHashProvider.CheckPassword(password, user.PasswordHash, saltProvider))
        {
            logger.LogInformation("Login failed: {LoginName}", username);
            return null;
        }

        attempt.CompleteSuccessfully();

        // Get the user's accessTokens
        var allTokens = await AccessTokenVault.GetAllTokensAsync(user.NodeId, cancel).ConfigureAwait(false);
        var token = allTokens
            .Where(t => t.Feature == "apikey")
            .MaxBy(t => t.ExpirationDate);

        // Returns the apiKey by the matched accessToken
        return token == null ? null : new ApiKey
        {
            Value = token.Value,
            CreationDate = token.CreationDate,
            ExpirationDate = token.ExpirationDate
        };
    }

    private static AdminPageUserData? FindConfiguredUser(IReadOnlyList<AdminPageUserData> candidates, string username)
    {
        var separator = username.IndexOf('\\');
        var domain = separator >= 0 ? username[..separator] : null;
        var loginName = separator >= 0 ? username[(separator + 1)..] : username;
        var policy = IdentityManagement.DomainUsagePolicy;
        if (string.IsNullOrWhiteSpace(domain) && policy == DomainUsagePolicy.DefaultDomain)
            domain = IdentityManagement.DefaultDomain;

        var namedUsers = candidates.Where(user => !string.IsNullOrEmpty(user.LoginName) &&
            string.Equals(user.LoginName, loginName, StringComparison.OrdinalIgnoreCase) &&
            (string.IsNullOrWhiteSpace(domain)
                ? policy != DomainUsagePolicy.MandatoryDomain
                : string.Equals(user.Domain, domain, StringComparison.OrdinalIgnoreCase)))
            .Take(2).ToArray();
        if (namedUsers.Length > 0)
            return namedUsers.Length == 1 ? namedUsers[0] : null;

        var emailUsers = candidates.Where(user => !string.IsNullOrEmpty(user.Email) &&
            string.Equals(user.Email, username, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return emailUsers.Length == 1 ? emailUsers[0] : null;
    }

    private async Task<bool> IsAdministrator(RepositoryUser? user, CancellationToken cancel)
    {
        //return user is { Enabled: true } && user.Id != Identifiers.VisitorUserId && user.IsInGroup(Identifiers.AdministratorsGroupId);
        if (!user.Enabled || user.Id is Identifiers.VisitorUserId or Identifiers.StartupUserId)
            return false;

        try
        {
            if (!user.IsInGroup(SenseNet.ContentRepository.Group.Administrators))
                return false;
            return true;
        }
        catch // do nothing
        {
        }

        try
        {
            var candidates = await userLoader.LoadAsync(cancel).ConfigureAwait(false);
            if (candidates == null)
                return false;
            var adminPageUser = candidates.FirstOrDefault(u => u.Path.Equals(user.Path, StringComparison.OrdinalIgnoreCase));
            if (adminPageUser == null)
                return false;
        }
        catch (Exception error) when (!cancel.IsCancellationRequested)
        {
            logger.LogWarning("Configured admin page users could not be loaded ({ErrorType}).", error.GetType().Name);
            return false;
        }

        return true;
    }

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
            Error = "Sign-in failed. Check your credentials and try again." +
            " This page can only be used by members of the Administrators group."
        });
    }

    private CookieOptions CreateApiKeyCookieOptions(string path) => new()
    {
        HttpOnly = true,
        Secure = Request.IsHttps,
        SameSite = SameSiteMode.Strict,
        Path = path
    };

    private void DeleteLegacyApiKeyCookie()
    {
        var path = Request.PathBase.Add(AdminPagesExtensions.RootPath).ToUriComponent();
        Response.Cookies.Delete(ApiKeyCookieMiddleware.CookieName, CreateApiKeyCookieOptions(path));
    }

    private void ClearSenseNetAuthCookie()
    {
        if (Request.Cookies.ContainsKey(SenseNetAuthCookie))
            Response.Cookies.Delete(SenseNetAuthCookie);
    }
}
