using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using SandForge.Domain;

namespace SandForge.Core;

/// <summary>Signed YAML snapshots. All dependency files are covered by the exact signed manifest bytes.</summary>
public sealed class TemplatePackageService(TemplateTrustStore trust)
{
    public const string Extension = ".sftemplate";
    public const long MaximumBytes = 16 * 1024 * 1024;
    private const int MaximumFiles = 256;
    private const string Algorithm = "ECDSA-P256-SHA256";
    private sealed record Entry(string Path, [property: JsonRequired] long Size, string Sha256);
    private sealed record Manifest(int SchemaVersion, string Product, string EntryPoint, List<Entry> Files);
    private sealed record Signature(int SchemaVersion, string Algorithm, string Fingerprint, string PublicKey, string SignatureValue);

    public void Pack(string root, string entryPoint, string output, string? privateKey = null, string? password = null)
    {
        root = Path.GetFullPath(root);
        output = Path.GetFullPath(output);
        SafePaths.RejectReparsePoints(output);
        if (!output.EndsWith(Extension, StringComparison.OrdinalIgnoreCase) || SafePaths.IsInside(root, output))
            throw new InvalidDataException(DiagnosticText.Get("SF0102"));
        string entry = YamlPath(entryPoint);
        var files = new List<(string Path, byte[] Bytes)>();
        long size = 0;
        foreach (string file in SafePaths.EnumerateFiles(root))
        {
            string relative = YamlPath(Path.GetRelativePath(root, file));
            if (files.Count >= MaximumFiles || new FileInfo(file).Length > MaximumBytes - size)
                throw new InvalidDataException(DiagnosticText.Get("SF0103"));
            byte[] bytes = File.ReadAllBytes(file);
            size += bytes.Length;
            if (size > MaximumBytes) throw new InvalidDataException(DiagnosticText.Get("SF0103"));
            files.Add((relative, bytes));
        }
        if (files.Select(x => x.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() != files.Count || !files.Any(x => x.Path == entry))
            throw new InvalidDataException(DiagnosticText.Get("SF0104"));
        var manifest = new Manifest(1, "SandForge", entry, files.OrderBy(x => x.Path, StringComparer.Ordinal)
            .Select(x => new Entry(x.Path, x.Bytes.Length, Convert.ToHexString(SHA256.HashData(x.Bytes)))).ToList());
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(manifest, TemplateTrustStore.Json);
        byte[]? signature = null;
        if (privateKey is not null)
        {
            using var key = ECDsa.Create();
            key.ImportFromEncryptedPem(File.ReadAllText(privateKey), password ?? throw new InvalidDataException(DiagnosticText.Get("SF0105")));
            string fingerprint = TemplateTrustStore.Fingerprint(key);
            signature = JsonSerializer.SerializeToUtf8Bytes(new Signature(1, Algorithm, fingerprint,
                Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()),
                Convert.ToBase64String(key.SignData(json, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))), TemplateTrustStore.Json);
        }
        using var archive = new ZipArchive(new FileStream(output, FileMode.CreateNew), ZipArchiveMode.Create);
        Write(archive, "manifest.json", json);
        if (signature is not null) Write(archive, "signature.json", signature);
        foreach (var file in files) Write(archive, "templates/" + file.Path, file.Bytes);
    }

    public TemplateTrustInfo Inspect(string path)
    {
        string root = CreateStage();
        try
        {
            var result = Verify(path, root);
            string entry = JsonSerializer.Serialize(result.EntryPoint);
            using var reader = File.OpenText(Path.Combine(root, "templates", result.EntryPoint));
            char[] buffer = new char[8192];
            int count = reader.ReadBlock(buffer, 0, buffer.Length);
            string preview = JsonSerializer.Serialize(new string(buffer, 0, count));
            if (!reader.EndOfStream) preview += DiagnosticText.Get("Trust_Truncated");
            return result.Trust with { Message = result.Trust.Message + " " + DiagnosticText.Get("Trust_Preview", entry, preview) };
        }
        catch (Exception e) when (e is InvalidDataException or IOException or JsonException or CryptographicException or FormatException or ArgumentException)
        { return new(TemplateTrustStatus.Modified, null, e.Message); }
        finally { Directory.Delete(root, true); }
    }

    internal async Task<TemplateDefinition> LoadAsync(string path, TemplateEngine engine, CancellationToken token)
    {
        string root = CreateStage();
        try
        {
            var checkedPackage = Verify(path, root);
            if (checkedPackage.Trust.Status != TemplateTrustStatus.Trusted)
                throw new InvalidDataException(DiagnosticText.Get("SF0106", checkedPackage.Trust.Status, checkedPackage.Trust.Message));
            string templateRoot = Path.Combine(root, "templates");
            TemplateDefinition template = await engine.LoadYamlAsync(Path.Combine(templateRoot, checkedPackage.EntryPoint), templateRoot, token);
            if (template.Provisioning.Installers.Count != 0)
                throw new InvalidDataException(DiagnosticText.Get("SF0107"));
            return template with { Trust = checkedPackage.Trust, Sources = [Path.GetFullPath(path)] };
        }
        catch (Exception e) when (e is IOException or JsonException or CryptographicException or FormatException or ArgumentException)
        { throw new InvalidDataException(DiagnosticText.Get("SF0108") + e.Message, e); }
        finally { Directory.Delete(root, true); }
    }

