using System.Net;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using TheKrystalShip.Harness.Fetch;

namespace TheKrystalShip.Harness.Tests;

/// <summary>The address guard, the page text and the fetcher behind <c>fetch_url</c>.</summary>
public class FetchTests : IAsyncLifetime
{
    private WebApplication _server = null!;
    private string _base = "";

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        _server = builder.Build();
        _server.MapGet("/text", () => Results.Text("plain words\nsecond line", "text/plain"));
        _server.MapGet("/html", () => Results.Text(
            "<html><head><title>A &amp; B</title><style>p{}</style><script>var x=1;</script></head>"
            + "<body><h1>Heading</h1><p>First&nbsp;paragraph &lt;ok&gt;.</p><p>Second.</p></body></html>",
            "text/html; charset=utf-8"));
        _server.MapGet("/json", () => Results.Text("""{"a":1}""", "application/json"));
        _server.MapGet("/image", () => Results.Bytes([1, 2, 3], "image/png"));
        _server.MapGet("/redirect", () => Results.Redirect("/text"));
        _server.MapGet("/loop", () => Results.Redirect("/loop"));
        _server.MapGet("/gone", () => Results.StatusCode(404));
        _server.MapGet("/big", () => Results.Text(string.Join('\n', Enumerable.Range(0, 400).Select(i => $"line {i:000}")), "text/plain"));
        _server.MapGet("/slow", async (CancellationToken ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
            return "late";
        });
        await _server.StartAsync();
        _base = _server.Urls.First();
    }

    public async Task DisposeAsync()
    {
        await _server.StopAsync();
        await _server.DisposeAsync();
    }

    private static PageFetcher Fetcher(Action<HarnessOptions>? shape = null, bool allowLoopback = true)
    {
        var options = new HarnessOptions();
        shape?.Invoke(options);
        return allowLoopback
            ? new PageFetcher(Options.Create(options), NullLogger<PageFetcher>.Instance, _ => false)
            : new PageFetcher(Options.Create(options), NullLogger<PageFetcher>.Instance);
    }

    // ---- the address guard --------------------------------------------------------------------

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("127.9.9.9", true)]
    [InlineData("10.0.0.5", true)]
    [InlineData("172.16.0.1", true)]
    [InlineData("172.31.255.255", true)]
    [InlineData("172.32.0.1", false)]
    [InlineData("192.168.1.129", true)]
    [InlineData("169.254.169.254", true)]
    [InlineData("100.64.0.1", true)]
    [InlineData("100.128.0.1", false)]
    [InlineData("0.0.0.0", true)]
    [InlineData("224.0.0.1", true)]
    [InlineData("255.255.255.255", true)]
    [InlineData("::1", true)]
    [InlineData("::", true)]
    [InlineData("fe80::1", true)]
    [InlineData("fd00::1", true)]
    [InlineData("ff02::1", true)]
    [InlineData("::ffff:127.0.0.1", true)]
    [InlineData("::ffff:192.168.0.1", true)]
    [InlineData("8.8.8.8", false)]
    [InlineData("93.184.216.34", false)]
    [InlineData("2606:4700:4700::1111", false)]
    public void The_guard_refuses_private_loopback_link_local_and_reserved_ranges(string address, bool blocked)
    {
        AddressGuard.IsBlocked(IPAddress.Parse(address)).Should().Be(blocked);
    }

    [Fact]
    public async Task A_blocked_literal_never_resolves()
    {
        var act = () => AddressGuard.ResolveAsync("10.1.2.3", AddressGuard.IsBlocked, CancellationToken.None);

        await act.Should().ThrowAsync<FetchBlockedException>().WithMessage("*private or internal*");
    }

    [Fact]
    public async Task A_name_that_resolves_only_to_loopback_is_refused_after_resolution()
    {
        var act = () => AddressGuard.ResolveAsync("localhost", AddressGuard.IsBlocked, CancellationToken.None);

        await act.Should().ThrowAsync<FetchBlockedException>();
    }

    [Fact]
    public async Task A_public_literal_resolves_to_itself()
    {
        (await AddressGuard.ResolveAsync("8.8.8.8", AddressGuard.IsBlocked, CancellationToken.None))
            .Should().Be(IPAddress.Parse("8.8.8.8"));
    }

    [Fact]
    public async Task The_fetcher_refuses_a_local_server_with_the_real_guard()
    {
        using var fetcher = Fetcher(allowLoopback: false);

        var result = await fetcher.FetchAsync($"{_base}/text", CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error.Should().Contain("refused").And.Contain("private or internal");
    }

    [Fact]
    public async Task The_fetcher_refuses_localhost_by_name_with_the_real_guard()
    {
        using var fetcher = Fetcher(allowLoopback: false);
        var port = new Uri(_base).Port;

        var result = await fetcher.FetchAsync($"http://localhost:{port}/text", CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error.Should().Contain("refused");
    }

    // ---- the fetcher --------------------------------------------------------------------------

    [Theory]
    [InlineData("ftp://example.com/file")]
    [InlineData("file:///etc/passwd")]
    [InlineData("gopher://example.com")]
    public async Task Only_http_and_https_are_fetched(string url)
    {
        using var fetcher = Fetcher();

        var result = await fetcher.FetchAsync(url, CancellationToken.None);

        result.Error.Should().Contain("only http and https");
    }

    [Fact]
    public async Task A_relative_or_blank_address_is_refused_with_what_a_good_one_looks_like()
    {
        using var fetcher = Fetcher();

        (await fetcher.FetchAsync("example.com/page", CancellationToken.None)).Error.Should().Contain("http://");
        (await fetcher.FetchAsync("  ", CancellationToken.None)).IsFailure.Should().BeTrue();
    }

    [Fact]
    public async Task Plain_text_is_returned_as_it_is()
    {
        using var fetcher = Fetcher();

        var page = (await fetcher.FetchAsync($"{_base}/text", CancellationToken.None)).Value!;

        page.Text.Should().Be("plain words\nsecond line");
        page.Title.Should().BeNull();
        page.Capped.Should().BeFalse();
    }

    [Fact]
    public async Task Html_becomes_text_with_its_title_and_without_scripts_or_styles()
    {
        using var fetcher = Fetcher();

        var page = (await fetcher.FetchAsync($"{_base}/html", CancellationToken.None)).Value!;

        page.Title.Should().Be("A & B");
        page.Text.Should().Contain("Heading").And.Contain("First paragraph <ok>.").And.Contain("Second.");
        page.Text.Should().NotContain("var x").And.NotContain("p{}").And.NotContain("<p>");
    }

    [Fact]
    public async Task Json_is_text_and_an_image_is_not()
    {
        using var fetcher = Fetcher();

        (await fetcher.FetchAsync($"{_base}/json", CancellationToken.None)).Value!.Text.Should().Be("""{"a":1}""");
        (await fetcher.FetchAsync($"{_base}/image", CancellationToken.None)).Error.Should().Contain("image/png");
    }

    [Fact]
    public async Task A_redirect_is_followed_and_the_final_address_is_reported()
    {
        using var fetcher = Fetcher();

        var page = (await fetcher.FetchAsync($"{_base}/redirect", CancellationToken.None)).Value!;

        page.Url.Should().EndWith("/text");
        page.Text.Should().StartWith("plain words");
    }

    [Fact]
    public async Task A_redirect_loop_stops_at_the_limit()
    {
        using var fetcher = Fetcher(o => o.FetchMaxRedirects = 3);

        (await fetcher.FetchAsync($"{_base}/loop", CancellationToken.None)).Error.Should().Contain("more than 3 times");
    }

    [Fact]
    public async Task An_error_status_is_reported()
    {
        using var fetcher = Fetcher();

        (await fetcher.FetchAsync($"{_base}/gone", CancellationToken.None)).Error.Should().Contain("404");
    }

    [Fact]
    public async Task A_slow_page_times_out_with_the_limit_named()
    {
        using var fetcher = Fetcher(o => o.FetchTimeout = TimeSpan.FromMilliseconds(300));

        var result = await fetcher.FetchAsync($"{_base}/slow", CancellationToken.None);

        result.Error.Should().Contain("longer than 0.3 seconds");
    }

    [Fact]
    public async Task A_page_over_the_byte_cap_is_cut_and_reported_as_capped()
    {
        using var fetcher = Fetcher(o => o.FetchMaxBytes = 500);

        var page = (await fetcher.FetchAsync($"{_base}/big", CancellationToken.None)).Value!;

        page.Capped.Should().BeTrue();
        page.Text.Length.Should().BeLessThanOrEqualTo(500);
    }

    [Fact]
    public async Task The_host_lists_are_applied_with_subdomains_and_deny_wins()
    {
        var port = new Uri(_base).Port;
        using var denied = Fetcher(o => o.FetchDeniedHosts = ["127.0.0.1"]);
        using var notAllowed = Fetcher(o => o.FetchAllowedHosts = ["example.com"]);
        using var allowed = Fetcher(o => o.FetchAllowedHosts = ["127.0.0.1"]);
        using var both = Fetcher(o =>
        {
            o.FetchAllowedHosts = ["127.0.0.1"];
            o.FetchDeniedHosts = ["127.0.0.1"];
        });

        (await denied.FetchAsync($"{_base}/text", CancellationToken.None)).Error.Should().Contain("does not fetch from");
        (await notAllowed.FetchAsync($"{_base}/text", CancellationToken.None)).Error.Should().Contain("not on this harness's list");
        (await allowed.FetchAsync($"{_base}/text", CancellationToken.None)).IsSuccess.Should().BeTrue();
        (await both.FetchAsync($"http://127.0.0.1:{port}/text", CancellationToken.None)).IsFailure.Should().BeTrue();
    }

    [Fact]
    public async Task Fetching_can_be_switched_off()
    {
        using var fetcher = Fetcher(o => o.FetchEnabled = false);

        (await fetcher.FetchAsync($"{_base}/text", CancellationToken.None)).Error.Should().Contain("switched off");
    }

    // ---- the page budget ----------------------------------------------------------------------

    [Fact]
    public void A_page_within_the_budget_is_returned_whole()
    {
        PageText.HeadAndTail("short", 100).Should().Be("short");
    }

    [Fact]
    public void A_page_over_the_budget_keeps_its_head_and_tail_and_says_what_was_left_out()
    {
        var text = string.Join('\n', Enumerable.Range(0, 400).Select(i => $"line {i:000}"));

        var cut = PageText.HeadAndTail(text, 1000);

        cut.Should().StartWith("line 000").And.Contain("line 399");
        cut.Should().Contain("characters omitted").And.Contain($"Page of {text.Length} characters");
        cut.Should().NotContain("line 200");
        cut.Length.Should().BeLessThan(1300);
        // Cut at line breaks: no line is split in two.
        cut.Split('\n').Where(l => l.StartsWith("line ", StringComparison.Ordinal)).Should().OnlyContain(l => l.Length == 8);
    }

    [Fact]
    public void The_omitted_count_is_the_number_of_characters_between_head_and_tail()
    {
        var text = new string('a', 5000);

        var cut = PageText.HeadAndTail(text, 1000);

        var omitted = int.Parse(System.Text.RegularExpressions.Regex.Match(cut, @"\[\.\.\. (\d+) characters omitted").Groups[1].Value);
        var kept = cut.Split("\n\n").Where(part => part.Length > 0 && part.All(c => c == 'a')).Sum(part => part.Length);
        (kept + omitted).Should().Be(5000);
    }
}
