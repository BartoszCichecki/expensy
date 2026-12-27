using Expensy.Services;

namespace Expensy.Web;

/// <summary>Request pipeline pieces that keep the app safe. Wired up in Program.cs.</summary>
public static class Security
{
    /// <summary>Name of the rate-limiting policy for login and first-run setup (10 attempts/minute per client IP).</summary>
    public const string LoginRateLimit = "login";

    /// <summary>Header every state-changing API request must carry (CSRF protection, see <see cref="UseApiGuard"/>).</summary>
    public const string CsrfHeader = "X-Expensy";

    /// <summary>API paths that work without being logged in.</summary>
    private static readonly string[] PublicApiPaths = ["/api/session", "/api/login", "/api/setup"];

    /// <summary>The only changes allowed while the admin views as another user.</summary>
    private static readonly string[] ViewAsAllowedPaths = ["/api/view-as/stop", "/api/logout", "/api/me/preferences"];

    private static string ContentSecurityPolicy(string tilesOrigin) =>
        "default-src 'self'; " +
        "script-src 'self'; " +                      // only our own scripts — no inline JS
        "style-src 'self' 'unsafe-inline'; " +       // inline style attributes are used for category colours
        $"img-src 'self' blob: data: {tilesOrigin}; " +
        "connect-src 'self'; worker-src 'self'; manifest-src 'self'; " +
        "object-src 'none'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'";

    /// <summary>Security headers on every response (no framing, no MIME sniffing, strict CSP).</summary>
    public static IApplicationBuilder UseSecurityHeaders(this IApplicationBuilder app, string tilesUrl)
    {
        var tiles = new Uri(tilesUrl.Replace("{z}", "0").Replace("{x}", "0").Replace("{y}", "0"));
        var policy = ContentSecurityPolicy(tiles.GetLeftPart(UriPartial.Authority));
        return app.Use(async (ctx, next) =>
        {
            var headers = ctx.Response.Headers;
            headers.XContentTypeOptions = "nosniff";
            headers.XFrameOptions = "DENY";
            headers["Referrer-Policy"] = "same-origin";
            headers["Permissions-Policy"] = "geolocation=(self), camera=(), microphone=(), payment=()";
            headers.ContentSecurityPolicy = policy;
            await next();
        });
    }

    /// <summary>
    /// Guards /api:
    ///  1. CSRF — state-changing requests must carry the X-Expensy header. Browsers only let our own pages add
    ///     a custom header; another site (even a sibling subdomain) can't without a CORS preflight.
    ///  2. Login — everything except <see cref="PublicApiPaths"/> needs a session; the user is then available
    ///     to endpoints via <c>ctx.CurrentUser()</c>.
    ///  3. "View as" is read-only — while the admin sees another user's data, nothing can be changed
    ///     (except <see cref="ViewAsAllowedPaths"/>).
    /// </summary>
    public static IApplicationBuilder UseApiGuard(this IApplicationBuilder app) => app.Use(async (ctx, next) =>
    {
        var request = ctx.Request;
        if (!request.Path.StartsWithSegments("/api"))
        {
            await next();
            return;
        }

        var changesState = !HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method);
        if (changesState && request.Headers[CsrfHeader] != "1")
        {
            await ApiErrors.Forbidden("csrf", $"Missing {CsrfHeader} header.").ExecuteAsync(ctx);
            return;
        }

        var isPublic = PublicApiPaths.Any(p => request.Path.StartsWithSegments(p));
        if (!isPublic && ctx.RequestServices.GetRequiredService<Auth>().Resolve(ctx) is null)
        {
            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        if (changesState && Auth.RealUser(ctx) is not null && !ViewAsAllowedPaths.Any(p => request.Path.StartsWithSegments(p)))
        {
            await ApiErrors.Forbidden("view_as_read_only", "Viewing as another user is read-only.").ExecuteAsync(ctx);
            return;
        }

        await next();
    });

    /// <summary>Restricts endpoints to the admin (403 for everyone else).</summary>
    public static TBuilder RequireAdmin<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder =>
        builder.AddEndpointFilter(async (context, next) =>
            context.HttpContext.CurrentUser().IsAdmin && Auth.RealUser(context.HttpContext) is null
                ? await next(context)
                : ApiErrors.AdminOnly());
}
