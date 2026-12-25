using System.Globalization;
using System.Net;
using System.Text;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Fetch;

/// <summary>A page the fetcher read.</summary>
/// <param name="Url">The address the page was finally read from, after redirects.</param>
/// <param name="Title">The page's title; null when it has none or is not HTML.</param>
/// <param name="Text">The page as plain text, within the byte cap it was read under.</param>
/// <param name="Capped">Whether the read stopped at the byte cap with more of the page unread.</param>
internal sealed record FetchedPage(string Url, string? Title, string Text, bool Capped);

/// <summary>
/// Fetches one page for the model: http and https only, never an address <see cref="AddressGuard"/>
/// refuses, text content only, a cap on the bytes read and a deadline for the whole fetch.
/// </summary>
/// <remarks>
/// <para>
/// Redirects are followed here, one hop at a time, so every hop goes through the host policy and a new
/// connection that passes the address guard again. Every failure is a <see cref="Result"/> whose error
/// is a sentence the model can act on; nothing throws except cancellation.
/// </para>
/// </remarks>
internal sealed class PageFetcher : IDisposable
{
    private readonly HarnessOptions _options;
    private readonly ILogger<PageFetcher> _logger;
    private readonly HttpClient _http;

    public PageFetcher(IOptions<HarnessOptions> options, ILogger<PageFetcher> logger)
        : this(options, logger, AddressGuard.IsBlocked)
    {
    }

    /// <param name="isBlocked">Which resolved addresses are refused; a test reaches a local server by allowing it.</param>
    internal PageFetcher(IOptions<HarnessOptions> options, ILogger<PageFetcher> logger, Func<IPAddress, bool> isBlocked)
    {
        _options = options.Value;
        _logger = logger;
        _http = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectCallback = (context, ct) => AddressGuard.ConnectAsync(context.DnsEndPoint, isBlocked, ct),
        })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("tks-assistant");
    }

    public async Task<Result<FetchedPage>> FetchAsync(string url, CancellationToken cancellationToken)
    {
        if (!_options.FetchEnabled)
            return Result.Failure<FetchedPage>("fetching pages is switched off on this harness");

        if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var current))
            return Result.Failure<FetchedPage>("that is not a full web address; give one starting with http:// or https://");
        if (current.Scheme != Uri.UriSchemeHttp && current.Scheme != Uri.UriSchemeHttps)
            return Result.Failure<FetchedPage>($"only http and https addresses can be fetched, not '{current.Scheme}'");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_options.FetchTimeout);

        try
        {
            for (var hop = 0; ; hop++)
            {
                if (hop > _options.FetchMaxRedirects)
                    return Result.Failure<FetchedPage>($"the address redirected more than {_options.FetchMaxRedirects} times");

                if (Refused(current.Host) is { } reason)
                    return Result.Failure<FetchedPage>(reason);

                var sent = await SendAsync(current, deadline.Token);
                if (sent.IsFailure)
                    return Result.Failure<FetchedPage>(sent.Error!);
                using var response = sent.Value!;

                if (IsRedirect(response.StatusCode))
                {
                    if (response.Headers.Location is not { } location)
                        return Result.Failure<FetchedPage>($"the server answered {(int)response.StatusCode} with no place to go");

                    var next = location.IsAbsoluteUri ? location : new Uri(current, location);
                    if (next.Scheme != Uri.UriSchemeHttp && next.Scheme != Uri.UriSchemeHttps)
                        return Result.Failure<FetchedPage>($"the address redirected to '{next.Scheme}', which cannot be fetched");

                    current = next;
                    continue;
                }

                if (!response.IsSuccessStatusCode)
                    return Result.Failure<FetchedPage>($"the server answered {(int)response.StatusCode}");

                var mediaType = response.Content.Headers.ContentType?.MediaType;
                if (!PageText.IsText(mediaType))
                    return Result.Failure<FetchedPage>(mediaType is null
                        ? "the page declares no content type, so it was not read"
                        : $"the page is '{mediaType}', not text, so it was not read");

                var (raw, capped) = await ReadAsync(response.Content, _options.FetchMaxBytes, deadline.Token);
                var isHtml = string.Equals(mediaType, "text/html", StringComparison.OrdinalIgnoreCase)
                          || string.Equals(mediaType, "application/xhtml+xml", StringComparison.OrdinalIgnoreCase);
                return Result.Success(isHtml ? OfHtml(current.ToString(), raw, capped) : new FetchedPage(current.ToString(), null, raw, capped));
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Result.Failure<FetchedPage>(
                $"the fetch took longer than {_options.FetchTimeout.TotalSeconds.ToString("0.#", CultureInfo.InvariantCulture)} seconds");
        }
    }

    /// <summary>The page <paramref name="html"/> served at <paramref name="url"/>, read as a fetched one is and under the same byte cap.</summary>
    public FetchedPage Read(string url, string html)
    {
        var bytes = Encoding.UTF8.GetBytes(html);
        var capped = bytes.Length > _options.FetchMaxBytes;
        return OfHtml(url, capped ? Encoding.UTF8.GetString(bytes, 0, _options.FetchMaxBytes) : html, capped);
    }

    private static FetchedPage OfHtml(string url, string html, bool capped) =>
        new(url, PageText.TitleOf(html), PageText.FromHtml(html), capped);

    // A refused address is told apart from a server that could not be reached: the model should not
    // retry the first.
    private async Task<Result<HttpResponseMessage>> SendAsync(Uri address, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            return Result.Success(
                await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken));
        }
        catch (HttpRequestException ex) when (ex.InnerException is FetchBlockedException blocked)
        {
            _logger.LogWarning("Refused to fetch {Url}: {Reason}", address, blocked.Message);
            return Result.Failure<HttpResponseMessage>($"this address is refused: {blocked.Message}");
        }
        catch (HttpRequestException ex)
        {
            _logger.LogInformation(ex, "Fetching {Url} failed", address);
            return Result.Failure<HttpResponseMessage>("the page could not be reached");
        }
    }

    private string? Refused(string host)
    {
        foreach (var denied in _options.FetchDeniedHosts)
            if (Matches(host, denied))
                return $"'{host}' is on this harness's list of hosts it does not fetch from";

        if (_options.FetchAllowedHosts.Count > 0 && !_options.FetchAllowedHosts.Exists(allowed => Matches(host, allowed)))
            return $"'{host}' is not on this harness's list of hosts it fetches from";

        return null;
    }

    // A host matches a pattern when it is the pattern or a subdomain of it.
    private static bool Matches(string host, string pattern) =>
        string.Equals(host, pattern, StringComparison.OrdinalIgnoreCase)
        || host.EndsWith("." + pattern, StringComparison.OrdinalIgnoreCase);

    private static bool IsRedirect(HttpStatusCode status) => status is
        HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
        or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;

    // Reads up to `cap` bytes; a page that goes on past it is reported as capped. Bytes are decoded as
    // UTF-8, with invalid sequences replaced.
    private static async Task<(string Text, bool Capped)> ReadAsync(
        HttpContent content, int cap, CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        var capped = false;

        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
        {
            var room = cap - (int)buffer.Length;
            buffer.Write(chunk, 0, Math.Min(room, read));
            if (read >= room)
            {
                capped = read > room || await stream.ReadAsync(chunk.AsMemory(0, 1), cancellationToken) > 0;
                break;
            }
        }

        return (Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length), capped);
    }

    public void Dispose() => _http.Dispose();
}
