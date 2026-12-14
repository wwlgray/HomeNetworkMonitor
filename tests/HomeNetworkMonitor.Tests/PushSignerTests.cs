using System.Security.Cryptography;
using System.Text;
using HomeNetworkMonitor.Core;

namespace HomeNetworkMonitor.Tests;

public class PushSignerTests
{
    [Fact]
    public void A_generated_key_pair_signs_and_verifies()
    {
        var (privatePem, publicPem) = PushSigner.GenerateKeyPair();
        var payload = Encoding.UTF8.GetBytes("snapshot bytes");

        var signature = PushSigner.Sign(privatePem, payload);
        Assert.True(PushSigner.Verify(publicPem, payload, signature));
    }

    [Fact]
    public void The_site_can_verify_with_only_the_public_key()
    {
        // The whole point of ECDSA: home holds the private key, the site holds only this.
        var (privatePem, publicPem) = PushSigner.GenerateKeyPair();
        Assert.DoesNotContain(publicPem, privatePem, StringComparison.Ordinal);
        Assert.Contains("BEGIN", publicPem, StringComparison.Ordinal);
        Assert.Contains("BEGIN", privatePem, StringComparison.Ordinal);

        var signature = PushSigner.Sign(privatePem, "payload"u8.ToArray());
        Assert.True(PushSigner.Verify(publicPem, "payload"u8.ToArray(), signature));
    }

    [Fact]
    public void A_tampered_payload_fails()
    {
        var (privatePem, publicPem) = PushSigner.GenerateKeyPair();
        var signature = PushSigner.Sign(privatePem, "original"u8.ToArray());
        Assert.False(PushSigner.Verify(publicPem, "tampered"u8.ToArray(), signature));
    }

    [Fact]
    public void A_signature_from_another_key_fails()
    {
        var (_, publicPem) = PushSigner.GenerateKeyPair();
        var (otherPrivatePem, _) = PushSigner.GenerateKeyPair();
        var signature = PushSigner.Sign(otherPrivatePem, "payload"u8.ToArray());
        Assert.False(PushSigner.Verify(publicPem, "payload"u8.ToArray(), signature));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not a pem")]
    [InlineData("-----BEGIN PUBLIC KEY-----\nAAAA\n-----END PUBLIC KEY-----")]
    public void A_malformed_public_key_is_refused_not_thrown(string? publicKeyPem)
    {
        Assert.False(PushSigner.Verify(publicKeyPem, "payload"u8.ToArray(), [1, 2, 3]));
    }

    [Fact]
    public void An_empty_payload_or_signature_is_refused()
    {
        var (privatePem, publicPem) = PushSigner.GenerateKeyPair();
        var signature = PushSigner.Sign(privatePem, "payload"u8.ToArray());
        Assert.False(PushSigner.Verify(publicPem, [], signature));
        Assert.False(PushSigner.Verify(publicPem, "payload"u8.ToArray(), []));
        Assert.False(PushSigner.Verify(publicPem, "payload"u8.ToArray(), (string?)null));
    }

    [Fact]
    public void The_base64_string_overload_matches_the_raw_bytes()
    {
        var (privatePem, publicPem) = PushSigner.GenerateKeyPair();
        var signature = PushSigner.Sign(privatePem, "payload"u8.ToArray());
        Assert.True(PushSigner.Verify(publicPem, "payload"u8.ToArray(), Convert.ToBase64String(signature)));
        Assert.False(PushSigner.Verify(publicPem, "payload"u8.ToArray(), "!!!not base64!!!"));
    }

    [Fact]
    public void Signing_a_malformed_private_key_throws_because_that_is_a_configuration_error()
    {
        // A bad private key is a configuration error, not bad data from the network: it must
        // throw, so a misconfigured service says so instead of silently publishing nothing.
        Assert.ThrowsAny<ArgumentException>(() => PushSigner.Sign("not a pem", "payload"u8.ToArray()));
        Assert.ThrowsAny<ArgumentException>(() => PushSigner.Sign("", "payload"u8.ToArray()));
    }
}