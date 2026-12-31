using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.StaticFiles;

namespace PublicLobby.Hosting;

// Cache headers for wwwroot, for browsers and for Railway's CDN in front of the lobby.
//
// Pages link a file as /app.css?v=<hash of its content> (asp-append-version). That address never changes
// meaning, so it may be kept for a year. During a deploy, though, a page from the new container can ask the
// OLD one for the new address: the old container must not have its old file stored under it, so the long life
// is given only when the hash asked for is the hash of the file being sent.
//
// Pages themselves send no cache header, and the CDN then never stores them. They differ per visitor.
public static class StaticAssets
{
    const string Forever = "public, max-age=31536000, immutable";
    const string Briefly = "public, max-age=300, stale-while-revalidate=3600";

    public static void UseLobbyStaticFiles(this WebApplication app)
    {
        var versions = app.Services.GetRequiredService<IFileVersionProvider>();
        app.UseStaticFiles(new StaticFileOptions { OnPrepareResponse = ctx => SetCacheHeader(ctx, versions) });
    }

    static void SetCacheHeader(StaticFileResponseContext ctx, IFileVersionProvider versions)
    {
        var request = ctx.Context.Request;
        var path = request.Path.Value!;
        var current =
            request.Query.ContainsKey("v")
            && versions.AddFileVersionToPath(request.PathBase, path) == $"{path}?v={request.Query["v"]}";
        ctx.Context.Response.Headers.CacheControl = current ? Forever : Briefly;
    }
}
