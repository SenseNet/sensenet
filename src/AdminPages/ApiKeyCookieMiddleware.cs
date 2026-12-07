using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace SenseNet.AdminPages;

internal sealed class ApiKeyCookieMiddleware(RequestDelegate next)
{
    internal const string CookieName = "SenseNetApiKey";
    internal const string ApiKeyHeader = "apikey";
    private static readonly object CookieAuthenticationKey = new();

    internal static bool UsesCookie(HttpContext context) => context.Items.ContainsKey(CookieAuthenticationKey);

    public Task InvokeAsync(HttpContext context)
    {
        var request = context.Request;
        if (!request.Headers.ContainsKey(ApiKeyHeader) && !request.Query.ContainsKey(ApiKeyHeader) &&
            request.Cookies.TryGetValue(CookieName, out var key) && !string.IsNullOrWhiteSpace(key))
        {
            request.Headers[ApiKeyHeader] = key;
            request.Headers["X-Authentication-Type"] = "Apikey";
            context.Items[CookieAuthenticationKey] = true;
        }

        return next(context);
    }
}
