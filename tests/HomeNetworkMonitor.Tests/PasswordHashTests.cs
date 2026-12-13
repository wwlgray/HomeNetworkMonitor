using HomeNetworkMonitor.Core;

namespace HomeNetworkMonitor.Tests;

public class PasswordHashTests
{
    private const string Password = "correct horse battery staple";

    [Fact]
    public void A_hash_verifies_against_the_password_it_came_from()
    {
        var stored = PasswordHash.Hash(Password, iterations: PasswordHash.MinimumIterations);
        Assert.True(PasswordHash.Verify(Password, stored));
        Assert.False(PasswordHash.Verify(Password + "!", stored));
    }

    [Fact]
    public void Hashes_of_the_same_password_differ()
    {
        var a = PasswordHash.Hash(Password, iterations: PasswordHash.MinimumIterations);
        var b = PasswordHash.Hash(Password, iterations: PasswordHash.MinimumIterations);
        Assert.NotEqual(a, b);
        Assert.True(PasswordHash.Verify(Password, a));
        Assert.True(PasswordHash.Verify(Password, b));
    }

    [Fact]
    public void A_downgraded_hash_is_refused_even_when_the_password_matches()
    {
        // A stored hash of fewer iterations than MinimumIterations is cheap to brute-force, so it is
        // rejected outright rather than accepted-and-warned about.
        var cheap = PasswordHash.Hash(Password, iterations: PasswordHash.MinimumIterations);
        var parts = cheap.Split('$');
        parts[1] = (PasswordHash.MinimumIterations - 1).ToString();
        Assert.False(PasswordHash.Verify(Password, string.Join('$', parts)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-hash")]
    [InlineData("pbkdf2-sha256$100000$bm90LWJhc2U2NCRub3QtYmFzZTY0")]
    [InlineData("argon2id$100000$c2FsdA==${c2ln)}")]
    public void Malformed_stored_values_are_refused(string? stored) =>
        Assert.False(PasswordHash.Verify(Password, stored));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void An_empty_password_never_verifies(string? password) =>
        Assert.False(PasswordHash.Verify(password, PasswordHash.Hash(Password, iterations: PasswordHash.MinimumIterations)));

    [Fact]
    public void Hashing_below_the_minimum_iteration_count_is_refused() =>
        Assert.Throws<ArgumentOutOfRangeException>(
            () => PasswordHash.Hash(Password, iterations: PasswordHash.MinimumIterations - 1));

    [Theory]
    [InlineData("admin", "admin", true)]
    [InlineData("Admin", "admin", true)]
    [InlineData(" admin ", "ADMIN", true)]
    [InlineData("admin", "root", false)]
    [InlineData(null, "admin", false)]
    [InlineData("admin", null, false)]
    [InlineData("", "admin", false)]
    public void User_names_match_ignoring_case_and_surrounding_space(string? given, string? expected, bool match) =>
        Assert.Equal(match, PasswordHash.UserNameMatches(given, expected));
}