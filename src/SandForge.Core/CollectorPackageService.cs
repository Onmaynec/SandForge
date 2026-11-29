using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using SandForge.Domain;

namespace SandForge.Core;

/// <summary>Only two exact entries are accepted; nothing is extracted or loaded as host code.</summary>
public sealed class CollectorPackageService(string dataDirectory)
{
    public const string Extension = ".sfcollector";
    private const int MaximumPackageBytes = 64 * 1024;
    private const string Algorithm = "ECDSA-P256-SHA256";
    private readonly string _root = Path.Combine(Path.GetFullPath(dataDirectory), "collectors");
    private readonly TemplateTrustStore _trust = new(dataDirectory);
    private sealed record Signature(int SchemaVersion, string Algorithm, string Fingerprint, string PublicKey, string SignatureValue);

    public void Pack(string manifestPath, string output, string? privateKey = null, string? password = null)
    {
        if (!output.EndsWith(Extension, StringComparison.OrdinalIgnoreCase)) throw CollectorContracts.Invalid("Collector_InvalidPackage");
        SafePaths.RejectReparsePoints(output);
        byte[] manifest = CollectorContracts.ReadBounded(manifestPath, CollectorContracts.MaximumManifestBytes);
        _ = CollectorContracts.ParseManifest(manifest);
        byte[]? signature = null;
        if (privateKey is not null)
        {
            using var key = ECDsa.Create();
            key.ImportFromEncryptedPem(File.ReadAllText(privateKey), password ?? throw CollectorContracts.Invalid("Collector_InvalidPackage"));
            signature = JsonSerializer.SerializeToUtf8Bytes(new Signature(1, Algorithm, TemplateTrustStore.Fingerprint(key),
                Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()),
                Convert.ToBase64String(key.SignData(manifest, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))), TemplateTrustStore.Json);
        }
        using var archive = new ZipArchive(new FileStream(output, FileMode.CreateNew), ZipArchiveMode.Create);
        Write(archive, "manifest.json", manifest);
        if (signature is not null) Write(archive, "signature.json", signature);
    }

    public CollectorPackageInfo Inspect(string path) => Verify(CollectorContracts.ReadBounded(path, MaximumPackageBytes));

    public CollectorPackageInfo Install(string path)
    {
        byte[] bytes = CollectorContracts.ReadBounded(path, MaximumPackageBytes);
        CollectorPackageInfo info = Verify(bytes);
        RequireTrusted(info);
        SafePaths.RejectReparsePoints(_root);
        Directory.CreateDirectory(_root);
        string target = InstalledPath(info.Manifest.Id);
        if (File.Exists(target))
        {
            if (CollectorContracts.ReadBounded(target, MaximumPackageBytes).AsSpan().SequenceEqual(bytes)) return info;
            throw CollectorContracts.Invalid("Collector_AlreadyInstalled");
        }
        string temp = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew)) file.Write(bytes);
            File.Move(temp, target);
        }
        finally { File.Delete(temp); }
        return info;
    }

    public void Remove(string id) => File.Delete(InstalledPath(id));

    public IEnumerable<CollectorPackageInfo> List()
    {
        SafePaths.RejectReparsePoints(_root);
        if (!Directory.Exists(_root)) yield break;
        foreach (string path in Directory.EnumerateFiles(_root, "*" + Extension, SearchOption.TopDirectoryOnly).OrderBy(x => x, StringComparer.Ordinal))
        {
            var info = Inspect(path);
            if (Path.GetFileName(path) != info.Manifest.Id + Extension) throw CollectorContracts.Invalid("Collector_InvalidPackage");
            yield return info;
        }
    }

    public IReadOnlyList<CollectorExtensionPlan> Resolve(IEnumerable<string> ids)
    {
        var plans = new List<CollectorExtensionPlan>();
        foreach (string id in ids.Where(id => !CollectorContracts.IsBuiltIn(id)))
        {
            if (!CollectorContracts.IsId(id) || plans.Count >= CollectorContracts.MaximumExtensions)
                throw CollectorContracts.Invalid("Collector_Unknown");
            string path = InstalledPath(id);
            if (!File.Exists(path)) throw CollectorContracts.Invalid("Collector_Unknown");
            var info = Inspect(path);
            RequireTrusted(info);
            if (info.Manifest.Id != id) throw CollectorContracts.Invalid("Collector_InvalidPackage");
            plans.Add(new(info.Manifest, info.ManifestSha256, info.Fingerprint!));
        }
        return plans;
    }

    private string InstalledPath(string id)
    {
        if (!CollectorContracts.IsId(id)) throw CollectorContracts.Invalid("Collector_Unknown");
        string path = Path.Combine(_root, id + Extension);
        SafePaths.RequireInside(_root, path);
        return path;
    }

    private static void RequireTrusted(CollectorPackageInfo info)
    {
        if (info.Status != TemplateTrustStatus.Trusted) throw CollectorContracts.Invalid("Collector_Untrusted");
    }

    private CollectorPackageInfo Verify(byte[] bytes)
    {
        try
        {
            using var archive = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
            if (archive.Entries.Count is < 1 or > 2 ||
                archive.Entries.Any(e => e.FullName is not ("manifest.json" or "signature.json")) ||
                archive.Entries.Select(e => e.FullName).Distinct(StringComparer.Ordinal).Count() != archive.Entries.Count)
                throw CollectorContracts.Invalid("Collector_InvalidPackage");
            byte[] manifestBytes = Read(archive.GetEntry("manifest.json"), CollectorContracts.MaximumManifestBytes);
            CollectorManifest manifest = CollectorContracts.ParseManifest(manifestBytes);
            string hash = CollectorContracts.Hash(manifestBytes);
            if (archive.GetEntry("signature.json") is not { } entry) return new(manifest, hash, TemplateTrustStatus.Unsigned, null);
            var signature = CollectorContracts.Parse<Signature>(Read(entry, 4096));
            if (signature.SchemaVersion != 1 || signature.Algorithm != Algorithm || signature.PublicKey is null || signature.SignatureValue is null)
                throw CollectorContracts.Invalid("Collector_InvalidPackage");
            using var key = ECDsa.Create();
            byte[] publicKey = Convert.FromBase64String(signature.PublicKey);
            key.ImportSubjectPublicKeyInfo(publicKey, out int read);
            string fingerprint = TemplateTrustStore.Fingerprint(key);
            if (read != publicKey.Length || fingerprint != signature.Fingerprint ||
                !key.VerifyData(manifestBytes, Convert.FromBase64String(signature.SignatureValue), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
                throw CollectorContracts.Invalid("Collector_InvalidPackage");
            return new(manifest, hash, _trust.Status(fingerprint), fingerprint);
        }
        catch (Exception e) when (e is JsonException or CryptographicException or FormatException or ArgumentException or IOException)
        { throw new InvalidDataException(DiagnosticText.Get("Collector_InvalidPackage"), e); }
    }

    private static byte[] Read(ZipArchiveEntry? entry, int limit)
    {
        if (entry is null || entry.Length > limit || entry.Length < 0) throw CollectorContracts.Invalid("Collector_Quota");
        using Stream stream = entry.Open();
        byte[] bytes = new byte[(int)entry.Length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw CollectorContracts.Invalid("Collector_Quota");
        return bytes;
    }

    private static void Write(ZipArchive archive, string name, byte[] bytes)
    {
        using Stream stream = archive.CreateEntry(name).Open();
        stream.Write(bytes);
    }
}
