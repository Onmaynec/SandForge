using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace SandForge.Core;

public sealed record ReleaseMetadata(
    [property: JsonRequired] int SchemaVersion,
    string Product, string Repository, string Version, string Commit, string RuntimeIdentifier,
    string Artifact, [property: JsonRequired] long Size, string Sha256);

public interface IReleaseAttestationVerifier
{
    Task VerifyAsync(string metadataPath, string bundlePath, string commit, CancellationToken token);
}

/// <summary>Checks the keyless Sigstore attestation using the official installed GitHub CLI.</summary>
public sealed class GitHubReleaseAttestationVerifier : IReleaseAttestationVerifier
{
    public const string Repository = "Onmaynec/SandForge";
    public const string RepositoryId = "1319128332";
    public const string SignerWorkflow = Repository + "/.github/workflows/release.yml";

    public async Task VerifyAsync(string metadataPath, string bundlePath, string commit, CancellationToken token)
    {
        string executable = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "GitHub CLI", "gh.exe");
        if (!OperatingSystem.IsWindows() || !Path.IsPathFullyQualified(executable) || !File.Exists(executable))
            throw new InvalidDataException("Для проверки подписи установите официальный GitHub CLI в Program Files/GitHub CLI и выполните gh auth login.");
        SafePaths.RejectReparsePoints(executable);
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(executable)!
        };
        start.Environment["GH_PROMPT_DISABLED"] = "1";
        start.Environment["GH_HOST"] = "github.com";
        foreach (string argument in new[] { "attestation", "verify", Path.GetFullPath(metadataPath),
            "--bundle", Path.GetFullPath(bundlePath), "--repo", Repository,
            "--signer-workflow", SignerWorkflow, "--source-ref", "refs/heads/main",
            "--source-digest", commit, "--deny-self-hosted-runners", "--format", "json",
            "--jq", ".[].verificationResult.signature.certificate.sourceRepositoryIdentifier" })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidDataException("Не удалось запустить проверку attestation.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        try
        {
            Task<string> stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            Task<string> stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            string[] ids = (await stdout).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            _ = await stderr;
            if (process.ExitCode != 0 || ids.Length == 0 || ids.Any(id => id != RepositoryId))
                throw new InvalidDataException("Не подтверждена GitHub attestation официального release workflow. Проверьте GitHub CLI, авторизацию и bundle.");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new InvalidDataException("Истекло время проверки подписи релиза."); }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
    }
}

public sealed class ReleaseVerifier(IReleaseAttestationVerifier? attestation = null)
{
    public const int MaximumMetadataBytes = 64 * 1024;
    public const int MaximumBundleBytes = 4 * 1024 * 1024;
    private readonly IReleaseAttestationVerifier _attestation = attestation ?? new GitHubReleaseAttestationVerifier();

    public static bool IsVersion(string? value) => value is not null && Regex.IsMatch(value,
        @"\A(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?\z") && value.Length <= 100;

    public async Task<ReleaseMetadata> VerifyAsync(string package, string metadataPath, string bundlePath,
        string? expectedVersion, CancellationToken token)
    {
        foreach (string path in new[] { package, metadataPath, bundlePath }) SafePaths.RejectReparsePoints(path);
        if (new FileInfo(metadataPath).Length is <= 0 or > MaximumMetadataBytes ||
            new FileInfo(bundlePath).Length is <= 0 or > MaximumBundleBytes)
            throw new InvalidDataException("Недопустимый размер release metadata или attestation bundle.");
        // Keep metadata and bundle in a private snapshot during attestation verification.
        string stage = Directory.CreateTempSubdirectory("sandforge-release-").FullName;
        try
        {
            byte[] bytes = await File.ReadAllBytesAsync(metadataPath, token);
            if (bytes.Length > MaximumMetadataBytes) throw new InvalidDataException("Release metadata слишком велика.");
            using var document = JsonDocument.Parse(bytes);
            PackageVerifier.RejectDuplicateProperties(document.RootElement);
            var metadata = document.RootElement.Deserialize<ReleaseMetadata>(TemplateTrustStore.Json)
                ?? throw new InvalidDataException("Отсутствует release metadata.");
            if (metadata.SchemaVersion != 1 || metadata.Product != "SandForge" ||
                metadata.Repository != GitHubReleaseAttestationVerifier.Repository || !IsVersion(metadata.Version) ||
                (expectedVersion is not null && metadata.Version != expectedVersion) ||
                metadata.Commit is null || metadata.Commit.Length != 40 || metadata.Commit.Any(c => !Uri.IsHexDigit(c)) ||
                metadata.RuntimeIdentifier != "win-x64" || metadata.Artifact != $"SandForge-{metadata.Version}-win-x64.zip" ||
                metadata.Size is <= 0 or > PackageVerifier.MaximumPackageBytes ||
                metadata.Sha256 is null || metadata.Sha256.Length != 64 || metadata.Sha256.Any(c => !Uri.IsHexDigit(c)))
                throw new InvalidDataException("Некорректная release metadata.");
            string stagedMetadata = Path.Combine(stage, "release.json");
            string stagedBundle = Path.Combine(stage, "bundle.jsonl");
            await File.WriteAllBytesAsync(stagedMetadata, bytes, token);
            byte[] bundle = await File.ReadAllBytesAsync(bundlePath, token);
            if (bundle.Length > MaximumBundleBytes) throw new InvalidDataException("Attestation bundle слишком велик.");
            await File.WriteAllBytesAsync(stagedBundle, bundle, token);
            await _attestation.VerifyAsync(stagedMetadata, stagedBundle, metadata.Commit, token);
            await using var stream = File.OpenRead(package);
            if (stream.Length != metadata.Size || !Convert.ToHexString(await SHA256.HashDataAsync(stream, token)).Equals(metadata.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Архив не соответствует подписанной release metadata.");
            return metadata;
        }
        finally { Directory.Delete(stage, true); }
    }
}
