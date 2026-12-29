namespace LockService.WebApp;

public static class WebAppEndpoints
{
    public const string ContentSecurityPolicy =
        "default-src 'self'; style-src 'unsafe-inline'; script-src 'unsafe-inline'; worker-src 'self'; img-src 'self' data:; connect-src 'self'; frame-ancestors 'none'";

    public static WebApplication MapFocusLockWebApp(this WebApplication app, bool enabled = true)
    {
        ArgumentNullException.ThrowIfNull(app);
        if (!enabled)
        {
            return app;
        }

        app.MapGet("/app", (HttpContext context) =>
        {
            ApplySecurityHeaders(context.Response, "no-store");
            return Results.Text(WebAppAssets.IndexHtml, "text/html; charset=utf-8");
        });

        app.MapGet("/app/manifest.json", (HttpContext context) =>
        {
            ApplySecurityHeaders(context.Response, "no-cache");
            return Results.Text(WebAppAssets.ManifestJson, "application/manifest+json");
        });

        app.MapGet("/app/sw.js", (HttpContext context) =>
        {
            ApplySecurityHeaders(context.Response, "no-cache");
            context.Response.Headers["Service-Worker-Allowed"] = "/app";
            return Results.Text(WebAppAssets.ServiceWorkerJs, "application/javascript; charset=utf-8");
        });

        app.MapGet("/app/icon.svg", (HttpContext context) =>
        {
            ApplySecurityHeaders(context.Response, "public, max-age=86400");
            return Results.Text(WebAppAssets.IconSvg, "image/svg+xml");
        });

        return app;
    }

    private static void ApplySecurityHeaders(HttpResponse response, string cacheControl)
    {
        response.Headers["X-Content-Type-Options"] = "nosniff";
        response.Headers["X-Frame-Options"] = "DENY";
        response.Headers["Referrer-Policy"] = "no-referrer";
        response.Headers["Content-Security-Policy"] = ContentSecurityPolicy;
        response.Headers["Cache-Control"] = cacheControl;
    }
}
