using LINKK.Domain;

namespace LINKK.Domain.Tests;

public sealed class AuditCanonicalTests
{
    private static AuditEvent Sample(string message = "m") => new()
    {
        Timestamp = new DateTimeOffset(2026, 6, 20, 10, 0, 0, TimeSpan.Zero),
        JobId = Guid.Parse("11111111-1111-1111-1111-111111111111"),
        Type = AuditEventType.JobStarted,
        Outcome = AuditOutcome.Info,
        Message = message,
        Actor = "user@contoso",
    };

    [Fact]
    public void Canonical_excludes_seq_prev_and_hash()
    {
        var a = Sample();
        var b = a with { Seq = 999, PrevHash = "deadbeef", Hash = "cafe" };
        AuditCanonical.Canonical(a).Should().Be(AuditCanonical.Canonical(b));
    }

    [Fact]
    public void Canonical_changes_when_a_semantic_field_changes()
    {
        AuditCanonical.Canonical(Sample("one"))
            .Should().NotBe(AuditCanonical.Canonical(Sample("two")));
    }

    [Fact]
    public void ComputeHash_is_deterministic_and_hex64()
    {
        var e = Sample();
        var h1 = AuditCanonical.ComputeHash(AuditCanonical.GenesisHash, e);
        var h2 = AuditCanonical.ComputeHash(AuditCanonical.GenesisHash, e);
        h1.Should().Be(h2);
        h1.Should().MatchRegex("^[0-9a-f]{64}$");
    }

    [Fact]
    public void ComputeHash_depends_on_prev_hash()
    {
        var e = Sample();
        AuditCanonical.ComputeHash(AuditCanonical.GenesisHash, e)
            .Should().NotBe(AuditCanonical.ComputeHash("ff".PadRight(64, 'f'), e));
    }

    [Fact]
    public void Canonical_distinguishes_null_from_single_space()
    {
        var withNull = Sample() with { SourcePath = null };
        var withSpace = Sample() with { SourcePath = " " };
        AuditCanonical.Canonical(withNull).Should().NotBe(AuditCanonical.Canonical(withSpace));
    }
}
