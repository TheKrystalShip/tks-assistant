using System.Security.Cryptography;

namespace TheKrystalShip.Agent.Confirmations;

/// <summary>
/// The handle an action waiting on a person is redeemed by.
/// </summary>
/// <remarks>
/// <para>
/// <b>The handle is the capability.</b> What would be done stays with the host, and a surface holds only
/// this — so it is minted from a cryptographic source and carries nothing about what it redeems. A
/// guessable one is a way to act on somebody else's proposal.
/// </para>
/// <para>
/// 16 bytes, hex-encoded: 32 characters whatever the action, which fits inside every surface's
/// identifier limit, Discord's 100-character button id included, with room for a prefix.
/// </para>
/// </remarks>
public static class ConfirmationHandle
{
    public const int Length = 32;

    public static string New()
    {
        Span<byte> bytes = stackalloc byte[Length / 2];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToHexStringLower(bytes);
    }
}
