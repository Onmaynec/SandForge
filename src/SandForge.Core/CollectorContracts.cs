using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using SandForge.Domain;

namespace SandForge.Core;

/// <summary>Version-one, closed-world collector protocol. No executable payloads or arbitrary query parameters.</summary>
public static class CollectorContracts
{
    public const int MaximumExtensions = 8;
    public const int MaximumManifestBytes = 32 * 1024;
    public const int MaximumPayloadBytes = 1024 * 1024;
    private static readonly Dictionary<string, string> StepCapabilities = new(StringComparer.Ordinal)
    {
        ["system-info"] = "guest.system.read",
        ["process-summary"] = "guest.processes.read",
        ["service-summary"] = "guest.services.read"
    };
    private static readonly HashSet<string> BuiltIns = new(StringComparer.OrdinalIgnoreCase)
    {
        "process-list", "installed-apps", "file-changes", "registry-changes", "services",
        "scheduled-tasks", "user-output", "provisioning"
    };

    public static bool IsBuiltIn(string id) => BuiltIns.Contains(id);
    public static bool IsId(string? id) => id is not null && Regex.IsMatch(id, @"\Asdk-[a-z0-9](?:[a-z0-9-]{0,47}[a-z0-9])?\z", RegexOptions.CultureInvariant);
    private static bool IsStepId(string? id) => id is not null && Regex.IsMatch(id, @"\A[a-z0-9](?:[a-z0-9-]{0,30}[a-z0-9])?\z", RegexOptions.CultureInvariant);
    private static bool IsVersion(string? version) => version is not null && Regex.IsMatch(version, @"\A(0|[1-9][0-9]{0,5})\.(0|[1-9][0-9]{0,5})\.(0|[1-9][0-9]{0,5})\z", RegexOptions.CultureInvariant);
    public static bool IsHash(string? hash) => hash is { Length: 64 } && hash.All(Uri.IsHexDigit);
    public static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    public static CollectorManifest ParseManifest(byte[] bytes)
    {
        if (bytes.Length > MaximumManifestBytes) throw Invalid("Collector_InvalidManifest");
        var manifest = Parse<CollectorManifest>(bytes);
        Validate(manifest);
        return manifest;
    }

    public static void Validate(CollectorManifest m)
    {
        if (m.SchemaVersion != 1 || m.Product != "SandForge" || m.Kind != "collector" ||
            !IsId(m.Id) || string.IsNullOrWhiteSpace(m.Name) || m.Name.Length > 120 || m.Name.Any(char.IsControl) ||
            !IsVersion(m.Version) || m.Phase is not ("before" or "after" or "both") ||
            m.TimeoutSeconds is < 1 or > 30 || m.MaximumItems is < 1 or > 1000 ||
            m.MaximumBytes is < 1024 or > MaximumPayloadBytes || m.Steps is null || m.Steps.Length is < 1 or > 8 ||
            m.Capabilities is null || m.Capabilities.Length is < 1 or > 3)
            throw Invalid("Collector_InvalidManifest");
        var expected = new HashSet<string>(StringComparer.Ordinal);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (CollectorStep step in m.Steps)
        {
            if (step is null || !IsStepId(step.Id) || !ids.Add(step.Id) || step.Type is null ||
                !StepCapabilities.TryGetValue(step.Type, out string? capability))
                throw Invalid("Collector_InvalidStep");
            expected.Add(capability);
        }
        if (m.Capabilities.Distinct(StringComparer.Ordinal).Count() != m.Capabilities.Length || !expected.SetEquals(m.Capabilities))
            throw Invalid("Collector_InvalidCapabilities");
    }

    public static IEnumerable<string> Phases(CollectorManifest manifest) =>
        manifest.Phase == "both" ? ["before", "after"] : [manifest.Phase];

    public static void ValidatePlan(SessionPlan plan)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        if (plan.CollectorExtensions.Count > MaximumExtensions) throw Invalid("Collector_InvalidManifest");
        foreach (var extension in plan.CollectorExtensions)
        {
            Validate(extension.Manifest);
            if (!ids.Add(extension.Manifest.Id) || !IsHash(extension.ManifestSha256) || !IsHash(extension.Fingerprint))
                throw Invalid("Collector_InvalidManifest");
        }
        if (!ids.SetEquals(plan.ArtifactCollectors.Where(id => !IsBuiltIn(id))))
            throw Invalid("Collector_InvalidManifest");
    }

    public static CollectorResultManifest ParseResult(byte[] bytes)
    {
        if (bytes.Length > MaximumManifestBytes) throw Invalid("Collector_InvalidResult");
        var r = Parse<CollectorResultManifest>(bytes);
        if (r.SchemaVersion != 1 || !IsId(r.CollectorId) || !IsVersion(r.CollectorVersion) ||
            !IsHash(r.ManifestSha256) || r.Phase is not ("before" or "after") ||
            r.ItemCount is < 0 or > 1000 || r.Files is null || r.Files.Length != 1 ||
            r.Files[0] is not { Path: "items.json", Size: >= 2 and <= MaximumPayloadBytes } file || !IsHash(file.Sha256) ||
            (r.Status == "completed" ? r.ErrorCode is not null :
                r.Status != (r.ItemCount > 0 ? "partial" : "failed") ||
                r.ErrorCode is not ("TIMEOUT" or "STEP_FAILED" or "QUOTA_EXCEEDED")))
            throw Invalid("Collector_InvalidResult");
        return r;
    }

    public static void ValidatePayload(byte[] bytes, CollectorManifest manifest, int count)
    {
        using var doc = JsonDocument.Parse(bytes);
        PackageVerifier.RejectDuplicateProperties(doc.RootElement);
        if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() != count)
            throw Invalid("Collector_InvalidResult");
        var types = manifest.Steps.ToDictionary(s => s.Id, s => s.Type, StringComparer.Ordinal);
        foreach (var row in doc.RootElement.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object ||
                !row.TryGetProperty("stepId", out var id) || id.ValueKind != JsonValueKind.String ||
                !types.TryGetValue(id.GetString()!, out string? type))
                throw Invalid("Collector_InvalidResult");
            bool valid = type switch
            {
                "system-info" => row.EnumerateObject().Count() == 4 && StringField(row, "version") && StringField(row, "build") && StringField(row, "architecture"),
                "process-summary" => row.EnumerateObject().Count() == 3 && StringField(row, "name") &&
                    row.TryGetProperty("processId", out var pid) && pid.ValueKind == JsonValueKind.Number && pid.TryGetInt32(out int number) && number >= 0,
                "service-summary" => row.EnumerateObject().Count() == 3 && StringField(row, "name") && StringField(row, "status"),
                _ => false
            };
            if (!valid) throw Invalid("Collector_InvalidResult");
        }
    }

    private static bool StringField(JsonElement row, string key) =>
        row.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String && value.GetString()!.Length <= 512;

    internal static T Parse<T>(byte[] bytes)
    {
        using var doc = JsonDocument.Parse(bytes);
        PackageVerifier.RejectDuplicateProperties(doc.RootElement);
        return doc.RootElement.Deserialize<T>(TemplateTrustStore.Json) ?? throw Invalid("Collector_InvalidManifest");
    }

    internal static byte[] ReadBounded(string path, int limit)
    {
        SafePaths.RejectReparsePoints(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > limit) throw Invalid("Collector_Quota");
        byte[] bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw Invalid("Collector_Quota");
        return bytes;
    }

    internal static InvalidDataException Invalid(string key) => new(DiagnosticText.Get(key));
}
