using System.Text.RegularExpressions;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Net.Http.Headers;

namespace TheKrystalShip.Agent.Plugin;

/// <summary>
/// Serves a static site bundle (the standalone assistant site) from a directory the plugin names.
/// </summary>
/// <remarks>
/// <para>
/// A request for a file in the directory gets the file. A request for a path with no file extension that
/// matches no file gets <c>index.html</c> (the single-page app resolves it); one with an extension that
/// matches no file is <c>404</c>, so a missing script is never answered with a page of HTML.
/// </para>
/// <para>
/// Caching follows what a bundler emits: a file under <c>assets/</c>, or whose name carries a content
/// hash (<c>app-3f9a1c2e.js</c>), never changes under its name and is <c>public, max-age=31536000,
/// immutable</c>. <c>index.html</c>, the service worker and the web manifest are <c>no-cache</c>, so a
/// deploy reaches the next load. Anything else is revalidated with its <c>ETag</c> after an hour.
/// </para>
/// <para>
/// Only <c>GET</c> and <c>HEAD</c> are answered. A path never leaves the directory.
/// </para>
/// </remarks>
public static class AssistantSiteExtensions
{
    private static readonly FileExtensionContentTypeProvider ContentTypes = Types();

    // A content hash in the file name, as a bundler writes it: name-<hash>.ext or name.<hash>.ext.
    private static readonly Regex Hashed = new(
        @"[.\-_][A-Za-z0-9_\-]{8,}\.(js|mjs|css|map|woff2?|ttf|png|jpe?g|gif|svg|webp|avif|ico|wasm)$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly string[] AlwaysFresh = ["index.html", "sw.js", "service-worker.js", "manifest.webmanifest", "manifest.json"];

    /// <summary>The lifetime of a file whose name carries its content.</summary>
    public const string ImmutableCacheControl = "public, max-age=31536000, immutable";

    /// <summary>What <c>index.html</c>, the service worker and the manifest are served with.</summary>
    public const string FreshCacheControl = "no-cache";

    /// <summary>What every other file is served with.</summary>
    public const string RevalidatedCacheControl = "public, max-age=3600";

    /// <summary>
    /// Serves the bundle in <paramref name="directory"/> under <paramref name="prefix"/> (the site's root
    /// when empty). Routes of the plugin itself, mapped more specifically, are unaffected.
    /// </summary>
    /// <exception cref="DirectoryNotFoundException">The directory does not exist, or holds no <c>index.html</c>.</exception>
    public static RouteGroupBuilder MapAssistantSite(this IEndpointRouteBuilder routes, string directory, string prefix = "")
    {
        var root = Path.GetFullPath(directory);
        if (!Directory.Exists(root))
            throw new DirectoryNotFoundException($"The site directory '{root}' does not exist.");
        if (!File.Exists(Path.Combine(root, "index.html")))
            throw new DirectoryNotFoundException($"The site directory '{root}' holds no index.html.");

        var group = routes.MapGroup(prefix);
        group.MapMethods("/{**path}", ["GET", "HEAD"], http => ServeAsync(http, root));
        return group;
    }

    private static async Task ServeAsync(HttpContext http, string root)
    {
        var requested = Uri.UnescapeDataString(http.Request.RouteValues["path"]?.ToString() ?? "").Trim('/');
        var file = Resolve(root, requested);
        if (file is null)
        {
            // A path with an extension is a file that is not there; one without is a route of the app.
            if (Path.HasExtension(requested))
            {
                http.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            file = Path.Combine(root, "index.html");
        }

        await SendAsync(http, root, file);
    }

    // The file the path names, or null when it names none or leaves the directory.
    private static string? Resolve(string root, string requested)
    {
        if (requested.Length == 0)
            return null;

        var full = Path.GetFullPath(Path.Combine(root, requested));
        if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            return null;

        return File.Exists(full) ? full : null;
    }

    private static async Task SendAsync(HttpContext http, string root, string file)
    {
        var relative = Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, '/');
        var info = new FileInfo(file);
        var etag = new EntityTagHeaderValue($"\"{info.Length:x}-{info.LastWriteTimeUtc.Ticks:x}\"");

        var response = http.Response;
        response.Headers[HeaderNames.CacheControl] = CacheControlOf(relative);
        response.Headers[HeaderNames.ETag] = etag.ToString();
        response.ContentType = ContentTypes.TryGetContentType(file, out var type) ? type : "application/octet-stream";

        if (http.Request.Headers.IfNoneMatch.Any(v => v == etag.ToString()))
        {
            response.StatusCode = StatusCodes.Status304NotModified;
            return;
        }

        response.ContentLength = info.Length;
        if (HttpMethods.IsHead(http.Request.Method))
            return;

        await response.SendFileAsync(file, http.RequestAborted);
    }

    internal static string CacheControlOf(string relative)
    {
        if (AlwaysFresh.Contains(relative, StringComparer.OrdinalIgnoreCase))
            return FreshCacheControl;

        return relative.StartsWith("assets/", StringComparison.Ordinal) || Hashed.IsMatch(relative)
            ? ImmutableCacheControl
            : RevalidatedCacheControl;
    }

    private static FileExtensionContentTypeProvider Types()
    {
        var provider = new FileExtensionContentTypeProvider();
        provider.Mappings[".webmanifest"] = "application/manifest+json";
        provider.Mappings[".mjs"] = "text/javascript";
        return provider;
    }
}
