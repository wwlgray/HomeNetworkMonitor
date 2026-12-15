using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HomeNetworkMonitor.Core;

/// <summary>
/// The signed push envelope: what the service POSTs to the website and what the website must
/// verify before it stores anything.
///
/// It lives in Core, not in the service, because both sides need it: the service signs with it,
/// and the website (HomeNetworkMonitor.Web) references Core to verify. Hand-copying it into the site would
/// break the one thing that matters here - both sides agreeing on the exact bytes.
///
/// The signature covers the envelope's own bytes - timestamp, nonce, kind, payload - with the
/// service's ECDSA P-256 private key. The website holds only the public key, so it can verify
/// but never forge. Every push carries a timestamp and a nonce: the website refuses anything
/// older than five minutes or any nonce it has already seen, which is what makes a captured
/// push useless for replay.
///
/// The JSON property order and the camel/snake naming below are part of the contract: the
/// website verifies the exact bytes it receives, so changing them breaks verification.
/// </summary>
public sealed record PushEnvelope
{
    /// <summary>Contract version. Bump it when the shape changes in a way a reader must handle.</summary>
    public const int ContractVersion = 1;

    /// <summary>How old a push may be before the website refuses it. Five minutes, per the brief.</summary>
    public static readonly TimeSpan MaximumAge = TimeSpan.FromMinutes(5);

    [JsonPropertyName("version")]
    public int Version { get; init; } = ContractVersion;

    [JsonPropertyName("kind")]
    public required string Kind { get; init; }

    [JsonPropertyName("timestamp")]
    public required DateTimeOffset Timestamp { get; init; }

    [JsonPropertyName("nonce")]
    public required string Nonce { get; init; }

    /// <summary>The signed payload, as JSON text. The kind decides how the reader parses it.</summary>
    [JsonPropertyName("payload")]
    public required string Payload { get; init; }

    /// <summary>Base64 ECDSA P-256 signature over the envelope's exact JSON bytes.</summary>
    [JsonPropertyName("signature")]
    public required string Signature { get; init; }

    /// <summary>
    /// Serialises to the exact JSON the signature covers. Property order and naming are part of
    /// the contract with the website.
    /// </summary>
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        WriteIndented = false,
    };

    public byte[] ToJson() => JsonSerializer.SerializeToUtf8Bytes(this, Json);

    /// <summary>Builds a signed envelope for one push. The nonce is 128 random bits, base64url.</summary>
    public static PushEnvelope Create(string kind, string payloadJson, string privateKeyPem,
        DateTimeOffset? timestamp = null)
    {
        ArgumentNullException.ThrowIfNull(kind);
        ArgumentNullException.ThrowIfNull(payloadJson);
        ArgumentNullException.ThrowIfNull(privateKeyPem);

        var envelope = new PushEnvelope
        {
            Kind = kind,
            Timestamp = timestamp ?? DateTimeOffset.UtcNow,
            Nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16))
                .TrimEnd('=').Replace('+', '-').Replace('/', '_'),
            Payload = payloadJson,
            Signature = "", // signed below; the field is part of the serialised bytes, so it is
        };                        // filled in before serialising, not after.

        // The signature covers the envelope with the signature field present but empty:
        // serialise with it empty, sign those bytes, then put the signature in. The website
        // reconstructs the same bytes by blanking the received value in place (PushVerifier).
        var unsigned = JsonSerializer.SerializeToUtf8Bytes(envelope with { Signature = "" }, Json);
        var signature = PushSigner.Sign(privateKeyPem, unsigned);
        return envelope with { Signature = Convert.ToBase64String(signature) };
    }
}

