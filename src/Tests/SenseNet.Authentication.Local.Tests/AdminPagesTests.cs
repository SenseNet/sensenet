using System.Net;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SenseNet.AdminPages;
using SenseNet.Configuration;
using SenseNet.ContentRepository;
using SenseNet.ContentRepository.Security;
using SenseNet.ContentRepository.Security.ApiKeys;
using SenseNet.ContentRepository.Storage;
using SenseNet.ContentRepository.Storage.Data;
using SenseNet.ContentRepository.Storage.Security;
using SenseNet.Extensions.DependencyInjection;
using SenseNet.Tests.Core;
using Task = System.Threading.Tasks.Task;

namespace SenseNet.Authentication.Local.Tests;

[TestClass]
public partial class AdminPagesTests : TestBase
{
    [TestMethod]
    public Task AdminPages_LoadUsersPreservesCreationDateForPasswordSalt() => Test(async () =>
    {
        var creationDate = new DateTime(2020, 4, 5, 6, 7, 8, 120, DateTimeKind.Utc);
        var user = new User(User.Administrator.Parent)
        {
            Name = "admin-pages-creation-date",
            CreationDate = creationDate,
            VersionCreationDate = creationDate.AddDays(1),
            Email = "admin-pages-creation-date@example.invalid",
            Password = "test-password"
        };
        await user.SaveAsync(SavingMode.KeepVersion, CancellationToken.None);

        var users = await Providers.Instance.DataStore.LoadAdminPageUsersAsync([user.Path], CancellationToken.None);
        var loadedUser = users.Single();
        Assert.AreEqual(creationDate, loadedUser.CreationDate);
        Assert.AreEqual(user.Email, loadedUser.Email);
        Assert.AreNotEqual(user.VersionCreationDate, loadedUser.CreationDate);
        Assert.AreEqual(user.GetPasswordSalt(), loadedUser.CreationDate.ToString("yyyyMMddHHmmssff", CultureInfo.InvariantCulture));
    });

    [DataTestMethod]
    [DataRow("")]
    [DataRow("/portal")]
    public Task AdminPages_ApplyTheSameAccessRulesToBothDashboardRoutes(string pathBase) => TestAdminPageUserFallback(async () =>
    {
        var apiKeys = Providers.Instance.Services.GetRequiredService<IApiKeyManager>();
        var expires = DateTime.UtcNow.AddMinutes(10);
        var adminKey = await apiKeys.CreateApiKeyAsync(User.Administrator.Id, expires, CancellationToken.None);
        var (configuredUser, configuredKey) = await CreateUserRequiringFallbackAsync("AdminPagesConfiguredUser");
        var (_, unconfiguredKey) = await CreateUserRequiringFallbackAsync("AdminPagesUnconfiguredUser");
        using var server = CreateServer(apiKeys, pathBase, services => ConfigureAdminPageUsers(services, configuredUser.Path));
        using var client = CreateClient(server);

        foreach (var route in new[] { "/admin", "/admin/index" })
        {
            var target = pathBase + route + "?tab=account";
            using var visitor = await client.GetAsync(target);
            Assert.AreEqual(HttpStatusCode.Redirect, visitor.StatusCode);
            Assert.IsNotNull(visitor.Headers.Location);
            var login = new Uri(client.BaseAddress!, visitor.Headers.Location!);
            Assert.AreEqual(pathBase + "/admin/login", login.AbsolutePath);
            Assert.AreEqual(target, QueryHelpers.ParseQuery(login.Query)["returnUrl"].ToString());

            using var unconfigured = await GetWithApiKey(client, target, unconfiguredKey.Value);
            Assert.AreEqual(HttpStatusCode.Redirect, unconfigured.StatusCode);
            Assert.AreEqual(visitor.Headers.Location, unconfigured.Headers.Location);
            using var configured = await GetWithApiKey(client, target, configuredKey.Value);
            Assert.AreEqual(HttpStatusCode.OK, configured.StatusCode);
            var html = await configured.Content.ReadAsStringAsync();
            StringAssert.Contains(html, "Dashboard");
            StringAssert.Contains(html, WebUtility.HtmlEncode(configuredUser.Username));
            StringAssert.Contains(html, pathBase + "/admin/logout");
            StringAssert.Contains(html, pathBase + "/admin/index-integrity");
            var scriptLink = Regex.Match(html,
                $"src=\"({Regex.Escape(pathBase)}/admin/assets/index-integrity\\.js\\?v=([0-9A-F]{{64}}))\"");
            Assert.IsTrue(scriptLink.Success);
            if (pathBase.Length == 0)
            {
                using var script = await client.GetAsync(scriptLink.Groups[1].Value);
                Assert.AreEqual(HttpStatusCode.OK, script.StatusCode);
                var content = await script.Content.ReadAsByteArrayAsync();
                Assert.AreEqual(Convert.ToHexString(SHA256.HashData(content)), scriptLink.Groups[2].Value);
            }
            Assert.IsFalse(html.Contains("Demo pages", StringComparison.Ordinal));
            Assert.IsFalse(html.Contains(pathBase + "/admin/query-demo", StringComparison.Ordinal));
            Assert.IsFalse(html.Contains(pathBase + "/admin/calculator", StringComparison.Ordinal));
        }

        if (pathBase.Length == 0)
        {
            using var css = await client.GetAsync("/admin/assets/admin.css");
            Assert.AreEqual(HttpStatusCode.OK, css.StatusCode);
        }

        using var signedIn = await GetWithApiKey(client, pathBase + "/admin/login?returnUrl=" +
            Uri.EscapeDataString(pathBase + "/admin"), adminKey.Value);
        Assert.AreEqual(HttpStatusCode.Redirect, signedIn.StatusCode);
        Assert.AreEqual(pathBase + "/admin", signedIn.Headers.Location?.OriginalString);
    });

