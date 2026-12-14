using System.Text;
using System.Text.Json;
using HomeNetworkMonitor.Core;
using HomeNetworkMonitor.Service;

namespace HomeNetworkMonitor.Tests;

public class PushEnvelopeTests
{
    private static (string PrivatePem, string PublicPem) Keys() => PushSigner.GenerateKeyPair();

    /// <summary>The envelope's JSON as text, so a test can tamper with it as a string. This is
    /// the exact text the sender signed, produced by the envelope's own encoder.</summary>
    private static string Json(PushEnvelope envelope) => Encoding.UTF8.GetString(envelope.ToJson());

    /// <summary>Replaces one substring in the JSON text, failing the test when it is not there:
    /// a replacement that silently matches nothing would make a tamper test pass for the wrong
    /// reason. The byte-array overloads of <c>string.Replace</c> do not exist.</summary>
    private static string Replace(string text, string oldText, string newText)
    {
        Assert.Contains(oldText, text, StringComparison.Ordinal);
        return text.Replace(oldText, newText, StringComparison.Ordinal);
    }

    [Fact]
    public void A_signed_envelope_verifies_against_the_public_key()
    {
        var (privatePem, publicPem) = Keys();
        var envelope = PushEnvelope.Create("snapshot", """{"taken_at":"2026-12-14T00:00:00Z"}""", privatePem);

        Assert.True(PushVerifier.VerifySignature(publicPem, envelope.ToJson(), envelope.Signature));
    }

    [Fact]
    public void The_signature_covers_the_timestamp_and_nonce_so_either_cannot_be_changed()
    {
        var (privatePem, publicPem) = Keys();
        var envelope = PushEnvelope.Create("snapshot", "{}", privatePem);
        var raw = Json(envelope);

        // Flip the nonce in the raw bytes: the signature no longer covers what was received.
        var tampered = Encoding.UTF8.GetBytes(Replace(raw, envelope.Nonce, "AAAAAAAAAAAAAAAAAAAAAA"));
        Assert.False(PushVerifier.VerifySignature(publicPem, tampered, envelope.Signature));

        // Shift the timestamp by an hour the same way. The envelope's encoder escapes some
        // characters, so take the text as it actually arrived rather than as it round-trips.
        var stamp = JsonSerializer.Serialize(envelope.Timestamp, PushEnvelope.Json);
        var shifted = Encoding.UTF8.GetBytes(Replace(raw,
            stamp, JsonSerializer.Serialize(envelope.Timestamp.AddHours(1), PushEnvelope.Json)));
        Assert.False(PushVerifier.VerifySignature(publicPem, shifted, envelope.Signature));
    }

    [Fact]
    public void A_payload_change_breaks_the_signature()
    {
        var (privatePem, publicPem) = Keys();
        var envelope = PushEnvelope.Create("snapshot", """{"a":1}""", privatePem);

        // The payload is a JSON string inside the envelope, so its quotes arrive escaped in the
        // signed bytes. Build that escaped form with the envelope's own encoder instead of typing
        // the escapes by hand.
        var before = JsonSerializer.Serialize("""{"a":1}""", PushEnvelope.Json);
        var after = JsonSerializer.Serialize("""{"a":2}""", PushEnvelope.Json);
        var tampered = Encoding.UTF8.GetBytes(Replace(Json(envelope), before, after));
        Assert.False(PushVerifier.VerifySignature(publicPem, tampered, envelope.Signature));
    }

    [Fact]
    public void A_member_named_twice_is_refused()
    {
        // Two members with the same name: which one is the payload is ambiguous, so the bytes are
        // not the sender's and nothing is accepted. A verbatim string, where "" is one quote.
        var (_, publicPem) = Keys();
        var body = """{"payload":{"a":1},"payload":{"a":2},"signature":"c2ln"}""";
        Assert.False(PushVerifier.VerifySignature(publicPem, Encoding.UTF8.GetBytes(body), "c2ln"));
    }

    [Fact]
    public void A_signature_from_another_key_fails()
    {
        var (_, publicPem) = Keys();
        var (otherPrivatePem, _) = Keys();
        var envelope = PushEnvelope.Create("snapshot", "{}", otherPrivatePem);
        Assert.False(PushVerifier.VerifySignature(publicPem, envelope.ToJson(), envelope.Signature));
    }

