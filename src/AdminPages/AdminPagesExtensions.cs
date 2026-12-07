using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using SenseNet.AdminPages.Areas.Admin.Controllers;

namespace SenseNet.AdminPages;

public static class AdminPagesExtensions
{
    internal const string RootPath = "/admin";
    internal const string LoginPath = RootPath + "/login";
    internal const string DashboardPath = RootPath + "/index";
    internal const string IndexIntegrityPath = RootPath + "/index-integrity";

    private static readonly (string Name, string Path, string Action)[] DashboardRoutes =
    [
        ("SenseNetAdminDashboard", DashboardPath, nameof(DashboardController.Index)),
        ("SenseNetAdminHome", RootPath, nameof(DashboardController.Index)),
        ("SenseNetAdminIndexIntegrity", IndexIntegrityPath, nameof(DashboardController.IndexIntegrity)),
        ("SenseNetAdminQueryDemo", RootPath + "/query-demo", nameof(DashboardController.QueryDemo)),
        ("SenseNetAdminCalculator", RootPath + "/calculator", nameof(DashboardController.Calculator))
    ];

    public static IServiceCollection AddSenseNetAdminPages(this IServiceCollection services)
    {
        services.AddTransient<IStartupFilter, AdminAssetsStartupFilter>();
        services.AddControllersWithViews().AddApplicationPart(typeof(AdminPagesExtensions).Assembly);
        return services;
    }

    public static IApplicationBuilder UseSenseNetAdminPageAuthentication(this IApplicationBuilder app) =>
        app.UseMiddleware<ApiKeyCookieMiddleware>();

    public static IServiceCollection AddSenseNetIndexIntegrityApi(this IServiceCollection services)
    {
        services.AddControllers().AddApplicationPart(typeof(IndexIntegrityController).Assembly);
        services.AddAntiforgery();
        return services;
    }

    public static void MapSenseNetIndexIntegrityApi(this IEndpointRouteBuilder endpoints) =>
        endpoints.MapControllers();

    public static void MapSenseNetAdminPages(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapSenseNetIndexIntegrityApi();
        endpoints.MapAreaControllerRoute("SenseNetAdminLogin", "Admin", "admin/login",
            new { controller = "Login", action = "Index" });
        endpoints.MapAreaControllerRoute("SenseNetAdminLogout", "Admin", "admin/logout",
            new { controller = "Login", action = "Logout" });
        foreach (var route in DashboardRoutes)
            endpoints.MapAreaControllerRoute(route.Name, "Admin", route.Path.TrimStart('/'),
                new { controller = "Dashboard", action = route.Action });
    }

    internal static bool IsDashboardPath(PathString pathBase, string path) =>
        DashboardRoutes.Any(route => string.Equals(pathBase.Add(route.Path).ToUriComponent(), path,
            StringComparison.OrdinalIgnoreCase));
}

internal sealed class AdminAssetsStartupFilter : IStartupFilter
{
    private const string AssetPath = AdminPagesExtensions.RootPath + "/assets";
    private const string IndexIntegrityScript = "index-integrity.js";
    private static readonly EmbeddedFileProvider AssetFiles =
        new(typeof(AdminAssetsStartupFilter).Assembly, "SenseNet.AdminPages.Assets");

    internal static string IndexIntegrityScriptUrl { get; } =
        $"~{AssetPath}/{IndexIntegrityScript}?v={GetAssetVersion(IndexIntegrityScript)}";

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.UseStaticFiles(new StaticFileOptions
        {
            RequestPath = AssetPath,
            FileProvider = AssetFiles
        });
        next(app);
    };

    private static string GetAssetVersion(string name)
    {
        using var stream = AssetFiles.GetFileInfo(name).CreateReadStream();
        return Convert.ToHexString(SHA256.HashData(stream));
    }
}