    [TestMethod]
    public Task AdminPages_IndexIntegrityUsesTheAdminRouteAndConfiguredAntiforgeryHeader() =>
        TestAdminPageUserFallback(async () =>
        {
            var apiKeys = Providers.Instance.Services.GetRequiredService<IApiKeyManager>();
            var (configuredUser, configuredKey) = await CreateUserRequiringFallbackAsync("IndexIntegrityConfiguredUser");
            var (_, unconfiguredKey) = await CreateUserRequiringFallbackAsync("IndexIntegrityUnconfiguredUser");
            using var server = CreateServer(apiKeys, "/portal", services =>
            {
                ConfigureAdminPageUsers(services, configuredUser.Path);
                services.AddAntiforgery(options => options.HeaderName = "X-Admin-Token");
            });
            using var client = CreateClient(server);
            const string pagePath = "/portal/admin/index-integrity";

            using var visitor = await client.GetAsync(pagePath);
            Assert.AreEqual(HttpStatusCode.Redirect, visitor.StatusCode);
            var login = new Uri(client.BaseAddress!, visitor.Headers.Location!);
            Assert.AreEqual(pagePath, QueryHelpers.ParseQuery(login.Query)["returnUrl"].ToString());

            using var unconfigured = await GetWithApiKey(client, pagePath, unconfiguredKey.Value);
            Assert.AreEqual(HttpStatusCode.Redirect, unconfigured.StatusCode);
            Assert.AreEqual(visitor.Headers.Location, unconfigured.Headers.Location);

            using var configured = await GetWithApiKey(client, pagePath, configuredKey.Value);
            Assert.AreEqual(HttpStatusCode.OK, configured.StatusCode);
            var html = WebUtility.HtmlDecode(await configured.Content.ReadAsStringAsync());
            StringAssert.Contains(html, "data-api=\"/portal/admin/index-integrity/\"");
            StringAssert.Contains(html, "data-token-header=\"X-Admin-Token\"");
            StringAssert.Matches(html, new Regex("data-token=\"[^\"]+\""));
            StringAssert.Matches(html, new Regex("src=\"/portal/admin/assets/index-integrity\\.js\\?v=[0-9A-F]{64}\""));
        });

