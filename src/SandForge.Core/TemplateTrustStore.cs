using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using SandForge.Domain;

namespace SandForge.Core;

public sealed record TrustedTemplateKey([property: JsonRequired] string Fingerprint, [property: JsonRequired] TemplateTrustStatus Status);

/// <summary>Local, explicit trust decisions. Revocation is permanent for a fingerprint.</summary>
public sealed class TemplateTrustStore
{
    private readonly string _root;
    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, false) }
    };

    public TemplateTrustStore(string dataDirectory) => _root = Path.Combine(Path.GetFullPath(dataDirectory), "trust");

    public static string Fingerprint(ECDsa key)
    {
        if (key.ExportParameters(false).Curve.Oid.Value != "1.2.840.10045.3.1.7")
            throw new InvalidDataException("Поддерживаются только ключи ECDSA P-256.");
        return Convert.ToHexString(SHA256.HashData(key.ExportSubjectPublicKeyInfo()));
    }

    public static string Fingerprint(string publicKeyPath)
    {
        using var key = ECDsa.Create();
        key.ImportFromPem(File.ReadAllText(publicKeyPath));
        return Fingerprint(key);
    }

    public static string GenerateKeyPair(string privatePath, string publicPath, string password)
    {
        if (password.Length < 12) throw new InvalidDataException("Пароль ключа должен содержать минимум 12 символов.");
        SafePaths.RejectReparsePoints(privatePath);
        SafePaths.RejectReparsePoints(publicPath);
        if (File.Exists(privatePath) || File.Exists(publicPath)) throw new IOException("Файл ключа уже существует.");
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string encrypted = key.ExportEncryptedPkcs8PrivateKeyPem(password,
            new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 600000));
        using (var file = new StreamWriter(new FileStream(privatePath, FileMode.CreateNew, FileAccess.Write, FileShare.None)))
            file.Write(encrypted);
        using (var file = new StreamWriter(new FileStream(publicPath, FileMode.CreateNew, FileAccess.Write, FileShare.None)))
            file.Write(key.ExportSubjectPublicKeyInfoPem());
        return Fingerprint(key);
    }

    public IReadOnlyList<TrustedTemplateKey> List()
    {
        using var lease = Acquire();
        return Read();
    }

    public TemplateTrustStatus Status(string fingerprint)
    {
        string value = Normalize(fingerprint);
        return List().FirstOrDefault(x => x.Fingerprint == value)?.Status ?? TemplateTrustStatus.Untrusted;
    }

    public void Add(string publicKeyPath, string expectedFingerprint)
    {
        string fingerprint = Fingerprint(publicKeyPath);
        if (fingerprint != Normalize(expectedFingerprint)) throw new InvalidDataException("Отпечаток публичного ключа не совпадает.");
        Change(fingerprint, TemplateTrustStatus.Trusted);
    }

    public void Revoke(string fingerprint) => Change(Normalize(fingerprint), TemplateTrustStatus.Revoked);

    private void Change(string fingerprint, TemplateTrustStatus status)
    {
        using var lease = Acquire();
        List<TrustedTemplateKey> keys = Read();
        if (status == TemplateTrustStatus.Trusted && keys.Any(x => x.Fingerprint == fingerprint && x.Status == TemplateTrustStatus.Revoked))
            throw new InvalidDataException("Отозванный ключ не может стать доверенным. Создайте новый ключ.");
        keys.RemoveAll(x => x.Fingerprint == fingerprint);
        keys.Add(new(fingerprint, status));
        string path = Path.Combine(_root, "keys.json");
        string temporary = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var file = new StreamWriter(new FileStream(temporary, FileMode.CreateNew)))
                file.Write(JsonSerializer.Serialize(keys.OrderBy(x => x.Fingerprint), Json));
            File.Move(temporary, path, true);
        }
        finally { File.Delete(temporary); }
    }

    private FileStream Acquire()
    {
        SafePaths.RejectReparsePoints(_root);
        Directory.CreateDirectory(_root);
        string path = Path.Combine(_root, "keys.lock");
        SafePaths.RejectReparsePoints(path);
        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    private List<TrustedTemplateKey> Read()
    {
        string path = Path.Combine(_root, "keys.json");
        SafePaths.RejectReparsePoints(path);
        if (!File.Exists(path)) return [];
        if (new FileInfo(path).Length > 1024 * 1024) throw new InvalidDataException("Хранилище ключей слишком большое.");
        using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
        PackageVerifier.RejectDuplicateProperties(doc.RootElement);
        var keys = doc.RootElement.Deserialize<List<TrustedTemplateKey>>(Json) ?? throw new InvalidDataException("Повреждено хранилище ключей.");
        if (keys.Any(x => x is null || x.Fingerprint != Normalize(x.Fingerprint) || x.Status is not (TemplateTrustStatus.Trusted or TemplateTrustStatus.Revoked)) ||
            keys.Select(x => x.Fingerprint).Distinct().Count() != keys.Count)
            throw new InvalidDataException("Повреждено хранилище ключей.");
        return keys;
    }

    internal static string Normalize(string value)
    {
        if (value is null || value.Length != 64 || value.Any(c => !Uri.IsHexDigit(c))) throw new InvalidDataException("Отпечаток должен содержать 64 hex-символа.");
        return value.ToUpperInvariant();
    }
}