    [Fact]
    public void The_blanked_bytes_match_what_the_sender_signed()
    {
        var (privatePem, publicPem) = Keys();
        var envelope = PushEnvelope.Create("snapshot", "{}", privatePem);
        var raw = Encoding.UTF8.GetBytes(Json(envelope));

        // What the sender signed: the envelope serialised with an empty signature, in the same
        // encoder. The verifier blanks the received value in place, so the two byte sequences
        // must be identical - note that the Web defaults' JavaScript encoder escapes '+' and '"',
        // so re-serialising with the default encoder would not produce the same bytes.
        var blanked = PushVerifier.BlankSignatureValue(raw);
        Assert.NotNull(blanked);
        var senderSigned = JsonSerializer.SerializeToUtf8Bytes(envelope with { Signature = "" }, PushEnvelope.Json);
        Assert.Equal(senderSigned, blanked);

        // ECDSA signing is not deterministic, so the signature cannot be recomputed and compared.
        // Verify it instead - that is the check the website makes anyway.
        Assert.True(PushSigner.Verify(publicPem, senderSigned, envelope.Signature));

        // And the blanked bytes parse back to the same envelope, signature field empty.
        var rebuilt = JsonSerializer.Deserialize<PushEnvelope>(blanked!)!;
        Assert.Equal("", rebuilt.Signature);
        Assert.Equal(envelope.Version, rebuilt.Version);
        Assert.Equal(envelope.Kind, rebuilt.Kind);
        Assert.Equal(envelope.Nonce, rebuilt.Nonce);
        Assert.Equal(envelope.Payload, rebuilt.Payload);
        Assert.Equal(envelope.Timestamp, rebuilt.Timestamp);
    }

    [Fact]
    public void A_body_without_a_signature_member_is_refused()
    {
        var (privatePem, publicPem) = Keys();
        var envelope = PushEnvelope.Create("snapshot", "{}", privatePem);
        // Cut the signature member out of the raw JSON by hand: from the comma before it to the
        // end of its value. The result is a valid envelope with no signature at all.
        var text = Json(envelope);
        var memberStart = text.IndexOf(",\"signature\":", StringComparison.Ordinal);
        Assert.True(memberStart >= 0);
        var valueStart = text.IndexOf(':', memberStart) + 1;
        var valueEnd = text.IndexOf('"', valueStart + 1);
        var noSignature = Encoding.UTF8.GetBytes(
            string.Concat(text.AsSpan(0, memberStart), text.AsSpan(valueEnd + 1)));
        Assert.False(PushVerifier.VerifySignature(publicPem, noSignature, envelope.Signature));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("!!!")]
    public void A_missing_or_malformed_signature_is_refused(string? signature)
    {
        var (_, publicPem) = Keys();
        Assert.False(PushVerifier.VerifySignature(publicPem, "{}"u8.ToArray(), signature));
    }

    [Fact]
    public void A_malformed_body_is_refused_not_thrown()
    {
        var (_, publicPem) = Keys();
        Assert.False(PushVerifier.VerifySignature(publicPem, "not json"u8.ToArray(), "c2ln"));
        Assert.False(PushVerifier.VerifySignature(publicPem, "[]"u8.ToArray(), "c2ln"));
    }

    [Fact]
    public void Freshness_uses_the_five_minute_window()
    {
        var now = DateTimeOffset.UtcNow;
        Assert.True(PushVerifier.IsFresh(now.AddSeconds(-60), now));
        Assert.True(PushVerifier.IsFresh(now.AddSeconds(-299), now));
        Assert.False(PushVerifier.IsFresh(now.AddSeconds(-301), now));
        // A clock a little fast is tolerated the same way, within the window.
        Assert.True(PushVerifier.IsFresh(now.AddSeconds(60), now));
        Assert.False(PushVerifier.IsFresh(now.AddSeconds(301), now));
    }

    [Fact]
    public void Every_envelope_carries_a_fresh_nonce()
    {
        var (privatePem, _) = Keys();
        var nonces = new HashSet<string>();
        for (var i = 0; i < 50; i++)
            Assert.True(nonces.Add(PushEnvelope.Create("snapshot", "{}", privatePem).Nonce));
    }
}