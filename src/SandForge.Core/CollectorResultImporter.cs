using System.Text.Json;
using SandForge.Domain;

namespace SandForge.Core;

/// <summary>Import only expected collector phases from the private plan; never trust guest paths or metadata.</summary>
internal static class CollectorResultImporter
{
    public static IReadOnlyList<CollectorExtensionPlan> ReadPlan(SessionWorkspace workspace)
    {
        string path = Path.Combine(workspace.Metadata, "plan.json");
        if (!File.Exists(path)) return [];
        SafePaths.RejectReparsePoints(path);
        using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
        if (!doc.RootElement.TryGetProperty("CollectorExtensions", out var extensions)) return [];
        var plan = extensions.Deserialize<CollectorExtensionPlan[]>() ?? [];
        if (plan.Length > CollectorContracts.MaximumExtensions) throw CollectorContracts.Invalid("Collector_InvalidManifest");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var extension in plan)
        {
            CollectorContracts.Validate(extension.Manifest);
            if (!ids.Add(extension.Manifest.Id) || !CollectorContracts.IsHash(extension.ManifestSha256))
                throw CollectorContracts.Invalid("Collector_InvalidManifest");
        }
        return plan;
    }

    public static async Task<(CollectorResult Result, SessionArtifact[] Artifacts, bool Truncated)> ImportAsync(
        SessionWorkspace workspace, CollectorExtensionPlan extension, string phase, long remaining, int remainingFiles, CancellationToken token)
    {
        CollectorManifest manifest = extension.Manifest;
        string id = manifest.Id + ":" + phase;
        string relative = $"collectors/sdk/{manifest.Id}/{phase}";
        string source = Path.Combine(workspace.Output, ".sandforge", "sdk", manifest.Id, phase);
        string resultSource = Path.Combine(source, "result.json");
        string payloadSource = Path.Combine(source, "items.json");
        CollectorResult Failure(string key) => new() { Id = id, RelativePath = "", Error = DiagnosticText.Get(key) };
        try
        {
            token.ThrowIfCancellationRequested();
            SafePaths.RequireInside(workspace.Output, source);
            if (!File.Exists(resultSource)) return (Failure("Collector_MissingResult"), [], false);
            if (!Directory.EnumerateFileSystemEntries(source).Select(Path.GetFileName).ToHashSet(StringComparer.Ordinal)
                .SetEquals(["result.json", "items.json"]))
                return (Failure("Collector_InvalidResult"), [], false);
            byte[] receipt = CollectorContracts.ReadBounded(resultSource, CollectorContracts.MaximumManifestBytes);
            var result = CollectorContracts.ParseResult(receipt);
            if (result.CollectorId != manifest.Id || result.CollectorVersion != manifest.Version ||
                !string.Equals(result.ManifestSha256, extension.ManifestSha256, StringComparison.OrdinalIgnoreCase) ||
                result.Phase != phase || result.ItemCount > manifest.MaximumItems || result.Files[0].Size > manifest.MaximumBytes)
                return (Failure("Collector_InvalidResult"), [], false);
            byte[] payload = CollectorContracts.ReadBounded(payloadSource, manifest.MaximumBytes);
            if (payload.Length != result.Files[0].Size ||
                !CollectorContracts.Hash(payload).Equals(result.Files[0].Sha256, StringComparison.OrdinalIgnoreCase))
                return (Failure("Collector_InvalidResult"), [], false);
            CollectorContracts.ValidatePayload(payload, manifest, result.ItemCount);
            if ((long)receipt.Length + payload.Length > remaining || remainingFiles < 2)
                return (Failure("Collector_Quota"), [], true);

            string destination = Path.Combine(workspace.Artifacts, relative);
            SafePaths.RequireInside(workspace.Artifacts, destination);
            Directory.CreateDirectory(destination);
            // Write only the exact bytes already checked; never reread guest files after hashing.
            var files = new List<SessionArtifact>();
            foreach (var (name, bytes) in new[] { ("items.json", payload), ("result.json", receipt) })
            {
                string path = Path.Combine(destination, name);
                SafePaths.RequireInside(workspace.Artifacts, path);
                string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    await File.WriteAllBytesAsync(temporary, bytes, token);
                    File.Move(temporary, path, true);
                }
                finally { File.Delete(temporary); }
                files.Add(new SessionArtifact
                {
                    Id = Guid.NewGuid().ToString("N"), Type = "collector", RelativePath = relative + "/" + name,
                    Size = bytes.Length, Sha256 = CollectorContracts.Hash(bytes), CreatedAt = DateTimeOffset.UtcNow
                });
            }
            return (new CollectorResult
            {
                Id = id, RelativePath = relative + "/items.json", ItemCount = result.ItemCount,
                Error = result.ErrorCode is null ? null : DiagnosticText.Get("Collector_ResultError", result.ErrorCode)
            }, files.ToArray(), false);
        }
        catch (Exception e) when (e is InvalidDataException or JsonException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            return (Failure("Collector_InvalidResult"), [], false);
        }
    }
}
