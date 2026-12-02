using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace SenseNet.AdminPages;

internal sealed class ApiKeyCookieMiddleware(RequestDelegate next)
{
    internal const string CookieName = "SenseNetApiKey";
    internal const string ApiKeyHeader = "apikey";

    public Task InvokeAsync(HttpContext context)
    {
        var request = context.Request;
        if (request.Path.StartsWithSegments(AdminPagesExtensions.RootPath) &&
            string.Equals(context.GetRouteValue("area") as string, "Admin", StringComparison.OrdinalIgnoreCase) &&
            !request.Headers.ContainsKey(ApiKeyHeader) && !request.Query.ContainsKey(ApiKeyHeader) &&
            request.Cookies.TryGetValue(CookieName, out var key) && !string.IsNullOrWhiteSpace(key))
        {
            request.Headers[ApiKeyHeader] = key;
            request.Headers["X-Authentication-Type"] = "Apikey";
        }

        return next(context);
    }
}
