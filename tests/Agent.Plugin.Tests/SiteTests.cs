using System.Net;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Logging;

namespace TheKrystalShip.Agent.Plugin.Tests;

/// <summary>Serving the standalone site: files, the single-page fallback and the caching a bundle needs.</summary>
public sealed class SiteTests : IAsyncDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "site-" + Guid.NewGuid().ToString("N"));
    private WebApplication? _app;

    public SiteTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "site", "assets"));
        File.WriteAllText(Path.Combine(_root, "site", "index.html"), "<!doctype html><title>Assistant</title>");
        File.WriteAllText(Path.Combine(_root, "site", "sw.js"), "// worker");
        File.WriteAllText(Path.Combine(_root, "site", "manifest.webmanifest"), "{}");
        File.WriteAllText(Path.Combine(_root, "site", "favicon.svg"), "<svg/>");
        File.WriteAllText(Path.Combine(_root, "site", "assets", "index-DxWe3k9a.js"), "console.log(1)");
        File.WriteAllText(Path.Combine(_root, "site", "chunk.3f9a1c2e7b.css"), "a{}");
        File.WriteAllText(Path.Combine(_root, "secret.txt"), "outside the site");
    }

    private async Task<HttpClient> ClientAsync(string prefix = "")
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        _app = builder.Build();
        _app.MapAssistantSite(Path.Combine(_root, "site"), prefix);
        await _app.StartAsync();
        return _app.GetTestClient();
    }

    [Fact]
    public async Task The_root_and_an_app_route_are_index_html_and_never_cached()
    {
        var client = await ClientAsync();

        foreach (var path in new[] { "/", "/chat/42", "/settings" })
        {
            var response = await client.GetAsync(path);

            response.StatusCode.Should().Be(HttpStatusCode.OK, path);
            response.Content.Headers.ContentType!.MediaType.Should().Be("text/html");
            response.Headers.CacheControl!.ToString().Should().Be("no-cache");
            (await response.Content.ReadAsStringAsync()).Should().Contain("<title>Assistant</title>");
        }
    }

    [Theory]
    [InlineData("/assets/index-DxWe3k9a.js", "text/javascript")]
    [InlineData("/chunk.3f9a1c2e7b.css", "text/css")]
    public async Task A_hashed_file_is_long_lived_and_immutable(string path, string type)
    {
        var client = await ClientAsync();

        var response = await client.GetAsync(path);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be(type);
        response.Headers.CacheControl!.ToString().Should().Be("public, max-age=31536000, immutable");
    }

    [Theory]
    [InlineData("/sw.js")]
    [InlineData("/manifest.webmanifest")]
    [InlineData("/index.html")]
    public async Task The_worker_the_manifest_and_index_are_revalidated_on_every_load(string path)
    {
        var client = await ClientAsync();

        (await client.GetAsync(path)).Headers.CacheControl!.ToString().Should().Be("no-cache");
    }

    [Fact]
    public async Task Any_other_file_is_served_with_an_hour_and_an_etag_that_answers_304()
    {
        var client = await ClientAsync();

        var first = await client.GetAsync("/favicon.svg");

        first.Headers.CacheControl!.ToString().Should().Be("public, max-age=3600");
        first.Content.Headers.ContentType!.MediaType.Should().Be("image/svg+xml");
        var tag = first.Headers.ETag!;
        using var again = new HttpRequestMessage(HttpMethod.Get, "/favicon.svg");
        again.Headers.IfNoneMatch.Add(tag);
        (await client.SendAsync(again)).StatusCode.Should().Be(HttpStatusCode.NotModified);
    }

    [Fact]
    public async Task A_missing_file_with_an_extension_is_404_rather_than_a_page_of_html()
    {
        var client = await ClientAsync();

        (await client.GetAsync("/assets/gone-AbCdEfGh.js")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData("/../secret.txt")]
    [InlineData("/%2e%2e/secret.txt")]
    [InlineData("/assets/..%2f..%2fsecret.txt")]
    public async Task A_path_never_leaves_the_site_directory(string path)
    {
        var client = await ClientAsync();

        var response = await client.GetAsync(path);

        (await response.Content.ReadAsStringAsync()).Should().NotContain("outside the site");
    }

    [Fact]
    public async Task Head_answers_the_headers_without_a_body_and_other_methods_are_refused()
    {
        var client = await ClientAsync();

        var head = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, "/assets/index-DxWe3k9a.js"));
        var post = await client.PostAsync("/", new StringContent(""));

        head.StatusCode.Should().Be(HttpStatusCode.OK);
        head.Content.Headers.ContentLength.Should().Be(14);
        (await head.Content.ReadAsStringAsync()).Should().BeEmpty();
        post.StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed);
    }

    [Fact]
    public async Task The_site_can_live_under_a_prefix()
    {
        var client = await ClientAsync("/app");

        (await client.GetAsync("/app/assets/index-DxWe3k9a.js")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/app/deep/link")).Content.Headers.ContentType!.MediaType.Should().Be("text/html");
        (await client.GetAsync("/elsewhere")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public void A_directory_that_is_not_a_site_is_refused_when_it_is_mapped()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        var app = builder.Build();
        Directory.CreateDirectory(Path.Combine(_root, "empty"));

        var missing = () => app.MapAssistantSite(Path.Combine(_root, "nope"));
        var noIndex = () => app.MapAssistantSite(Path.Combine(_root, "empty"));

        missing.Should().Throw<DirectoryNotFoundException>();
        noIndex.Should().Throw<DirectoryNotFoundException>().WithMessage("*index.html*");
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
            await _app.DisposeAsync();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
