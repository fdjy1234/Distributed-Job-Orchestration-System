namespace SkiJobControl.Console.Middleware;

/// <summary>Adds defensive HTTP response headers, including a strict Content-Security-Policy for the operator UI.</summary>
public sealed class SecurityHeadersMiddleware
{
    // The UI only loads same-origin scripts/styles (SignalR client is vendored under wwwroot/lib).
    public const string ContentSecurityPolicy =
        "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data:; " +
        "connect-src 'self' ws: wss:; object-src 'none'; base-uri 'self'; form-action 'self'; frame-ancestors 'none'";

    // Swagger UI ships inline scripts/styles, so it gets a relaxed policy (and is only mapped in Development).
    private const string SwaggerPolicy =
        "default-src 'self'; script-src 'self' 'unsafe-inline'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; frame-ancestors 'none'";

    private readonly RequestDelegate _next;

    public SecurityHeadersMiddleware(RequestDelegate next) => _next = next;

    public Task InvokeAsync(HttpContext context)
    {
        var headers = context.Response.Headers;
        headers.XContentTypeOptions = "nosniff";
        headers.XFrameOptions = "DENY";
        headers["Referrer-Policy"] = "no-referrer";
        headers["Cross-Origin-Opener-Policy"] = "same-origin";
        headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
        headers.ContentSecurityPolicy = context.Request.Path.StartsWithSegments("/swagger")
            ? SwaggerPolicy
            : ContentSecurityPolicy;
        return _next(context);
    }
}