    [DataTestMethod]
    [DataRow("", "/admin/index-integrity?view=types", "/admin/index-integrity?view=types", false)]
    [DataRow("/portal", "/admin", "/portal/admin/index", true)]
    public Task AdminPages_ShareBrowserKeyAcrossApplication(string pathBase, string returnUrl, string expectedTarget, bool useEmail) =>
        Test(builder => builder.UseAccessProvider(new UserAccessProvider()), async () =>
    {
        var apiKeys = Providers.Instance.Services.GetRequiredService<IApiKeyManager>();
        var previousKey = await apiKeys.CreateApiKeyAsync(User.Administrator.Id, DateTime.UtcNow.AddMinutes(10), CancellationToken.None);
        await AccessTokenVault.UpdateTokenAsync(previousKey.Value, DateTime.UtcNow.AddMinutes(-1), CancellationToken.None);
        var otherKey = await apiKeys.CreateApiKeyAsync(User.Administrator.Id, DateTime.UtcNow.AddMinutes(10), CancellationToken.None);
        var existingKeys = await apiKeys.GetApiKeysByUserAsync(User.Administrator.Id, CancellationToken.None);
        var expectedKey = existingKeys.MaxBy(key => key.ExpirationDate)!;
        const string operationsRoute = "/odata.svc/('Root')/help/GetOperations";
        const string apiRoute = "/api/current-user";
        using var server = CreateServer(apiKeys, pathBase, configureEndpoints: endpoints =>
        {
            endpoints.MapGet(operationsRoute, () => User.Current.Id.ToString(CultureInfo.InvariantCulture));
            endpoints.MapPost(apiRoute, () => User.Current.Id.ToString(CultureInfo.InvariantCulture));
        });
        using var client = CreateClient(server);
        var loginPath = pathBase + "/admin/login";
        var logoutPath = pathBase + "/admin/logout";
        var dashboardPath = pathBase + "/admin/index";
        var operationsPath = pathBase + operationsRoute + "?$format=table";
        var apiPath = pathBase + apiRoute;
        var loginUri = new Uri(client.BaseAddress!, loginPath);
        var operationsUri = new Uri(client.BaseAddress!, operationsPath);
        var apiUri = new Uri(client.BaseAddress!, apiPath);

        var admin = User.Administrator;
        var login = admin.Username;
        if (useEmail)
        {
            admin.Email = "admin-pages@example.invalid";
            await admin.SaveAsync(CancellationToken.None);
            login = admin.Email;
        }

        using var expired = await GetWithCookie(client, dashboardPath, "SenseNetApiKey=" + previousKey.Value);
        Assert.AreEqual(HttpStatusCode.Redirect, expired.StatusCode);
        using var loginPage = await client.GetAsync(loginPath);
        var (token, antiforgeryCookie) = await ReadForm(loginPage);
        var form = new Dictionary<string, string>
        {
            ["Username"] = login, ["Password"] = "wrong-password", ["ReturnUrl"] = returnUrl,
            ["__RequestVerificationToken"] = token
        };
        using var wrong = await PostForm(client, loginPath, antiforgeryCookie, form);
        Assert.AreEqual(HttpStatusCode.OK, wrong.StatusCode);
        var wrongHtml = await wrong.Content.ReadAsStringAsync();
        StringAssert.Contains(wrongHtml, "Sign-in failed.");
        Assert.IsFalse(wrongHtml.Contains(form["Password"], StringComparison.Ordinal));
        Assert.IsFalse(Cookies(wrong).Any(c => c.Name == "SenseNetApiKey"));

        form["Password"] = "admin";
        var withoutToken = new Dictionary<string, string>(form);
        withoutToken.Remove("__RequestVerificationToken");
        using var rejectedLogin = await PostForm(client, loginPath, antiforgeryCookie, withoutToken);
        Assert.AreEqual(HttpStatusCode.BadRequest, rejectedLogin.StatusCode);
        Assert.IsFalse(Cookies(rejectedLogin).Any(c => c.Name == "SenseNetApiKey"));

        var browser = new CookieContainer();
        browser.SetCookies(loginUri, $"SenseNetApiKey={previousKey.Value}; Path={pathBase}/admin; Secure");
        var earliestExpiry = DateTimeOffset.UtcNow.AddHours(2).ToUnixTimeSeconds();
        using var signedIn = await PostForm(client, loginPath,
            antiforgeryCookie + "; " + browser.GetCookieHeader(loginUri), form);
        var latestExpiry = DateTimeOffset.UtcNow.AddHours(2).ToUnixTimeSeconds();
        Assert.AreEqual(HttpStatusCode.Redirect, signedIn.StatusCode);
        Assert.AreEqual(expectedTarget, signedIn.Headers.Location?.OriginalString);
        var signInCookies = Cookies(signedIn).Where(c => c.Name == "SenseNetApiKey").ToArray();
        var keyCookie = signInCookies.Single(c => c.Path == "/");
        Assert.IsTrue(keyCookie.Secure && keyCookie.HttpOnly);
        Assert.AreEqual(Microsoft.Net.Http.Headers.SameSiteMode.Strict, keyCookie.SameSite);
        Assert.IsTrue(expectedKey.Value == keyCookie.Value.ToString(), "Expected the existing key with the latest expiry.");
        var cookieExpiry = keyCookie.Expires?.ToUnixTimeSeconds();
        Assert.IsTrue(cookieExpiry >= earliestExpiry && cookieExpiry <= latestExpiry,
            $"Expected the cookie to expire two hours after sign-in, got {keyCookie.Expires:O}.");
        foreach (var cookie in signInCookies)
            browser.SetCookies(loginUri, cookie.ToString());

        var browserCookie = browser.GetCookieHeader(loginUri);
        Assert.AreEqual(keyCookie.Name + "=" + keyCookie.Value, browserCookie);
        using var dashboard = await GetWithCookie(client, dashboardPath, browserCookie + "; " + antiforgeryCookie);
        Assert.AreEqual(HttpStatusCode.OK, dashboard.StatusCode);
        var dashboardHtml = WebUtility.HtmlDecode(await dashboard.Content.ReadAsStringAsync());
        StringAssert.Contains(dashboardHtml, $"href=\"{operationsPath}\"");
        Assert.IsFalse(dashboardHtml.Contains("Signed in as", StringComparison.Ordinal));
        var expectedUserId = admin.Id.ToString(CultureInfo.InvariantCulture);
        using var operations = await GetWithCookie(client, operationsPath, browser.GetCookieHeader(operationsUri));
        Assert.AreEqual(HttpStatusCode.OK, operations.StatusCode);
        Assert.AreEqual(expectedUserId, await operations.Content.ReadAsStringAsync());
        using var api = await PostForm(client, apiPath, browser.GetCookieHeader(apiUri), new());
        Assert.AreEqual(HttpStatusCode.OK, api.StatusCode);
        Assert.AreEqual(expectedUserId, await api.Content.ReadAsStringAsync());
        var (logoutToken, _) = await ReadForm(dashboard, antiforgeryCookie);
        using var getLogout = await GetWithCookie(client, logoutPath, browserCookie);
        Assert.AreEqual(HttpStatusCode.MethodNotAllowed, getLogout.StatusCode);
        using var missingToken = await PostForm(client, logoutPath, browserCookie, new Dictionary<string, string>());
        Assert.AreEqual(HttpStatusCode.BadRequest, missingToken.StatusCode);

        using var loggedOut = await PostForm(client, logoutPath, browserCookie + "; " + antiforgeryCookie,
            new Dictionary<string, string> { ["__RequestVerificationToken"] = logoutToken });
        Assert.AreEqual(HttpStatusCode.Redirect, loggedOut.StatusCode);
        Assert.AreEqual(loginPath, loggedOut.Headers.Location?.OriginalString);
        var signOutCookies = Cookies(loggedOut).Where(c => c.Name == "SenseNetApiKey").ToArray();
        CollectionAssert.AreEquivalent(new[] { "/", pathBase + "/admin" },
            signOutCookies.Select(c => c.Path.ToString()).ToArray());
        foreach (var cookie in signOutCookies)
            browser.SetCookies(loginUri, cookie.ToString());
        Assert.AreEqual(string.Empty, browser.GetCookieHeader(operationsUri));
        using var afterLogout = await client.GetAsync(dashboardPath);
        Assert.AreEqual(HttpStatusCode.Redirect, afterLogout.StatusCode);
        using var explicitKey = await GetWithApiKey(client, dashboardPath, otherKey.Value);
        Assert.AreEqual(HttpStatusCode.OK, explicitKey.StatusCode);
    });

