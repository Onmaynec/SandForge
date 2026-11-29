using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SandForge.Core;

/// <summary>Validates the complete release payload, independently of the outer ZIP checksum.</summary>
public static class PackageVerifier
{
    public const long MaximumPackageBytes = 2L * 1024 * 1024 * 1024;
    public const int MaximumEntries = 20000;

    public static void Extract(string archivePath, string destination, long maximumBytes = MaximumPackageBytes, int maximumEntries = MaximumEntries)
    {
        SafePaths.RejectReparsePoints(destination);
        using ZipArchive archive = ZipFile.OpenRead(archivePath);
        if (archive.Entries.Count > maximumEntries) throw new InvalidDataException("Слишком много записей в пакете.");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            bool directory = entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\');
            string name = NormalizePath(directory ? entry.FullName.TrimEnd('/', '\\') : entry.FullName);
            if (!seen.Add(name)) throw new InvalidDataException("Дублирующийся путь в архиве.");
            int unixType = (entry.ExternalAttributes >> 16) & 0xF000;
            if (unixType == 0xA000 || (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Ссылки в архиве запрещены.");
            string target = Path.Combine(destination, name.Replace('/', Path.DirectorySeparatorChar));
            SafePaths.RequireInside(destination, target);
            if (directory)
            {
                if (entry.Length != 0) throw new InvalidDataException("Некорректная запись каталога.");
                Directory.CreateDirectory(target);
                continue;
            }
            if (entry.Length > maximumBytes - total) throw new InvalidDataException("Превышена квота распаковки.");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using Stream input = entry.Open();
            using FileStream output = new(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            long copied = 0;
            byte[] buffer = new byte[81920];
            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                if (read > entry.Length - copied || read > maximumBytes - total)
                    throw new InvalidDataException("Размер записи архива не совпадает с объявленным.");
                output.Write(buffer, 0, read);
                copied += read;
                total += read;
            }
            if (copied != entry.Length) throw new InvalidDataException("Размер распакованного файла не совпадает.");
        }
    }

    public static async Task VerifyAsync(string root, string version, CancellationToken token)
    {
        string path = Path.Combine(root, "manifest.json");
        SafePaths.RequireInside(root, path);
        if (!File.Exists(path) || new FileInfo(path).Length > 16 * 1024 * 1024)
            throw new InvalidDataException("Manifest пакета отсутствует или превышает лимит.");
        await using FileStream stream = File.OpenRead(path);
        // PowerShell 5/7 package scripts may produce a UTF-8 BOM.
        using var reader = new StreamReader(stream);
        string json = await reader.ReadToEndAsync(token);
        using JsonDocument document = JsonDocument.Parse(json);
        RejectDuplicateProperties(document.RootElement);
        Manifest manifest = JsonSerializer.Deserialize<Manifest>(json, new JsonSerializerOptions { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow })
            ?? throw new InvalidDataException("Пустой manifest.");
        if (manifest.SchemaVersion != 1 || manifest.Product != "SandForge" || manifest.Version != version ||
            manifest.RuntimeIdentifier != "win-x64" || !DateTimeOffset.TryParse(manifest.CreatedAt, out _) || manifest.Files is null ||
            manifest.Files.Count == 0 || manifest.Files.Count > MaximumEntries)
            throw new InvalidDataException("Manifest не соответствует версии, продукту или платформе.");
        var declared = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Entry entry in manifest.Files)
        {
            token.ThrowIfCancellationRequested();
            string name = NormalizePath(entry.Path ?? string.Empty);
            if (name.Equals("manifest.json", StringComparison.OrdinalIgnoreCase) || !declared.Add(name) ||
                entry.Size < 0 || entry.Sha256 is null || entry.Sha256.Length != 64 || entry.Sha256.Any(c => !Uri.IsHexDigit(c)) ||
                name.Equals("data", StringComparison.OrdinalIgnoreCase) || name.StartsWith("data/", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Некорректная запись manifest.");
            string file = Path.Combine(root, name.Replace('/', Path.DirectorySeparatorChar));
            SafePaths.RequireInside(root, file);
            if (!File.Exists(file) || new FileInfo(file).Length != entry.Size)
                throw new InvalidDataException("Размер или наличие файла не соответствует manifest.");
            await using FileStream payload = File.OpenRead(file);
            string actual = Convert.ToHexString(await SHA256.HashDataAsync(payload, token));
            if (!actual.Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("SHA-256 файла не соответствует manifest.");
        }
        var actualFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string file in SafePaths.EnumerateFiles(root))
        {
            string name = NormalizePath(Path.GetRelativePath(root, file));
            if (name.Equals("manifest.json", StringComparison.OrdinalIgnoreCase)) continue;
            if (!actualFiles.Add(name)) throw new InvalidDataException("Конфликт имён файлов в пакете.");
        }
        if (!declared.SetEquals(actualFiles) || !declared.Contains("sandforge.exe"))
            throw new InvalidDataException("Пакет содержит незаявленные файлы или не содержит sandforge.exe.");
    }

    internal static void RejectDuplicateProperties(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (JsonProperty property in value.EnumerateObject())
            {
                if (!seen.Add(property.Name)) throw new InvalidDataException("Дублирующееся поле manifest.");
                RejectDuplicateProperties(property.Value);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (JsonElement item in value.EnumerateArray()) RejectDuplicateProperties(item);
    }

    internal static string NormalizePath(string path)
    {
        string normalized = path.Replace('\\', '/');
        string[] parts = normalized.Split('/');
        if (parts.Any(p => p.Length == 0 || p is "." or ".." || p.EndsWith('.') || p.EndsWith(' ') ||
            p.Any(c => c < 32 || "<>:\"|?*".Contains(c)) ||
            ReservedDevice(p.Split('.')[0])))
            throw new InvalidDataException("Небезопасный путь в пакете.");
        return normalized;
    }

    private static bool ReservedDevice(string value)
    {
        string upper = value.ToUpperInvariant();
        return upper is "CON" or "PRN" or "AUX" or "NUL" ||
            (upper.Length == 4 && (upper.StartsWith("COM", StringComparison.Ordinal) || upper.StartsWith("LPT", StringComparison.Ordinal)) && "123456789¹²³".Contains(upper[3]));
    }

    private sealed record Manifest(
        [property: JsonPropertyName("schemaVersion")] int SchemaVersion,
        [property: JsonPropertyName("product")] string? Product,
        [property: JsonPropertyName("version")] string? Version,
        [property: JsonPropertyName("runtimeIdentifier")] string? RuntimeIdentifier,
        [property: JsonPropertyName("createdAt")] string? CreatedAt,
        [property: JsonPropertyName("files")] List<Entry>? Files);
    private sealed record Entry(
        [property: JsonPropertyName("path")] string? Path,
        [property: JsonPropertyName("size"), JsonRequired] long Size,
        [property: JsonPropertyName("sha256")] string? Sha256);
}
