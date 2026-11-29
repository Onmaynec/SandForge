namespace SandForge.Domain;

public sealed record CollectorStep
{
    public required string Id { get; init; }
    public required string Type { get; init; }
}

public sealed record CollectorManifest
{
    public required int SchemaVersion { get; init; }
    public required string Product { get; init; }
    public required string Kind { get; init; }
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Version { get; init; }
    public required string Phase { get; init; }
    public required string[] Capabilities { get; init; }
    public required int TimeoutSeconds { get; init; }
    public required int MaximumItems { get; init; }
    public required int MaximumBytes { get; init; }
    public required CollectorStep[] Steps { get; init; }
}

public sealed record CollectorExtensionPlan(CollectorManifest Manifest, string ManifestSha256, string Fingerprint);

public sealed record CollectorPackageInfo(CollectorManifest Manifest, string ManifestSha256, TemplateTrustStatus Status, string? Fingerprint);

public sealed record CollectorResultFile
{
    public required string Path { get; init; }
    public required int Size { get; init; }
    public required string Sha256 { get; init; }
}

public sealed record CollectorResultManifest
{
    public required int SchemaVersion { get; init; }
    public required string CollectorId { get; init; }
    public required string CollectorVersion { get; init; }
    public required string ManifestSha256 { get; init; }
    public required string Phase { get; init; }
    public required string Status { get; init; }
    public required string? ErrorCode { get; init; }
    public required int ItemCount { get; init; }
    public required CollectorResultFile[] Files { get; init; }
}