    [DataTestMethod]
    [DataRow("/admin/query-demo")]
    [DataRow("/admin/calculator")]
    public Task AdminPages_RemovedDemoRoutesReturnNotFound(string route) =>
        Test(builder => builder.UseAccessProvider(new UserAccessProvider()), async () =>
        {
            var apiKeys = Providers.Instance.Services.GetRequiredService<IApiKeyManager>();
            var key = await apiKeys.CreateApiKeyAsync(User.Administrator.Id, DateTime.UtcNow.AddMinutes(10), CancellationToken.None);
            using var server = CreateServer(apiKeys, "/portal");
            using var client = CreateClient(server);
            var target = "/portal" + route;

            using var visitor = await client.GetAsync(target);
            Assert.AreEqual(HttpStatusCode.NotFound, visitor.StatusCode);

            using var admin = await GetWithApiKey(client, target, key.Value);
            Assert.AreEqual(HttpStatusCode.NotFound, admin.StatusCode);
        });

    private Task TestAdminPageUserFallback(Func<Task> test) =>
        Test2(services => services.AddSenseNetDataStore<UnavailableAdminUsersDataStore>(),
            builder => builder.UseAccessProvider(new UserAccessProvider()), test);

    private static async Task<(User User, ApiKey Key)> CreateUserRequiringFallbackAsync(string name)
    {
        var user = new User(User.Administrator.Parent) { Name = name, Enabled = true };
        await user.SaveAsync(CancellationToken.None);
        Assert.IsFalse(user.IsInGroup(Identifiers.AdministratorsGroupId));
        var apiKeys = Providers.Instance.Services.GetRequiredService<IApiKeyManager>();
        var key = await apiKeys.CreateApiKeyAsync(user.Id, DateTime.UtcNow.AddMinutes(10), CancellationToken.None);
        ((UnavailableAdminUsersDataStore)Providers.Instance.DataStore).UnavailableUserIds.Add(user.Id);
        return (user, key);
    }

