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

    private static readonly (string Name, string Path, string Action)[] DashboardRoutes =
    [
        ("SenseNetAdminDashboard", DashboardPath, nameof(DashboardController.Index)),
        ("SenseNetAdminHome", RootPath, nameof(DashboardController.Index)),
        ("SenseNetAdminIndexIntegrity", RootPath + "/index-integrity", nameof(DashboardController.IndexIntegrity)),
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

    public static void MapSenseNetAdminPages(this IEndpointRouteBuilder endpoints)
    {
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
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.UseStaticFiles(new StaticFileOptions
        {
            RequestPath = AdminPagesExtensions.RootPath + "/assets",
            FileProvider = new EmbeddedFileProvider(typeof(AdminPagesExtensions).Assembly, "SenseNet.AdminPages.Assets")
        });
        next(app);
    };
}
