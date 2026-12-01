using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TheKrystalShip.Agent.Mcp;

/// <summary>Seals request state with HMAC-SHA256: the payload, a dot, the tag, each base64url.</summary>
internal static class RequestStateSealer
{
    public static string Seal(RequestState state, byte[] key)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(state, AgentMcpJsonContext.Default.RequestState);
        var tag = HMACSHA256.HashData(key, payload);
        return Base64Url(payload) + "." + Base64Url(tag);
    }

    /// <summary>The state a sealed text holds, or null when it is not this server's own or cannot be read.</summary>
    public static RequestState? Open(string sealedText, byte[] key)
    {
        var dot = sealedText.IndexOf('.');
        if (dot <= 0 || dot == sealedText.Length - 1)
            return null;

        try
        {
            var payload = FromBase64Url(sealedText[..dot]);
            var tag = FromBase64Url(sealedText[(dot + 1)..]);
            if (!CryptographicOperations.FixedTimeEquals(HMACSHA256.HashData(key, payload), tag))
                return null;
            return JsonSerializer.Deserialize(payload, AgentMcpJsonContext.Default.RequestState);
        }
        catch (FormatException)
        {
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string HashArguments(JsonElement arguments) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Contracts.CanonicalJson.Write(arguments))));

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] FromBase64Url(string text)
    {
        var padded = text.Replace('-', '+').Replace('_', '/');
        padded = padded.PadRight(padded.Length + (4 - padded.Length % 4) % 4, '=');
        return Convert.FromBase64String(padded);
    }
}
