using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using TheKrystalShip.WebPush;

namespace TheKrystalShip.Agent.Plugin.Tests;

/// <summary>A clock a test moves by hand.</summary>
/// <remarks>
/// It starts far in the future: the harness in these tests reads proposals against the real clock, so a
/// start in the past would make every proposal look lapsed to it once the real day passed that moment.
/// </remarks>
internal sealed class ManualClock : TimeProvider
{
    private DateTimeOffset _now = new(2099, 10, 9, 14, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

/// <summary>A push service that keeps what it was sent and never reaches the network.</summary>
internal sealed class RecordingPushService(HttpStatusCode status = HttpStatusCode.Created) : HttpMessageHandler
{
    public ConcurrentQueue<(Uri Endpoint, byte[] Body)> Sent { get; } = new();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Sent.Enqueue((request.RequestUri!, await request.Content!.ReadAsByteArrayAsync(cancellationToken)));
        return new HttpResponseMessage(status);
    }
}

/// <summary>
/// A browser's subscription the way a browser mints one, and the receiving half of RFC 8291 so a test
/// reads what was pushed to it instead of trusting that something was.
/// </summary>
internal sealed class TestBrowser : IDisposable
{
    private readonly ECDiffieHellman _key = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
    private readonly byte[] _auth = RandomNumberGenerator.GetBytes(16);

    public TestBrowser(string endpoint = "https://push.example/endpoint-1") => Endpoint = endpoint;

    public string Endpoint { get; }

    public PushSubscription Subscription => new(Endpoint, WebPushCrypto.ToBase64Url(PublicPoint()), WebPushCrypto.ToBase64Url(_auth));

    public string SubscribeBody() => JsonSerializer.Serialize(new Dictionary<string, string>
    {
        ["endpoint"] = Endpoint,
        ["p256dh"] = Subscription.P256dh,
        ["auth"] = Subscription.Auth,
    });

    private byte[] PublicPoint()
    {
        var p = _key.ExportParameters(false);
        var point = new byte[65];
        point[0] = 0x04;
        p.Q.X!.CopyTo(point, 33 - p.Q.X!.Length);
        p.Q.Y!.CopyTo(point, 65 - p.Q.Y!.Length);
        return point;
    }

    /// <summary>The notification as the service worker reads it.</summary>
    public JsonElement Read(byte[] message)
    {
        ReadOnlySpan<byte> span = message;
        var salt = span[..16].ToArray();
        var idLen = span[20];
        var senderPublic = span.Slice(21, idLen).ToArray();
        var ciphertext = span[(21 + idLen)..].ToArray();

        using var sender = ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = senderPublic[1..33], Y = senderPublic[33..65] },
        });
        var shared = _key.DeriveRawSecretAgreement(sender.PublicKey);
        byte[] keyInfo = [.. Encoding.UTF8.GetBytes("WebPush: info\0"), .. PublicPoint(), .. senderPublic];
        var ikm = HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 32, _auth, keyInfo);
        var cek = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 16, salt, Encoding.UTF8.GetBytes("Content-Encoding: aes128gcm\0"));
        var nonce = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 12, salt, Encoding.UTF8.GetBytes("Content-Encoding: nonce\0"));

        var plain = new byte[ciphertext.Length - 16];
        using var gcm = new AesGcm(cek, 16);
        gcm.Decrypt(nonce, ciphertext[..^16], ciphertext[^16..], plain);
        var end = plain.Length;
        while (end > 0 && plain[end - 1] == 0x00)
            end--;
        return JsonDocument.Parse(plain[..(end - 1)]).RootElement.Clone();
    }

    public void Dispose() => _key.Dispose();
}
