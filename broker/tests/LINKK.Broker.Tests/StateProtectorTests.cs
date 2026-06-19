using System.Security.Cryptography;
using LINKK.Broker.Auth;

namespace LINKK.Broker.Tests;

public sealed class StateProtectorTests
{
    private static StateProtector NewProtector()
        => new(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));

    private static ConsentState SampleState()
        => new(Guid.NewGuid(), "source", "nonce123", 1_000_000);

    [Fact]
    public void Roundtrip_returns_original_state()
    {
        var p = NewProtector();
        var state = SampleState();
        var token = p.Protect(state);

        p.TryUnprotect(token, TimeSpan.FromMinutes(10), nowUnix: 1_000_060, out var back)
            .Should().BeTrue();
        back.Should().Be(state);
    }

    [Fact]
    public void Tampered_payload_fails_validation()
    {
        var p = NewProtector();
        var token = p.Protect(SampleState());
        var tampered = "AAAA" + token.Substring(4);

        p.TryUnprotect(tampered, TimeSpan.FromMinutes(10), nowUnix: 1_000_060, out var back)
            .Should().BeFalse();
        back.Should().BeNull();
    }

    [Fact]
    public void Expired_state_fails_validation()
    {
        var p = NewProtector();
        var token = p.Protect(SampleState()); // issued at 1_000_000

        p.TryUnprotect(token, TimeSpan.FromMinutes(10), nowUnix: 1_000_000 + 601, out _)
            .Should().BeFalse();
    }

    [Fact]
    public void Different_key_fails_validation()
    {
        var token = NewProtector().Protect(SampleState());
        NewProtector().TryUnprotect(token, TimeSpan.FromMinutes(10), 1_000_060, out _)
            .Should().BeFalse();
    }

    [Fact]
    public void Malformed_token_fails_gracefully()
    {
        NewProtector().TryUnprotect("not-a-token", TimeSpan.FromMinutes(10), 1_000_060, out var back)
            .Should().BeFalse();
        back.Should().BeNull();
    }

    [Fact]
    public void Non_base64_payload_fails_gracefully()
    {
        var p = NewProtector();
        // valid dot-split, but payload is not base64url — must return false, not throw
        NewProtector().TryUnprotect("!!!.AAAA", TimeSpan.FromMinutes(10), 1_000_060, out var back)
            .Should().BeFalse();
        back.Should().BeNull();
    }

    [Fact]
    public void Future_dated_state_fails_validation()
    {
        var p = NewProtector();
        var token = p.Protect(SampleState()); // issued at 1_000_000
        // now is BEFORE issued time → negative age → must reject
        p.TryUnprotect(token, TimeSpan.FromMinutes(10), nowUnix: 999_000, out _)
            .Should().BeFalse();
    }
}
