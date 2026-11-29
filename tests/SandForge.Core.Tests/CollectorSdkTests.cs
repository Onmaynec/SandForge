using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using SandForge.Core;
using SandForge.Domain;
using SandForge.Sandbox;
using Xunit;

namespace SandForge.Core.Tests;

public sealed class CollectorSdkTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sandforge-sdk-test-").FullName;
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static CollectorManifest Manifest() => new()
    {
        SchemaVersion = 1, Product = "SandForge", Kind = "collector", Id = "sdk-system", Name = "System",
        Version = "1.0.0", Phase = "both", Capabilities = ["guest.system.read"], TimeoutSeconds = 30,
        MaximumItems = 10, MaximumBytes = 1024, Steps = [new() { Id = "os", Type = "system-info" }]
    };

    private string WriteManifest(CollectorManifest manifest)
    {
        string file = Path.Combine(_root, "collector-manifest.json");
        File.WriteAllBytes(file, JsonSerializer.SerializeToUtf8Bytes(manifest, Json));
        return file;
    }

    [Fact]
    public void UnsignedAndExtraArchiveEntriesCannotBeInstalled()
    {
        var packages = new CollectorPackageService(_root);
        string file = Path.Combine(_root, "test.sfcollector");
        packages.Pack(WriteManifest(Manifest()), file);
        Assert.Equal(TemplateTrustStatus.Unsigned, packages.Inspect(file).Status);
        Assert.Throws<InvalidDataException>(() => packages.Install(file));
        using (var archive = ZipFile.Open(file, ZipArchiveMode.Update)) archive.CreateEntry("run.ps1");
        Assert.Throws<InvalidDataException>(() => packages.Inspect(file));
    }

    [Fact]
    public async Task SignedPackageIsExplicitlyTrustedResolvedAndRevoked()
    {
        string privateKey = Path.Combine(_root, "private.pem");
        string publicKey = Path.Combine(_root, "public.pem");
        const string password = "test-only-password";
        string fingerprint = TemplateTrustStore.GenerateKeyPair(privateKey, publicKey, password);
        var packages = new CollectorPackageService(_root);
        var trust = new TemplateTrustStore(_root);
        string file = Path.Combine(_root, "signed.sfcollector");
        packages.Pack(WriteManifest(Manifest()), file, privateKey, password);
        Assert.Equal(TemplateTrustStatus.Untrusted, packages.Inspect(file).Status);
        Assert.Throws<InvalidDataException>(() => packages.Install(file));
        trust.Add(publicKey, fingerprint);
        Assert.Equal(TemplateTrustStatus.Trusted, packages.Install(file).Status);
        Assert.Equal("sdk-system", Assert.Single(packages.List()).Manifest.Id);
        Assert.Equal(fingerprint, Assert.Single(packages.Resolve(["sdk-system"])).Fingerprint);
        string yaml = Path.Combine(_root, "sandforge.yaml");
        File.WriteAllText(yaml, "schemaVersion: 2\nmetadata:\n  name: sdk-test\nartifacts:\n  collectors: [sdk-system]\n");
        string target = Path.Combine(_root, "sample.ps1");
        File.WriteAllText(target, "Write-Output 'sample'");
        TemplateDefinition template = await new TemplateEngine().LoadAsync(yaml, CancellationToken.None);
        var planner = new SessionPlanner(new SecurityPolicyEngine(), _root);
        SessionPlan plan = await planner.CreateAsync(template, target, CancellationToken.None);
        var extension = Assert.Single(plan.CollectorExtensions);
        Assert.Equal("sdk-system", extension.Manifest.Id);
        Assert.Equal(fingerprint, extension.Fingerprint);
        Assert.Throws<InvalidDataException>(() => packages.Resolve(["unrecognized"]));
        Assert.Throws<InvalidDataException>(() => packages.Resolve(["sdk-not-installed"]));
        // The generated guest plan contains only public data, not the key or local paths.
        var workspace = await new WorkspaceManager().PrepareAsync(plan, _root, CancellationToken.None);
        await new SandboxConfigurationGenerator().GenerateAsync(plan, workspace, CancellationToken.None);
        string guestPlan = File.ReadAllText(Path.Combine(workspace.Bootstrap, "collector-plan.json"));
        Assert.DoesNotContain(privateKey, guestPlan);
        Assert.DoesNotContain(password, guestPlan);
        Assert.DoesNotContain(fingerprint, guestPlan);
        Assert.Contains(extension.ManifestSha256, guestPlan);
        trust.Revoke(fingerprint);
        Assert.Throws<InvalidDataException>(() => packages.Resolve(["sdk-system"]));
        Assert.Throws<InvalidDataException>(() => packages.Install(file));
        using (var zip = ZipFile.Open(file, ZipArchiveMode.Update))
        {
            zip.GetEntry("manifest.json")!.Delete();
            using var stream = zip.CreateEntry("manifest.json").Open();
            stream.Write(JsonSerializer.SerializeToUtf8Bytes(Manifest() with { Name = "tampered" }, Json));
        }
        Assert.Throws<InvalidDataException>(() => packages.Inspect(file));
        packages.Remove("sdk-system");
        Assert.Empty(packages.List());
    }

    [Theory]
    [InlineData("unknown-step")]
    [InlineData("excess-permission")]
    [InlineData("duplicate-step")]
    [InlineData("path-id")]
    [InlineData("timeout")]
    [InlineData("size")]
    [InlineData("count")]
    public void InvalidManifestIsRejected(string problem)
    {
        CollectorManifest m = Manifest();
        m = problem switch
        {
            "unknown-step" => m with { Steps = [new() { Id = "os", Type = "execute" }] },
            "excess-permission" => m with { Capabilities = ["guest.system.read", "guest.services.read"] },
            "duplicate-step" => m with { Steps = [m.Steps[0], m.Steps[0]] },
            "path-id" => m with { Id = "sdk-../outside" },
            "timeout" => m with { TimeoutSeconds = 31 },
            "size" => m with { MaximumBytes = 1024 * 1024 + 1 },
            "count" => m with { MaximumItems = 0 },
            _ => m
        };
        Assert.Throws<InvalidDataException>(() => CollectorContracts.Validate(m));
    }

    private (SessionWorkspace Workspace, CollectorExtensionPlan Plan) Fixture()
    {
        var workspace = SessionWorkspace.FromRoot(Path.Combine(_root, "workspace"));
        Directory.CreateDirectory(workspace.Metadata);
        var manifest = Manifest() with { Phase = "after" };
        var extension = new CollectorExtensionPlan(manifest, new string('A', 64), new string('B', 64));
        File.WriteAllText(Path.Combine(workspace.Metadata, "plan.json"), JsonSerializer.Serialize(new { CollectorExtensions = new[] { extension } }));
        return (workspace, extension);
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("partial")]
    [InlineData("hash")]
    [InlineData("path")]
    [InlineData("size")]
    [InlineData("count")]
    [InlineData("phase")]
    [InlineData("extra")]
    [InlineData("shape")]
    [InlineData("missing")]
    [InlineData("global-quota")]
    public async Task ImportEnforcesPrivatePlanAndResultContract(string problem)
    {
        var (workspace, extension) = Fixture();
        var manifest = extension.Manifest;
        string source = Path.Combine(workspace.Output, ".sandforge", "sdk", manifest.Id, "after");
        Directory.CreateDirectory(source);
        byte[] payload = System.Text.Encoding.UTF8.GetBytes(problem == "shape" ?
            """[{"stepId":"os","version":"10","build":"22000","architecture":"x64","env":"secret"}]""" :
            """[{"stepId":"os","version":"10","build":"22000","architecture":"x64"}]""");
        var result = new CollectorResultManifest
        {
            SchemaVersion = 1, CollectorId = manifest.Id, CollectorVersion = manifest.Version,
            ManifestSha256 = extension.ManifestSha256, Phase = problem == "phase" ? "before" : "after",
            Status = problem == "partial" ? "partial" : "completed", ErrorCode = problem == "partial" ? "TIMEOUT" : null,
            ItemCount = problem == "count" ? 2 : 1,
            Files = [new() { Path = problem == "path" ? "../items.json" : "items.json",
                Size = payload.Length + (problem == "size" ? 1 : 0), Sha256 = problem == "hash" ? new string('0', 64) : CollectorContracts.Hash(payload) }]
        };
        File.WriteAllBytes(Path.Combine(source, "items.json"), payload);
        if (problem != "missing") File.WriteAllBytes(Path.Combine(source, "result.json"), JsonSerializer.SerializeToUtf8Bytes(result, Json));
        if (problem == "extra") File.WriteAllText(Path.Combine(source, "extra.txt"), "no");
        // Undeclared collector data must not leak into generic user-output/collector imports.
        string fake = Path.Combine(workspace.Output, ".sandforge", "collectors", "sdk", "fake.json");
        Directory.CreateDirectory(Path.GetDirectoryName(fake)!);
        File.WriteAllText(fake, "[]");
        var imported = await new ArtifactManager(problem == "global-quota" ? 10 : 1024 * 1024).ImportAsync(workspace, CancellationToken.None);
        var collector = Assert.Single(imported.Collectors);
        Assert.Equal("sdk-system:after", collector.Id);
        if (problem is "valid" or "partial")
        {
            Assert.Equal(2, imported.Artifacts.Count);
            Assert.Equal(1, collector.ItemCount);
            Assert.Equal(problem == "partial", collector.Error is not null);
            Assert.Equal(payload, File.ReadAllBytes(Path.Combine(workspace.Artifacts, collector.RelativePath)));
        }
        else
        {
            Assert.NotNull(collector.Error);
            Assert.Empty(imported.Artifacts);
        }
        Assert.Equal(problem == "global-quota", imported.IsTruncated);
    }

    [Fact]
    public async Task GeneratedWorkerRunsOnlyFixedReadOnlyProviderAndProducesImportableResult()
    {
        if (!OperatingSystem.IsWindows()) return;
        var (workspace, extension) = Fixture();
        Directory.CreateDirectory(workspace.Bootstrap);
        Directory.CreateDirectory(workspace.Config);
        string target = Path.Combine(_root, "sample.exe");
        File.WriteAllText(target, "fixture");
        var plan = await new SessionPlanner(new SecurityPolicyEngine(), _root)
            .CreateAsync(new TemplateDefinition { Metadata = new("sdk-test", "SDK test", "") }, target, CancellationToken.None);
        plan = plan with { ArtifactCollectors = [extension.Manifest.Id], CollectorExtensions = [extension] };
        Directory.CreateDirectory(workspace.Input);
        File.Copy(target, Path.Combine(workspace.Input, plan.TargetFileName));
        await new SandboxConfigurationGenerator().GenerateAsync(plan, workspace, CancellationToken.None);
        var start = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
        start.Environment["SF_TEST_BOOTSTRAP"] = workspace.Bootstrap;
        start.Environment["SF_TEST_OUTPUT"] = workspace.Output;
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-NonInteractive");
        start.ArgumentList.Add("-ExecutionPolicy");
        start.ArgumentList.Add("Bypass");
        start.ArgumentList.Add("-Command");
        // Never execute sandbox bootstrap/shutdown or arbitrary package code. Run a fixed safe
        // system-info query in the ephemeral Windows CI environment.
        start.ArgumentList.Add("$ErrorActionPreference='Stop'; foreach($name in @('bootstrap.ps1','collector-worker.ps1')){$tokens=$null;$errors=$null;[System.Management.Automation.Language.Parser]::ParseFile((Join-Path $env:SF_TEST_BOOTSTRAP $name),[ref]$tokens,[ref]$errors)|Out-Null;if($errors.Count){$errors|Out-String|Write-Error;exit 1}}; . (Join-Path $env:SF_TEST_BOOTSTRAP 'collector-worker.ps1'); $extensions=@(ConvertFrom-Json ([IO.File]::ReadAllText((Join-Path $env:SF_TEST_BOOTSTRAP 'collector-plan.json')))); Invoke-SdkCollectorPhase 'after' $env:SF_TEST_OUTPUT $extensions");
        using var process = Process.Start(start)!;
        var errorTask = process.StandardError.ReadToEndAsync();
        var outputTask = process.StandardOutput.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) { process.Kill(true); throw; }
        string error = await errorTask;
        _ = await outputTask;
        Assert.True(process.ExitCode == 0, error);
        var imported = await new ArtifactManager().ImportAsync(workspace, CancellationToken.None);
        var collector = Assert.Single(imported.Collectors);
        Assert.Null(collector.Error);
        Assert.Equal(1, collector.ItemCount);
        Assert.Equal(2, imported.Artifacts.Count);
    }

    public void Dispose() => Directory.Delete(_root, true);
}