    private static void ConfigureAdminPageUsers(IServiceCollection services, params string[] paths)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(paths.Select((path, index) =>
            new KeyValuePair<string, string?>($"sensenet:authentication:AdminPagesUsers:{index}", path))).Build();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSenseNetApiKeyManager<AdminPageApiKeyManager>();
    }

    private sealed class UnavailableAdminUsersDataStore(DataProvider provider, ILogger<DataStore> logger)
        : DataStore(provider, logger), IDataStore
    {
        public HashSet<int> UnavailableUserIds { get; } = [];

        Task<NodeHead> IDataStore.LoadNodeHeadAsync(int nodeId, CancellationToken cancel)
        {
            if (UnavailableUserIds.Contains(nodeId))
                throw new InvalidOperationException("Simulated repository user load failure.");

            return base.LoadNodeHeadAsync(nodeId, cancel);
        }
    }

    private static TestServer CreateServer(IApiKeyManager apiKeys, string pathBase,
        Action<IServiceCollection>? configureServices = null, Action<IEndpointRouteBuilder>? configureEndpoints = null,
        bool apiOnly = false) =>
        new(new WebHostBuilder()
            .ConfigureServices(services =>
            {
                services.AddDataProtection().UseEphemeralDataProtectionProvider();
                services.AddAuthentication();
                services.AddSenseNetPasswordValidation();
                services.AddSingleton(apiKeys);
                if (apiOnly)
                    services.AddSenseNetIndexIntegrityApi();
                else
                    services.AddSenseNetAdminPages();
                configureServices?.Invoke(services);
            })
            .Configure(app =>
            {
                if (pathBase.Length > 0)
                    app.UsePathBase(pathBase);
                app.UseRouting();
                app.UseSenseNetAdminPageAuthentication();
                app.UseSenseNetAuthentication();
                app.UseEndpoints(endpoints =>
                {
                    if (apiOnly)
                        endpoints.MapSenseNetIndexIntegrityApi();
                    else
                        endpoints.MapSenseNetAdminPages();
                    configureEndpoints?.Invoke(endpoints);
                });
            }));

    private static HttpClient CreateClient(TestServer server)
    {
        var client = server.CreateClient();
        client.BaseAddress = new Uri("https://repository.example");
        return client;
    }

    private static async Task<HttpResponseMessage> GetWithApiKey(HttpClient client, string path, string key)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("apikey", key);
        return await client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> GetWithCookie(HttpClient client, string path, string cookie)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("Cookie", cookie);
        return await client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> PostForm(HttpClient client, string path, string cookie, Dictionary<string, string> form)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new FormUrlEncodedContent(form) };
        request.Headers.Add("Cookie", cookie);
        return await client.SendAsync(request);
    }

    private static IList<SetCookieHeaderValue> Cookies(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Set-Cookie", out var values)
            ? SetCookieHeaderValue.ParseList(values.ToList())
            : Array.Empty<SetCookieHeaderValue>();

    private static async Task<(string Token, string Cookie)> ReadForm(HttpResponseMessage response, string? cookie = null)
    {
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        var token = Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;
        Assert.IsFalse(string.IsNullOrEmpty(token));
        var antiforgery = Cookies(response).SingleOrDefault(c =>
            c.Name.ToString().StartsWith(".AspNetCore.Antiforgery.", StringComparison.Ordinal));
        return (WebUtility.HtmlDecode(token), antiforgery == null ? cookie! : antiforgery.Name + "=" + antiforgery.Value);
    }
}