    private (TemplateTrustInfo Trust, string EntryPoint) Verify(string path, string root)
    {
        SafePaths.RejectReparsePoints(path);
        if (new FileInfo(path).Length > MaximumBytes + 1024 * 1024) throw new InvalidDataException(DiagnosticText.Get("SF0109"));
        PackageVerifier.Extract(path, root, MaximumBytes + 1024 * 1024, MaximumFiles + 16);
        byte[] bytes = ReadBounded(Path.Combine(root, "manifest.json"), 256 * 1024);
        Manifest manifest = Parse<Manifest>(bytes);
        if (manifest.SchemaVersion != 1 || manifest.Product != "SandForge" || manifest.Files is null || manifest.Files.Count is 0 or > MaximumFiles)
            throw new InvalidDataException(DiagnosticText.Get("SF0110"));
        string entry = YamlPath(manifest.EntryPoint);
        var declared = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (Entry file in manifest.Files)
        {
            if (file is null) throw new InvalidDataException(DiagnosticText.Get("SF0111"));
            string name = "templates/" + YamlPath(file.Path);
            if (!declared.Add(name) || file.Size < 0 || file.Size > MaximumBytes - total)
                throw new InvalidDataException(DiagnosticText.Get("SF0112"));
            total += file.Size;
            string payload = Path.Combine(root, name);
            SafePaths.RequireInside(root, payload);
            if (!File.Exists(payload) || new FileInfo(payload).Length != file.Size ||
                !Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(payload))).Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(DiagnosticText.Get("SF0113"));
        }
        if (!manifest.Files.Any(x => x.Path == entry)) throw new InvalidDataException(DiagnosticText.Get("SF0114"));
        declared.Add("manifest.json");
        string signaturePath = Path.Combine(root, "signature.json");
        if (File.Exists(signaturePath)) declared.Add("signature.json");
        if (!declared.SetEquals(SafePaths.EnumerateFiles(root).Select(x => PackageVerifier.NormalizePath(Path.GetRelativePath(root, x)))))
            throw new InvalidDataException(DiagnosticText.Get("SF0115"));
        if (!File.Exists(signaturePath)) return (new(TemplateTrustStatus.Unsigned, null, DiagnosticText.Get("SF0116")), entry);
        Signature signature = Parse<Signature>(ReadBounded(signaturePath, 4096));
        if (signature.SchemaVersion != 1 || signature.Algorithm != Algorithm || signature.PublicKey is null || signature.SignatureValue is null) throw new InvalidDataException(DiagnosticText.Get("SF0117"));
        using var key = ECDsa.Create();
        byte[] publicKey = Convert.FromBase64String(signature.PublicKey);
        key.ImportSubjectPublicKeyInfo(publicKey, out int read);
        string fingerprint = TemplateTrustStore.Fingerprint(key);
        if (read != publicKey.Length || fingerprint != signature.Fingerprint ||
            !key.VerifyData(bytes, Convert.FromBase64String(signature.SignatureValue), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            throw new InvalidDataException(DiagnosticText.Get("SF0118"));
        TemplateTrustStatus status = trust.Status(fingerprint);
        return (new(status, fingerprint, DiagnosticText.Get("SF0119")), entry);
    }

    private static T Parse<T>(byte[] bytes)
    {
        using var doc = JsonDocument.Parse(bytes);
        PackageVerifier.RejectDuplicateProperties(doc.RootElement);
        return doc.RootElement.Deserialize<T>(TemplateTrustStore.Json) ?? throw new InvalidDataException(DiagnosticText.Get("SF0120"));
    }

    private static string YamlPath(string path)
    {
        string name = PackageVerifier.NormalizePath(path ?? "");
        if (!name.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase) && !name.EndsWith(".yml", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(DiagnosticText.Get("SF0121"));
        return name;
    }

    private static byte[] ReadBounded(string path, int limit)
    {
        if (!File.Exists(path) || new FileInfo(path).Length > limit) throw new InvalidDataException(DiagnosticText.Get("SF0122"));
        return File.ReadAllBytes(path);
    }

    private static string CreateStage() => Directory.CreateTempSubdirectory("sandforge-template-").FullName;

    private static void Write(ZipArchive archive, string name, byte[] data)
    {
        using Stream stream = archive.CreateEntry(name).Open();
        stream.Write(data);
    }
}
