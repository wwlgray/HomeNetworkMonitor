using System.Text;
using HomeNetworkMonitor.Core;

namespace HomeNetworkMonitor.Tests;

public class SnapshotSignerTests
{
    private static Snapshot Sample(DateTimeOffset? takenAt = null) => new()
    {
        TakenAt = takenAt ?? new DateTimeOffset(2026, 12, 13, 9, 41, 7, TimeSpan.Zero),
        WindowSeconds = 300,
        Router = "peplink",
        Totals = new SnapshotTotals
        {
            UpBytes = 1_048_576, DownBytes = 10_485_760, Flows = 214, Devices = 12, Remotes = 37, Blocked = 3,
        },
        Devices =
        [
            new SnapshotDevice { Ip = "192.168.50.31", Name = "Laptop", UpBytes = 512, DownBytes = 40_960, Flows = 12, Remotes = 4 },
            new SnapshotDevice { Ip = "192.168.50.99", Name = null, UpBytes = 8, DownBytes = 64, Flows = 1, Remotes = 2 },
        ],
        Router_ = new SnapshotRouter { Ok = true, Error = null, DownKbps = 812.5, UpKbps = 41.25 },
    };

    [Fact]
    public void A_signed_snapshot_verifies_against_its_own_key()
    {
        var key = Encoding.UTF8.GetBytes(SnapshotSigner.NewKey());
        var signed = SignedSnapshot.Create(Sample(), key);
        Assert.True(signed.Verify(key));
        Assert.Equal(Snapshot.Version, signed.Version);
    }

    [Fact]
    public void A_tampered_payload_does_not_verify()
    {
        var key = Encoding.UTF8.GetBytes(SnapshotSigner.NewKey());
        var signed = SignedSnapshot.Create(Sample(), key);

        // The bytes that go over the wire are the payload and the signature. Change the payload -
        // the totals, a device count - and the signature no longer covers it.
        var original = Encoding.UTF8.GetString(signed.Snapshot.ToJson());
        var tampered = Encoding.UTF8.GetBytes(original.Replace("\"flows\":214", "\"flows\":999999"));
        Assert.NotEqual(original, Encoding.UTF8.GetString(tampered));

        // The tampered bytes do not verify against the signature the collector produced.
        Assert.False(SnapshotSigner.Verify(key, tampered, Encoding.UTF8.GetBytes(signed.Signature)));

        // A SignedSnapshot carries the snapshot and its signature together, so it always verifies
        // against its own payload. What it cannot do is prove the payload is the one that was signed:
        // that is the caller's job, and the line above is where it happens.
        Assert.True(signed.Verify(key));
    }

    [Fact]
    public void The_wrong_key_does_not_verify()
    {
        var signed = SignedSnapshot.Create(Sample(), Encoding.UTF8.GetBytes(SnapshotSigner.NewKey()));
        Assert.False(signed.Verify(Encoding.UTF8.GetBytes(SnapshotSigner.NewKey())));
    }

    [Fact]
    public void Signing_needs_a_key_and_refuses_an_empty_one()
    {
        Assert.Throws<ArgumentException>(() => SnapshotSigner.Sign([], [1, 2, 3]));
        Assert.Throws<ArgumentNullException>(() => SnapshotSigner.Sign(null!, [1, 2, 3]));
        Assert.Throws<ArgumentNullException>(() => SnapshotSigner.Sign([1], null!));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not base64!")]
    public void A_malformed_key_or_signature_is_refused_not_thrown(string? bad)
    {
        var payload = Encoding.UTF8.GetBytes("payload");
        var good = SnapshotSigner.Sign(Encoding.UTF8.GetBytes("key"), payload);

        Assert.False(SnapshotSigner.Verify(bad, payload, Convert.ToBase64String(good)));
        Assert.False(SnapshotSigner.Verify("key", payload, bad));
        Assert.False(SnapshotSigner.Verify("key", payload, (string?)null));
        Assert.False(SnapshotSigner.Verify("key", payload, ""));

        // A snapshot carrying a malformed signature is refused rather than throwing.
        var snapshot = SignedSnapshot.Create(Sample(), Encoding.UTF8.GetBytes("key")) with { Signature = bad ?? "" };
        Assert.False(snapshot.Verify(Encoding.UTF8.GetBytes("key")));
    }

    [Fact]
    public void A_new_key_is_url_safe_and_unique()
    {
        var key = SnapshotSigner.NewKey();
        Assert.DoesNotContain('+', key);
        Assert.DoesNotContain('/', key);
        Assert.NotEqual(key, SnapshotSigner.NewKey());
        Assert.Equal(64, SnapshotSigner.Hash(key).Length);
    }

    [Fact]
    public void The_json_is_the_exact_bytes_the_signature_covers()
    {
        var snapshot = Sample();
        var first = snapshot.ToJson();
        var second = snapshot.ToJson();
        Assert.Equal(first, second);
        Assert.StartsWith("""{"taken_at":""", Encoding.UTF8.GetString(first));
        Assert.Contains("""{"taken_at":"2026-12-13T09:41:07+00:00","window_seconds":300,""", Encoding.UTF8.GetString(first));
    }

    [Fact]
    public void Characters_json_escapes_come_back_out_the_way_they_went_in()
    {
        // System.Text.Json escapes an apostrophe as \u0027 instead of leaving it raw. The signature
        // covers the escaped bytes, so this is the behaviour the signing depends on.
        var snapshot = Sample() with { Devices = [new SnapshotDevice { Ip = "192.168.50.31", Name = "O'Brien", UpBytes = 1, DownBytes = 2, Flows = 3, Remotes = 4 }] };
        var json = Encoding.UTF8.GetString(snapshot.ToJson());
        Assert.Contains("\"name\":\"O\\u0027Brien\"", json);

        var back = System.Text.Json.JsonSerializer.Deserialize<Snapshot>(snapshot.ToJson(), Snapshot.Json)!;
        Assert.Equal("O'Brien", back.Devices[0].Name);
    }

    [Fact]
    public void A_snapshot_survives_a_round_trip_through_its_json()
    {
        var original = Sample();
        var back = System.Text.Json.JsonSerializer.Deserialize<Snapshot>(original.ToJson(), Snapshot.Json)!;

        // The values come back the same. The collections do not compare equal by type: the writer
        // was handed arrays, the reader hands back lists, so the elements are compared instead.
        Assert.Equal(original.TakenAt, back.TakenAt);
        Assert.Equal(original.WindowSeconds, back.WindowSeconds);
        Assert.Equal(original.Router, back.Router);
        Assert.Equal(original.Totals, back.Totals);
        Assert.Equal(original.Devices, back.Devices);
        Assert.Equal(original.Router_.Ok, back.Router_.Ok);
        Assert.Equal(original.Router_.Error, back.Router_.Error);
        Assert.Equal(original.Router_.Wan, back.Router_.Wan);
        Assert.Equal(original.Router_.DownKbps, back.Router_.DownKbps);
        Assert.Equal(original.Router_.UpKbps, back.Router_.UpKbps);
    }
}