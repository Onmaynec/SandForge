using System.Security.Cryptography;
using System.Text.Json;
using SandForge.Domain;

namespace SandForge.Core;

public sealed class ArtifactManager(long maximumTotalBytes = 1024L * 1024 * 1024) : IArtifactManager
{
    private const long MaximumArtifactBytes = 256L * 1024L * 1024L;
    private const int MaximumArtifacts = 10_000;

    public async Task<ArtifactImportResult> ImportAsync(SessionWorkspace workspace, CancellationToken cancellationToken)
    {
        if (maximumTotalBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maximumTotalBytes));
        long remaining = Math.Min(maximumTotalBytes, WorkspaceManager.MaximumWorkspaceBytes - SafePaths.Measure(workspace.Root, WorkspaceManager.MaximumWorkspaceBytes, cancellationToken));
        bool truncated = false;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var artifacts = new List<SessionArtifact>();
        var collectors = new List<CollectorResult>();
        Directory.CreateDirectory(workspace.Artifacts);

        foreach (var extension in CollectorResultImporter.ReadPlan(workspace))
        {
            foreach (string phase in CollectorContracts.Phases(extension.Manifest))
            {
                var imported = await CollectorResultImporter.ImportAsync(workspace, extension, phase, remaining, MaximumArtifacts - artifacts.Count, cancellationToken);
                collectors.Add(imported.Result);
                foreach (var artifact in imported.Artifacts)
                {
                    seen.Add(artifact.RelativePath);
                    artifacts.Add(artifact);
                    remaining -= artifact.Size;
                }
                truncated |= imported.Truncated;
            }
        }

        if (Directory.Exists(workspace.Output))
        {
            foreach (string source in SafePaths.EnumerateFiles(workspace.Output))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (artifacts.Count >= MaximumArtifacts) { truncated = true; break; }
                string relative = Path.GetRelativePath(workspace.Output, source).Replace('\\', '/');
                if (relative.StartsWith(".sandforge/sdk/", StringComparison.OrdinalIgnoreCase) ||
                    relative.StartsWith(".sandforge/collectors/sdk/", StringComparison.OrdinalIgnoreCase)) continue;
                if (relative.Equals(".sandforge/completed.json", StringComparison.OrdinalIgnoreCase) ||
                    relative.Equals(".sandforge/bootstrap-error.txt", StringComparison.OrdinalIgnoreCase) ||
                    relative.Equals(".sandforge/completed.tmp", StringComparison.OrdinalIgnoreCase)) continue;

                string type = relative.StartsWith(".sandforge/collectors/", StringComparison.OrdinalIgnoreCase)
                    ? "collector"
                    : "user-output";
                string publicRelative = type == "collector" ? relative[".sandforge/".Length..] : relative;
                if (!seen.Add(publicRelative)) throw new InvalidDataException(DiagnosticText.Get("SF0001"));
                if (type == "user-output" && publicRelative.StartsWith("collectors/", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException(DiagnosticText.Get("SF0002"));
                SessionArtifact? artifact = await ImportFileAsync(source, publicRelative, type, workspace.Artifacts, remaining, cancellationToken);
                if (artifact is null) { truncated = true; continue; }
                remaining -= artifact.Size;
                artifacts.Add(artifact);
                if (type == "collector") collectors.Add(await InspectCollectorAsync(Path.Combine(workspace.Artifacts, publicRelative), publicRelative, cancellationToken));
            }
        }

        string manifestPath = Path.Combine(workspace.Metadata, "artifacts.json");
        Directory.CreateDirectory(workspace.Metadata);
        await File.WriteAllTextAsync(manifestPath, JsonSerializer.Serialize(new { artifacts, collectors, truncated }, new JsonSerializerOptions { WriteIndented = true }), cancellationToken);
        return new ArtifactImportResult(artifacts, collectors, truncated);
    }

    private static async Task<SessionArtifact?> ImportFileAsync(string source, string relative, string type, string artifactDirectory, long remaining, CancellationToken cancellationToken)
    {
        SafePaths.RejectReparsePoints(source);
        string destination = Path.GetFullPath(Path.Combine(artifactDirectory, relative.Replace('/', Path.DirectorySeparatorChar)));
        SafePaths.RequireInside(artifactDirectory, destination);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        await using FileStream input = new(source, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous);
        long limit = Math.Min(remaining, MaximumArtifactBytes);
        if (input.Length > limit) return null;
        string temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        long total = 0;
        try
        {
            await using (FileStream output = new(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous))
            {
                byte[] buffer = new byte[81920];
                int read;
                while ((read = await input.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    if (read > limit - total) return null;
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    total += read;
                }
            }
            File.Move(temporary, destination, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
        return new SessionArtifact
        {
            Id = Guid.NewGuid().ToString("N"),
            Type = type,
            RelativePath = relative,
            Size = total,
            Sha256 = await ComputeSha256Async(destination, cancellationToken),
            CreatedAt = DateTimeOffset.UtcNow
        };
    }

    private static async Task<CollectorResult> InspectCollectorAsync(string path, string relative, CancellationToken cancellationToken)
    {
        string id = Path.GetFileNameWithoutExtension(path).Replace("-diff", string.Empty, StringComparison.OrdinalIgnoreCase);
        try
        {
            await using FileStream stream = File.OpenRead(path);
            using JsonDocument document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            JsonElement root = document.RootElement;
            int count = root.ValueKind switch
            {
                JsonValueKind.Array => root.GetArrayLength(),
                JsonValueKind.Object when root.TryGetProperty("items", out JsonElement items) && items.ValueKind == JsonValueKind.Array => items.GetArrayLength(),
                _ => 0
            };
            string? error = root.ValueKind == JsonValueKind.Object &&
                            root.TryGetProperty("error", out JsonElement errorElement) &&
                            errorElement.ValueKind == JsonValueKind.String
                ? errorElement.GetString()
                : null;
            return new CollectorResult { Id = id, RelativePath = relative, ItemCount = count, Error = error };
        }
        catch (Exception exception) when (exception is JsonException or IOException)
        {
            return new CollectorResult { Id = id, RelativePath = relative, Error = exception.Message };
        }
    }

    private static async Task<string> ComputeSha256Async(string path, CancellationToken cancellationToken)
    {
        await using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken));
    }
}
