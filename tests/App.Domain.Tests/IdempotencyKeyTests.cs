using LINKK.Domain;

namespace LINKK.Domain.Tests;

public class IdempotencyKeyTests
{
    [Fact]
    public void Compute_is_deterministic_for_identical_inputs()
    {
        var tenant = Guid.NewGuid();
        var site = Guid.NewGuid();

        var k1 = IdempotencyKey.Compute(tenant, "list-id-42", site, ArtifactKind.List, "scope-v1");
        var k2 = IdempotencyKey.Compute(tenant, "list-id-42", site, ArtifactKind.List, "scope-v1");

        k1.Should().Be(k2);
        k1.Value.Should().HaveLength(64);
    }

    [Fact]
    public void Compute_differs_when_any_input_changes()
    {
        var tenant = Guid.NewGuid();
        var site = Guid.NewGuid();
        var baseKey = IdempotencyKey.Compute(tenant, "id", site, ArtifactKind.List, "scope");

        IdempotencyKey.Compute(Guid.NewGuid(), "id", site, ArtifactKind.List, "scope").Should().NotBe(baseKey);
        IdempotencyKey.Compute(tenant, "other", site, ArtifactKind.List, "scope").Should().NotBe(baseKey);
        IdempotencyKey.Compute(tenant, "id", Guid.NewGuid(), ArtifactKind.List, "scope").Should().NotBe(baseKey);
        IdempotencyKey.Compute(tenant, "id", site, ArtifactKind.Library, "scope").Should().NotBe(baseKey);
        IdempotencyKey.Compute(tenant, "id", site, ArtifactKind.List, "scope-v2").Should().NotBe(baseKey);
    }
}
