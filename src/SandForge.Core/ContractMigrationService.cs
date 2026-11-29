using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using SandForge.Domain;

namespace SandForge.Core;

public sealed record ContractMigrationResult(string ContractId, int FromVersion, int ToVersion, string OutputPath);

/// <summary>Explicit, non-destructive migrations of historical unsigned documents.</summary>
public sealed class ContractMigrationService(CompatibilityService compatibility)
{
    private const long MaxBytes = 16 * 1024 * 1024;
    private static readonly JsonSerializerOptions LegacyOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    public async Task<ContractMigrationResult> MigrateAsync(string source, string destination, string contractId, CancellationToken token)
    {
        var contract = compatibility.FindContract(contractId);
        if (contract is null || contract.Id is not ("template" or "config" or "report"))
            throw new InvalidDataException(DiagnosticText.Get("Migration_Unsupported", contractId));
        source = Path.GetFullPath(source);
        destination = Path.GetFullPath(destination);
        SafePaths.RejectReparsePoints(source);
        SafePaths.RejectReparsePoints(destination);
        if (File.Exists(destination) || Directory.Exists(destination) || source.Equals(destination, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(DiagnosticText.Get("Migration_OutputExists"));
        string directory = Path.GetDirectoryName(destination)!;
        if (!Directory.Exists(directory)) throw new DirectoryNotFoundException(directory);
        if (contract.Id == "template" &&
            (!Path.GetDirectoryName(source)!.Equals(directory, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) ||
             Path.GetExtension(source).ToLowerInvariant() is not (".yaml" or ".yml") ||
             Path.GetExtension(destination).ToLowerInvariant() is not (".yaml" or ".yml")))
            throw new InvalidDataException(DiagnosticText.Get("Migration_YamlLocation"));

        // Snapshot input before validation; YAML temporary file is beside source to retain reference semantics.
        string snapshot = Path.Combine(Path.GetDirectoryName(source)!, ".sandforge-migration-" + Guid.NewGuid().ToString("N") + Path.GetExtension(source));
        string output = Path.Combine(directory, ".sandforge-migration-" + Guid.NewGuid().ToString("N") + Path.GetExtension(destination));
        try
        {
            await using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (input.Length > MaxBytes) throw new InvalidDataException(DiagnosticText.Get("Migration_MaxBytes"));
                await using var snapshotStream = new FileStream(snapshot, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                await input.CopyToAsync(snapshotStream, token);
            }
            ContractValidationResult validation = await compatibility.ValidateAsync(snapshot, contract.Id, token);
            if (!validation.IsValid) throw new InvalidDataException(DiagnosticText.Get("Migration_Source", string.Join("; ", validation.Errors)));
            if (validation.DetectedVersion is not int from || !contract.DeprecatedVersions.Contains(from))
                throw new InvalidDataException(DiagnosticText.Get("Migration_Version", validation.DetectedVersion));
            string sourceText = await File.ReadAllTextAsync(snapshot, token);
            string migrated = contract.Id switch
            {
                "template" => MigrateTemplate(sourceText),
                "config" => MigrateConfig(sourceText),
                "report" => MigrateReport(sourceText),
                _ => throw new InvalidDataException(DiagnosticText.Get("Migration_Unsupported", contractId))
            };
            await using (var stream = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                byte[] bytes = new UTF8Encoding(false).GetBytes(migrated);
                await stream.WriteAsync(bytes, token);
                stream.Flush(flushToDisk: true);
            }
            ContractValidationResult result = await compatibility.ValidateAsync(output, contract.Id, token);
            if (!result.IsValid || result.DetectedVersion != contract.CurrentVersion)
                throw new InvalidDataException(DiagnosticText.Get("Migration_Destination", string.Join("; ", result.Errors)));
            token.ThrowIfCancellationRequested();
            SafePaths.RejectReparsePoints(destination);
            File.Move(output, destination, overwrite: false);
            return new(contract.Id, from, contract.CurrentVersion, destination);
        }
        finally
        {
            File.Delete(snapshot);
            File.Delete(output);
        }
    }

    private static string MigrateTemplate(string text)
    {
        var versionLines = Regex.Matches(text, @"(?m)^schemaVersion[ \t]*:.*$");
        if (versionLines.Count == 0) return "schemaVersion: 2" + (text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n") + text;
        if (versionLines.Count != 1 || !Regex.IsMatch(versionLines[0].Value, @"^schemaVersion[ \t]*:[ \t]*1[ \t]*(?:#.*)?\r?$"))
            throw new InvalidDataException(DiagnosticText.Get("Migration_YamlVersion"));
        return Regex.Replace(text, @"(?m)^(schemaVersion[ \t]*:[ \t]*)1(?=[ \t]*(?:#.*)?\r?$)", "${1}2");
    }

    private static string MigrateConfig(string source)
    {
        JsonObject document = ParseObject(source);
        SetProperty(document, "schemaVersion", JsonValue.Create(2));
        if (!HasProperty(document, "cache"))
            document["cache"] = JsonNode.Parse("""
                {"root":"%LocalAppData%\\SandForge\\cache","allowedTypes":["nuget","npm","pip","winget"],"defaultMaximumSizeMb":2048}
                """);
        if (!HasProperty(document, "updates"))
            document["updates"] = JsonNode.Parse("""
                {"repository":"Onmaynec/SandForge","channel":"stable","autoCheck":true,"autoApply":false,"intervalHours":24}
                """);
        return document.ToJsonString(LegacyOptions) + Environment.NewLine;
    }

    private static string MigrateReport(string source)
    {
        JsonObject root = ParseObject(source);
        bool envelope = HasProperty(root, "session");
        JsonObject original = envelope ? FindProperty(root, "session") as JsonObject
            ?? throw new InvalidDataException(DiagnosticText.Get("Migration_LegacyReport")) : root;
        SandboxSession session = ReadLegacySession(original.ToJsonString());
        JsonObject canonical = JsonSerializer.SerializeToNode(session, LegacyOptions)!.AsObject();
        MergeUnknown(canonical, original);
        string language = envelope ? FindProperty(root, "language")?.GetValue<string>() ?? "ru" : "ru";
        JsonObject migrated = envelope ? (JsonObject)root.DeepClone() : new JsonObject();
        SetProperty(migrated, "schemaVersion", JsonValue.Create(1));
        SetProperty(migrated, "language", JsonValue.Create(language));
        SetProperty(migrated, "generatedAt", JsonValue.Create(DateTimeOffset.UtcNow.ToString("O")));
        SetProperty(migrated, "generatorVersion", JsonValue.Create(typeof(ContractMigrationService).Assembly.GetName().Version!.ToString(3)));
        SetProperty(migrated, "session", canonical);
        return migrated.ToJsonString(LegacyOptions) + Environment.NewLine;
    }

    internal static SandboxSession ReadLegacySession(string json)
    {
        SandboxSession? session = JsonSerializer.Deserialize<SandboxSession>(json, LegacyOptions);
        if (session is null || string.IsNullOrWhiteSpace(session.Id) || string.IsNullOrWhiteSpace(session.TemplateId) ||
            session.CreatedAt == default || !Enum.IsDefined(session.Status) || !Enum.IsDefined(session.Risk) || !Enum.IsDefined(session.Cleanup) ||
            session.WorkspacePath is null || session.ConfigurationPath is null ||
            session.TargetFileHash is null || session.TargetFileHash.Length != 64 || session.TargetFileHash.Any(x => !Uri.IsHexDigit(x)) ||
            session.Artifacts is null || session.Collectors is null || session.Artifacts.Any(x => x is null) || session.Collectors.Any(x => x is null))
            throw new InvalidDataException(DiagnosticText.Get("Migration_LegacyReport"));
        return session;
    }

    private static JsonObject ParseObject(string json)
    {
        using var doc = JsonDocument.Parse(json);
        PackageVerifier.RejectDuplicateProperties(doc.RootElement);
        return JsonNode.Parse(json) as JsonObject ?? throw new InvalidDataException(DiagnosticText.Get("Contract_Root"));
    }

    private static bool HasProperty(JsonObject obj, string name) => obj.Any(p => p.Key.Equals(name, StringComparison.OrdinalIgnoreCase));
    private static JsonNode? FindProperty(JsonObject obj, string name) =>
        obj.FirstOrDefault(p => p.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;

    private static void SetProperty(JsonObject obj, string name, JsonNode? value)
    {
        foreach (string key in obj.Select(p => p.Key).Where(k => k.Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray()) obj.Remove(key);
        obj[name] = value;
    }

    private static void MergeUnknown(JsonNode output, JsonNode original)
    {
        if (output is JsonObject destination && original is JsonObject source)
        {
            foreach (var prop in source)
            {
                string? matching = destination.Select(p => p.Key).FirstOrDefault(k => k.Equals(prop.Key, StringComparison.OrdinalIgnoreCase));
                if (matching is null) destination[prop.Key] = prop.Value?.DeepClone();
                else if (destination[matching] is JsonNode child && prop.Value is JsonNode value) MergeUnknown(child, value);
            }
        }
        else if (output is JsonArray destArray && original is JsonArray sourceArray)
            for (int i = 0; i < Math.Min(destArray.Count, sourceArray.Count); i++)
                if (destArray[i] is JsonNode dest && sourceArray[i] is JsonNode src) MergeUnknown(dest, src);
    }
}
