using System.Net;

namespace LauncherPackerUploadReceiver.Services;

public static class ManagementPage
{
    public static void MapLauncherManagement(this WebApplication app)
    {
        using var page = typeof(ManagementPage).Assembly.GetManifestResourceStream("NHLauncher.Management.html")!;
        using var reader = new StreamReader(page);
        var html = reader.ReadToEnd();
        app.MapGet("/manage", (HttpContext context) =>
        {
            var ip = context.Connection.RemoteIpAddress;
            if (ip == null || !IPAddress.IsLoopback(ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip))
                return Results.NotFound();
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers.ContentSecurityPolicy = "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
            return Results.Content(html, "text/html; charset=utf-8");
        });
    }
}
