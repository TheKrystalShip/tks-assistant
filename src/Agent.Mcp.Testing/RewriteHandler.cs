using System.Net.Http.Headers;
using System.Text;

namespace TheKrystalShip.Agent.Mcp.Testing;

/// <summary>
/// Sits in the fake harness's HTTP path and lets a test change a request as it leaves, as a faulty or hostile client
/// would: the retry of an input-required call with a different request state, or under a different person's token.
/// </summary>
public sealed class RewriteHandler : DelegatingHandler
{
    /// <summary>Rewrites a request's body; null leaves requests alone. It sees the request, whose headers it may change.</summary>
    public Func<HttpRequestMessage, string, string>? Rewrite { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (Rewrite is { } rewrite && request.Content is { } content)
        {
            var body = await content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var rewritten = rewrite(request, body);
            if (!ReferenceEquals(rewritten, body))
            {
                request.Content = new StringContent(rewritten, Encoding.UTF8, new MediaTypeHeaderValue("application/json"));
            }
        }

        return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }
}
