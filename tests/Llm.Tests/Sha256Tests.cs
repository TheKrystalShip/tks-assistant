using System.Text;

using FluentAssertions;

using TheKrystalShip.Hashing;

namespace TheKrystalShip.Llm.Tests;

/// <summary>The managed SHA-256 gives the platform's digest, so every hash it makes stays the value it was.</summary>
public sealed class Sha256Tests
{
    [Theory]
    [InlineData("", "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855")]
    [InlineData("abc", "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad")]
    [InlineData("abcdbcdecdefdefgefghfghighijhijkijkljklmklmnlmnomnopnopq", "248d6a61d20638b8e5c026930c3e6039a33ce45964ff2167f6ecedd419db06c1")]
    public void TheStandardsVectors_HashAsPublished(string text, string digest) =>
        Convert.ToHexStringLower(Sha256.HashData(Encoding.ASCII.GetBytes(text))).Should().Be(digest);

    [Fact]
    public void EveryLengthAcrossThePaddingBoundaries_HashesAsThePlatformDoes()
    {
        // Fixed bytes, so every run checks the same inputs.
        var bytes = Enumerable.Range(0, 300).Select(i => (byte)(i * 131 + 7)).ToArray();
        for (var length = 0; length <= bytes.Length; length++)
        {
            var input = bytes.AsSpan(0, length);
            Sha256.HashData(input).Should().Equal(System.Security.Cryptography.SHA256.HashData(input), $"for {length} bytes");
        }
    }

    [Fact]
    public void ALargeInput_HashesAsThePlatformDoes()
    {
        var bytes = Enumerable.Range(0, 1 << 20).Select(i => (byte)(i ^ (i >> 8))).ToArray();
        Sha256.HashData(bytes).Should().Equal(System.Security.Cryptography.SHA256.HashData(bytes));
    }
}
