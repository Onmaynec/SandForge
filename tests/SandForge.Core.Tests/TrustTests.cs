using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using SandForge.Core;
using SandForge.Domain;
using Xunit;

namespace SandForge.Core.Tests;

public sealed class TrustTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sandforge-trust-test-").FullName;
    private const string Password = "test-only-password";
    private string Input => Path.Combine(_root, "input");
    private string Private => Path.Combine(_root, "private.pem");
    private string Public => Path.Combine(_root, "public.pem");
    private string Package => Path.Combine(_root, "test.sftemplate");
    private TemplateTrustStore Store => new(_root);

    private void CreateTemplates()
    {
        Directory.CreateDirectory(Input);
        File.WriteAllText(Path.Combine(Input, "base.yaml"), "schemaVersion: 2\nmetadata:\n  name: base\n  displayName: Base\n");
        File.WriteAllText(Path.Combine(Input, "main.yaml"), "schemaVersion: 2\nextends: base.yaml\nmetadata:\n  name: test\n  displayName: Test\n");
    }

    [Fact]
    public async Task SignedPackageRequiresExplicitTrustAndRevocationPersists()
    {
        CreateTemplates();
        string fingerprint = TemplateTrustStore.GenerateKeyPair(Private, Public, Password);
        Assert.Contains("ENCRYPTED PRIVATE KEY", File.ReadAllText(Private));
        Assert.Equal(fingerprint, TemplateTrustStore.Fingerprint(Public));
        var packages = new TemplatePackageService(Store);
        packages.Pack(Input, "main.yaml", Package, Private, Password);
        Assert.Equal(TemplateTrustStatus.Untrusted, packages.Inspect(Package).Status);
        var engine = new TemplateEngine(packages);
        await Assert.ThrowsAsync<InvalidDataException>(() => engine.LoadAsync(Package, CancellationToken.None));
        Assert.Throws<InvalidDataException>(() => Store.Add(Public, new string('0', 64)));
        Store.Add(Public, fingerprint);
        Assert.Equal(TemplateTrustStatus.Trusted, packages.Inspect(Package).Status);
        TemplateDefinition template = await engine.LoadAsync(Package, CancellationToken.None);
        Assert.Equal("test", template.Metadata.Name);
        Assert.Equal(fingerprint, template.Trust?.Fingerprint);
        Store.Revoke(fingerprint);
        Assert.Equal(TemplateTrustStatus.Revoked, packages.Inspect(Package).Status);
        await Assert.ThrowsAsync<InvalidDataException>(() => engine.LoadAsync(Package, CancellationToken.None));
        Assert.Throws<InvalidDataException>(() => Store.Add(Public, fingerprint));
    }

    [Fact]
    public async Task UnsignedCanBeInspectedButCannotBeLoaded()
    {
        CreateTemplates();
        var packages = new TemplatePackageService(Store);
        packages.Pack(Input, "main.yaml", Package);
        TemplateTrustInfo result = packages.Inspect(Package);
        Assert.Equal(TemplateTrustStatus.Unsigned, result.Status);
        Assert.Contains("main.yaml", result.Message);
        await Assert.ThrowsAsync<InvalidDataException>(() => new TemplateEngine(packages).LoadAsync(Package, CancellationToken.None));
    }

    [Theory]
    [InlineData("templates/base.yaml")]
    [InlineData("signature.json")]
    [InlineData("manifest.json")]
    public async Task ModifiedPackageIsBlocked(string entry)
    {
        CreateTemplates();
        string fingerprint = TemplateTrustStore.GenerateKeyPair(Private, Public, Password);
        Store.Add(Public, fingerprint);
        var packages = new TemplatePackageService(Store);
        packages.Pack(Input, "main.yaml", Package, Private, Password);
        using (ZipArchive zip = ZipFile.Open(Package, ZipArchiveMode.Update))
        {
            zip.GetEntry(entry)!.Delete();
            using StreamWriter writer = new(zip.CreateEntry(entry).Open());
            writer.Write("{}");
        }
        Assert.Equal(TemplateTrustStatus.Modified, packages.Inspect(Package).Status);
        await Assert.ThrowsAsync<InvalidDataException>(() => new TemplateEngine(packages).LoadAsync(Package, CancellationToken.None));
    }

    [Fact]
    public void ExtraPayloadIsBlocked()
    {
        CreateTemplates();
        var packages = new TemplatePackageService(Store);
        packages.Pack(Input, "main.yaml", Package);
        using (ZipArchive zip = ZipFile.Open(Package, ZipArchiveMode.Update)) zip.CreateEntry("extra.exe");
        Assert.Equal(TemplateTrustStatus.Modified, packages.Inspect(Package).Status);
    }

    [Fact]
    public async Task ReleaseVerificationRequiresAttestationAndBindsBytesAndVersion()
    {
        string zip = Path.Combine(_root, "test.zip");
        string metadata = Path.Combine(_root, "release.json");
        string bundle = Path.Combine(_root, "bundle.jsonl");
        byte[] payload = [1, 2, 3];
        File.WriteAllBytes(zip, payload);
        File.WriteAllText(bundle, "{}");
        var document = new ReleaseMetadata(1, "SandForge", GitHubReleaseAttestationVerifier.Repository, "0.6.0",
            new string('a', 40), "win-x64", "SandForge-0.6.0-win-x64.zip", payload.Length, Convert.ToHexString(SHA256.HashData(payload)));
        File.WriteAllText(metadata, JsonSerializer.Serialize(document, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        var attestation = new FakeAttestation();
        var verifier = new ReleaseVerifier(attestation);
        Assert.Equal(document, await verifier.VerifyAsync(zip, metadata, bundle, "0.6.0", CancellationToken.None));
        Assert.Equal(document.Commit, attestation.Commit);
        await Assert.ThrowsAsync<InvalidDataException>(() => verifier.VerifyAsync(zip, metadata, bundle, "0.7.0", CancellationToken.None));
        File.WriteAllBytes(zip, [1, 2, 4]);
        await Assert.ThrowsAsync<InvalidDataException>(() => verifier.VerifyAsync(zip, metadata, bundle, "0.6.0", CancellationToken.None));
        File.WriteAllBytes(zip, payload);
        attestation.Reject = true;
        await Assert.ThrowsAsync<InvalidDataException>(() => verifier.VerifyAsync(zip, metadata, bundle, "0.6.0", CancellationToken.None));
    }

    private sealed class FakeAttestation : IReleaseAttestationVerifier
    {
        public bool Reject { get; set; }
        public string? Commit { get; private set; }
        public Task VerifyAsync(string metadataPath, string bundlePath, string commit, CancellationToken token)
        {
            Commit = commit;
            if (Reject) throw new InvalidDataException("Attestation rejected");
            return Task.CompletedTask;
        }
    }

    public void Dispose() => Directory.Delete(_root, true);
}
