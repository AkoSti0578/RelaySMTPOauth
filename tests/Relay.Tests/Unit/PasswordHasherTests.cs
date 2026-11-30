using Relay.Core.Security;

namespace Relay.Tests.Unit;

public class PasswordHasherTests
{
    [Fact]
    public void Hash_then_verify_succeeds()
    {
        var hash = PasswordHasher.Hash("Geheim123!", iterations: 1000);
        Assert.True(PasswordHasher.Verify("Geheim123!", hash));
    }

    [Fact]
    public void Wrong_password_fails()
    {
        var hash = PasswordHasher.Hash("Geheim123!", iterations: 1000);
        Assert.False(PasswordHasher.Verify("geheim123!", hash));
        Assert.False(PasswordHasher.Verify("", hash));
    }

    [Fact]
    public void Hash_is_salted_and_never_contains_plaintext()
    {
        var a = PasswordHasher.Hash("Printer2024", iterations: 1000);
        var b = PasswordHasher.Hash("Printer2024", iterations: 1000);
        Assert.NotEqual(a, b);
        Assert.DoesNotContain("Printer2024", a);
        Assert.StartsWith("pbkdf2-sha256$1000$", a);
    }

    [Fact]
    public void Default_iterations_are_used()
    {
        var hash = PasswordHasher.Hash("x");
        Assert.Contains($"${PasswordHasher.DefaultIterations}$", hash);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("plaintext")]
    [InlineData("pbkdf2-sha256$abc$AAAA$AAAA")]
    [InlineData("pbkdf2-sha256$1000$not-base64$AAAA")]
    [InlineData("md5$1000$AAAA$AAAA")]
    public void Malformed_hash_fails_without_exception(string? hash)
    {
        Assert.False(PasswordHasher.Verify("anything", hash));
    }
}