/// <summary>
/// The website side of the check: verify a received envelope against the public key, the clock
/// and the nonce store. Returns false for anything malformed, stale, replayed or wrongly signed -
/// never throws, because the input arrived from elsewhere.
///
/// The signature covers the envelope's exact received bytes with the signature's value blanked
/// - not a re-serialised object. Rebuilding from a parsed document would let the sender's
/// property order drift from the verifier's and silently break every push, so the blanking is
/// textual: find the signature member, blank its value, and verify what is left.
/// </summary>
public static class PushVerifier
{
    /// <summary>
    /// Verifies the signature over the received bytes. The caller passes the raw body and the
    /// signature field's value as it arrived.
    /// </summary>
    public static bool VerifySignature(string publicKeyPem, byte[] rawBody, string? signatureBase64)
    {
        if (string.IsNullOrWhiteSpace(signatureBase64)) return false;
        var unsigned = BlankSignatureValue(rawBody);
        if (unsigned is null) return false;
        return PushSigner.Verify(publicKeyPem, unsigned, signatureBase64);
    }

    /// <summary>
    /// The received bytes with the signature's value replaced by an empty string - exactly the
    /// bytes <see cref="PushEnvelope.Create"/> signed. Null when the body is not a JSON object,
    /// has no signature member, has a signature that is not a string, or names the same member
    /// twice. The blanking is textual, not a re-serialised object: the sender's property order is
    /// the contract, and rebuilding from a parsed document would let it drift.
    /// </summary>
    internal static byte[]? BlankSignatureValue(byte[] rawBody)
    {
        Utf8JsonReader reader;
        try
        {
            reader = new Utf8JsonReader(rawBody);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return null;
        }
        catch (JsonException)
        {
            return null; // the body did not parse: malformed, not an error to throw
        }

        var text = Encoding.UTF8.GetString(rawBody);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int? valueStart = null, valueEnd = null;

        // Walk the top level. Every value is skipped whole, so a member's name inside the payload
        // string is never mistaken for a member of this object. The reader throws on anything that
        // does not parse, and this whole method must answer with a refusal rather than an exception.
        try
        {
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject) break;
                if (reader.TokenType != JsonTokenType.PropertyName) return null;
                var name = reader.GetString();
                if (name is null || !seen.Add(name)) return null; // a repeated name means the bytes are ambiguous

                if (string.Equals(name, "signature", StringComparison.Ordinal))
                {
                    if (!reader.Read() || reader.TokenType != JsonTokenType.String) return null;
                    // The span is the value between the quotes, so the quotes sit just outside it.
                    var opening = (int)reader.TokenStartIndex;
                    var closing = opening + reader.ValueSpan.Length + 1;
                    if (closing >= text.Length || text[closing] != '"') return null;
                    valueStart = opening;
                    valueEnd = closing;
                }
                else if (!SkipValue(ref reader))
                {
                    return null;
                }
            }
        }
        catch (JsonException)
        {
            return null;
        }

        if (valueStart is null || valueEnd is null) return null;
        var blanked = string.Concat(text.AsSpan(0, valueStart.Value), "\"\"", text.AsSpan(valueEnd.Value + 1));
        return Encoding.UTF8.GetBytes(blanked);
    }

    /// <summary>Steps past the value the reader is positioned on, whatever it is. False when it
    /// runs off the end, which is malformed input rather than a reason to throw.</summary>
    private static bool SkipValue(ref Utf8JsonReader reader)
    {
        if (reader.TokenType == JsonTokenType.StartObject || reader.TokenType == JsonTokenType.StartArray)
        {
            var depth = 1;
            while (depth > 0 && reader.Read())
            {
                switch (reader.TokenType)
                {
                    case JsonTokenType.StartObject:
                    case JsonTokenType.StartArray:
                        depth++;
                        break;
                    case JsonTokenType.EndObject:
                    case JsonTokenType.EndArray:
                        depth--;
                        break;
                }
            }
            return depth == 0;
        }
        return reader.Read();
    }

    /// <summary>True when the envelope's timestamp is within the maximum age of <paramref name="now"/>.</summary>
    public static bool IsFresh(DateTimeOffset timestamp, DateTimeOffset now) =>
        now - timestamp <= PushEnvelope.MaximumAge && timestamp <= now + PushEnvelope.MaximumAge;
}