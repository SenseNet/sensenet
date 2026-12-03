using System.Net;
using System.Reflection;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SenseNet.AdminPages.Areas.Admin.Controllers;
using SenseNet.Configuration;
using SenseNet.ContentRepository;
using SenseNet.ContentRepository.Security;
using SenseNet.ContentRepository.Security.ApiKeys;
using SenseNet.Extensions.DependencyInjection;
using SenseNet.Services.Core.Authentication;
using SenseNet.Testing;
using Task = System.Threading.Tasks.Task;

namespace SenseNet.Authentication.Local.Tests;

public partial class AdminPagesTests
{
    [DataTestMethod]
    [DataRow("admin")]
    [DataRow("BUILTIN\\ADMIN")]
    [DataRow("ADMIN-PAGES@EXAMPLE.INVALID")]
    public Task AdminPages_CustomLoginAcceptsNamesAndEmail(string username) =>
        Test(builder => builder.UseAccessProvider(new UserAccessProvider()), async () =>
        {
            var admin = User.Administrator;
            admin.Email = "admin-pages@example.invalid";
            await admin.SaveAsync(CancellationToken.None);
            var apiKeys = Providers.Instance.Services.GetRequiredService<IApiKeyManager>();
            await apiKeys.DeleteApiKeysByUserAsync(admin.Id, CancellationToken.None);
            var key = await apiKeys.CreateApiKeyAsync(admin.Id, DateTime.UtcNow.AddMinutes(10), CancellationToken.None);
            using var server = CreateCustomLoginServer(apiKeys, Repository.Root.Path, admin.Path);
            using var client = CreateClient(server);
            using var login = await client.GetAsync("/admin/login");
            var (token, cookie) = await ReadForm(login);

            using var result = await PostForm(client, "/admin/login", cookie, new Dictionary<string, string>
            {
                ["Username"] = username, ["Password"] = "admin", ["__RequestVerificationToken"] = token
            });
            Assert.AreEqual(HttpStatusCode.Redirect, result.StatusCode);
            Assert.AreEqual(key.Value, Cookies(result).Single(value => value.Name == "SenseNetApiKey").Value.ToString());
        });

    [TestMethod]
    public Task AdminPages_CustomLoginSharesTheAccountAttemptLimit() =>
        Test(builder => builder.UseAccessProvider(new UserAccessProvider()), async () =>
        {
            var admin = User.Administrator;
            admin.Email = "admin-pages@example.invalid";
            await admin.SaveAsync(CancellationToken.None);
            var apiKeys = Providers.Instance.Services.GetRequiredService<IApiKeyManager>();
            await apiKeys.CreateApiKeyAsync(admin.Id, DateTime.UtcNow.AddMinutes(10), CancellationToken.None);
            using var server = CreateCustomLoginServer(apiKeys, admin.Path);
            using var client = CreateClient(server);
            using var login = await client.GetAsync("/admin/login");
            var (token, cookie) = await ReadForm(login);

            // Successful checks release their own reservations, even across login aliases.
            foreach (var username in new[] { "admin", "builtin\\admin", admin.Email })
            {
                using var result = await PostForm(client, "/admin/login", cookie, new Dictionary<string, string>
                {
                    ["Username"] = username, ["Password"] = "admin", ["__RequestVerificationToken"] = token
                });
                Assert.AreEqual(HttpStatusCode.Redirect, result.StatusCode);
            }

            var limiter = server.Services.GetRequiredService<PasswordValidationLimiter>();
            limiter.CheckAttempt(admin.Id);
            using var wrong = await PostForm(client, "/admin/login", cookie, new Dictionary<string, string>
            {
                ["Username"] = "admin", ["Password"] = "wrong", ["__RequestVerificationToken"] = token
            });
            Assert.AreEqual(HttpStatusCode.OK, wrong.StatusCode);

            using var blocked = await PostForm(client, "/admin/login", cookie, new Dictionary<string, string>
            {
                ["Username"] = admin.Email, ["Password"] = "admin", ["__RequestVerificationToken"] = token
            });
            Assert.AreEqual(HttpStatusCode.OK, blocked.StatusCode);
            Assert.IsFalse(Cookies(blocked).Any(value => value.Name == "SenseNetApiKey"));
            StringAssert.Contains(await blocked.Content.ReadAsStringAsync(), "Sign-in failed.");
            Assert.ThrowsException<PasswordValidationThrottledException>(() => limiter.CheckAttempt(admin.Id));
        });

