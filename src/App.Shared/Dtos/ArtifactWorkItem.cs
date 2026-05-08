using LINKK.Domain;

namespace LINKK.Shared.Dtos;

public sealed record ArtifactWorkItem(
    Job Job,
    Artifact Artifact,
    CancellationToken CancellationToken);