    [TestMethod]
    public Task AdminPages_CustomLoginRejectsMissingAndAmbiguousNames() => Test(async () =>
    {
        using var domainPolicy = new Swindler<DomainUsagePolicy>(DomainUsagePolicy.NoDomain,
            () => IdentityManagement.DomainUsagePolicy, value => IdentityManagement.DomainUsagePolicy = value);
        using var defaultDomain = new Swindler<string>("BuiltIn",
            () => IdentityManagement.DefaultDomain, value => IdentityManagement.DefaultDomain = value);
        var admin = User.Administrator;
        admin.Email = "duplicate-admin@example.invalid";
        await admin.SaveAsync(CancellationToken.None);
        var domain = new Domain(Repository.ImsFolder) { Name = "OtherAdminDomain" };
        await domain.SaveAsync(CancellationToken.None);
        var other = new User(domain)
        {
            Name = "other-admin", LoginName = admin.LoginName, Enabled = true,
            Password = "other-password", Email = admin.Email
        };
        await other.SaveAsync(CancellationToken.None);
        var apiKeys = Providers.Instance.Services.GetRequiredService<IApiKeyManager>();
        await apiKeys.DeleteApiKeysByUserAsync(admin.Id, CancellationToken.None);
        var key = await apiKeys.CreateApiKeyAsync(admin.Id, DateTime.UtcNow.AddMinutes(10), CancellationToken.None);
        using var server = CreateCustomLoginServer(apiKeys, Repository.Root.Path, admin.Path, other.Path);
        var controller = ActivatorUtilities.CreateInstance<LoginController>(server.Services);

        // Exercise the fallback directly when the healthy primary lookup would reject ambiguity first.
        async Task<ApiKey?> CustomLogin(string username) => await (Task<ApiKey?>)typeof(LoginController)
            .GetMethod("CustomLogin", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(controller, [username, "admin", CancellationToken.None])!;

        Assert.IsNull(await CustomLogin("unknown-admin"));
        Assert.IsNull(await CustomLogin("admin"));
        Assert.IsNull(await CustomLogin(admin.Email));
        Assert.AreEqual(key.Value, (await CustomLogin("builtin\\admin"))?.Value);
        IdentityManagement.DomainUsagePolicy = DomainUsagePolicy.DefaultDomain;
        Assert.AreEqual(key.Value, (await CustomLogin("admin"))?.Value);
        IdentityManagement.DomainUsagePolicy = DomainUsagePolicy.MandatoryDomain;
        Assert.IsNull(await CustomLogin("admin"));
        Assert.AreEqual(key.Value, (await CustomLogin("builtin\\admin"))?.Value);
    });

    private static TestServer CreateCustomLoginServer(IApiKeyManager apiKeys, params string[] paths) =>
        CreateServer(apiKeys, "", services =>
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(paths.Select((path, index) =>
                new KeyValuePair<string, string?>("sensenet:authentication:AdminPagesUsers:" + index, path))).Build();
            services.AddSingleton<IConfiguration>(configuration);
            services.Configure<PasswordValidationOptions>(options => options.AttemptsPerMinutePerAccount = 2);
            services.AddSingleton(new PasswordValidationTiming(new FailingTimingClock()));
        });

    private sealed class FailingTimingClock : TimeProvider
    {
        public override long GetTimestamp() => throw new InvalidOperationException("Simulated primary login failure.");
    }
}
