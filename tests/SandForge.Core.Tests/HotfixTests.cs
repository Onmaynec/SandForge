using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using SandForge.Core;
using SandForge.Domain;
using Xunit;

namespace SandForge.Core.Tests;

public sealed class HotfixTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sandforge-hotfix", Guid.NewGuid().ToString("N"));
    private static CancellationToken Token => CancellationToken.None;

    public HotfixTests() => Directory.CreateDirectory(_root);

    [Fact]
    public async Task MutatedInputCannotBeCopiedAfterPlanApproval()
    {
        string target = Path.Combine(_root, "test.exe");
        await File.WriteAllTextAsync(target, "approved");
        SessionPlan plan = await new SessionPlanner(new SecurityPolicyEngine(), _root).CreateAsync(
            new TemplateDefinition { Metadata = new("test", "test", "") }, target, Token);
        await File.WriteAllTextAsync(target, "changed");
        await Assert.ThrowsAsync<InvalidDataException>(() => new WorkspaceManager().PrepareAsync(plan, _root, Token));
    }

    [Fact]
    public async Task UnapprovedRiskDoesNotPrepareOrLaunch()
    {
        string target = Path.Combine(_root, "test.exe");
        await File.WriteAllTextAsync(target, "approved");
        var planner = new SessionPlanner(new SecurityPolicyEngine(), _root);
        SessionPlan plan = await planner.CreateAsync(new TemplateDefinition
        {
            Metadata = new("test", "test", ""), Sandbox = new() { Network = NetworkPolicy.Enabled }
        }, target, Token);
        var backend = new FakeBackend();
        var coordinator = new SessionCoordinator(new TemplateEngine(), planner, new WorkspaceManager(), new FakeGenerator(),
            backend, new ArtifactManager(), new SessionStore(_root), _root);
        Assert.True(plan.Security.RequiresConfirmation);
        await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.RunAsync(plan, false, null, Token));
        Assert.False(backend.Launched);
        Assert.False(Directory.Exists(Path.Combine(_root, "sessions")));
    }

    [Fact]
    public async Task TimeoutRequestsStopAndRetainsWorkspace()
    {
        string target = Path.Combine(_root, "test.exe");
        await File.WriteAllTextAsync(target, "approved");
        var planner = new SessionPlanner(new SecurityPolicyEngine(), _root);
        SessionPlan plan = await planner.CreateAsync(new TemplateDefinition
        {
            Metadata = new("test", "test", ""), Session = new() { Timeout = TimeSpan.FromMilliseconds(1) }
        }, target, Token);
        var backend = new FakeBackend();
        var store = new SessionStore(_root);
        var coordinator = new SessionCoordinator(new TemplateEngine(), planner, new WorkspaceManager(), new FakeGenerator(),
            backend, new ArtifactManager(), store, _root);
        SessionRunResult result = await coordinator.RunAsync(plan, false, null, Token);
        Assert.True(backend.Launched);
        Assert.True(backend.Stopped);
        Assert.Equal(SessionStatus.TimedOut, result.Session.Status);
        Assert.Equal(CleanupState.Kept, result.Session.Cleanup);
        Assert.Equal(SessionStatus.TimedOut, (await store.FindAsync(plan.SessionId, Token))!.Status);
        Assert.Empty((await new CleanupService(store).CleanupAsync(TimeSpan.Zero, false, true, Token)).Candidates);
    }

    [Fact]
    public async Task ProtectedMountOverlapIsBlocked()
    {
        var template = new TemplateDefinition
        {
            Metadata = new("test", "test", ""),
            Mounts = [new(_root, @"C:\Sandbox\Output\sub", MountMode.ReadOnly)]
        };
        SecurityEvaluationResult result = await new SecurityPolicyEngine().EvaluateAsync(template, "test.exe", Token);
        Assert.Contains(result.Findings, f => f.Code == "OVERLAPPING_GUEST_MOUNT" && f.BlocksLaunch);
    }

    [Fact]
    public async Task ArtifactTotalQuotaMarksPartial()
    {
        SessionWorkspace workspace = SessionWorkspace.FromRoot(Path.Combine(_root, "workspace"));
        Directory.CreateDirectory(workspace.Output);
        await File.WriteAllBytesAsync(Path.Combine(workspace.Output, "a.bin"), new byte[8]);
        await File.WriteAllBytesAsync(Path.Combine(workspace.Output, "b.bin"), new byte[8]);
        ArtifactImportResult result = await new ArtifactManager(10).ImportAsync(workspace, Token);
        Assert.Single(result.Artifacts);
        Assert.True(result.IsTruncated);
        Assert.Equal(8L, result.Artifacts.Sum(a => a.Size));
    }

    [Fact]
    public async Task RecoveryPreservesCollectorFailure()
    {
        string directory = Path.Combine(_root, "sessions", "recovery");
        SessionWorkspace workspace = SessionWorkspace.FromRoot(directory);
        string collector = Path.Combine(workspace.Output, ".sandforge", "collectors");
        Directory.CreateDirectory(collector);
        await File.WriteAllTextAsync(Path.Combine(collector, "services.json"), "{\"items\":[],\"error\":\"failed\"}");
        await File.WriteAllTextAsync(Path.Combine(workspace.Output, ".sandforge", "completed.json"), "{\"schemaVersion\":1,\"sessionId\":\"recovery\",\"targetExitCode\":0}");
        var store = new SessionStore(_root);
        await store.SaveAsync(new SandboxSession
        {
            Id = "recovery", TemplateId = "test", WorkspacePath = directory, ConfigurationPath = "test.wsb",
            CreatedAt = DateTimeOffset.UtcNow, Risk = RiskLevel.Low, Status = SessionStatus.Collecting, TargetFileHash = new string('A', 64)
        }, Token);
        RecoveryResult recovered = await new SessionRecoveryService(store, new ArtifactManager()).RecoverAsync(Token);
        Assert.Equal(1, recovered.Recovered);
        Assert.Equal(SessionStatus.Partial, (await store.FindAsync("recovery", Token))!.Status);
    }

    [Fact]
    public async Task CleanupCannotDeleteLockedOrActiveSession()
    {
        string directory = Path.Combine(_root, "sessions", "locked");
        Directory.CreateDirectory(directory);
        var store = new SessionStore(_root);
        var session = new SandboxSession
        {
            Id = "locked", TemplateId = "test", WorkspacePath = directory, ConfigurationPath = "test.wsb",
            CreatedAt = DateTimeOffset.UtcNow.AddDays(-2), Risk = RiskLevel.Low, Status = SessionStatus.Completed, TargetFileHash = new string('A', 64)
        };
        await store.SaveAsync(session, Token);
        using (FileStream lease = SessionLease.TryAcquire(_root, "locked")!)
        {
            Assert.Empty((await new CleanupService(store).CleanupAsync(TimeSpan.Zero, false, false, Token)).Candidates);
        }
        await store.SaveAsync(session with { Status = SessionStatus.Running }, Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => new CleanupService(store).DeleteSessionAsync("locked", Token));
        Assert.True(Directory.Exists(directory));
    }

    [Fact]
    public async Task PackageVerifierRejectsTamperedExtraAndWrongVersion()
    {
        string path = Path.Combine(_root, "sandforge.exe");
        await File.WriteAllBytesAsync(path, [1, 2, 3]);
        string sha = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(path)));
        await File.WriteAllTextAsync(Path.Combine(_root, "manifest.json"), JsonSerializer.Serialize(new
        {
            schemaVersion = 1, product = "SandForge", version = "0.5.1", runtimeIdentifier = "win-x64",
            createdAt = DateTimeOffset.UtcNow, files = new[] { new { path = "sandforge.exe", size = 3, sha256 = sha } }
        }));
        await PackageVerifier.VerifyAsync(_root, "0.5.1", Token);
        await Assert.ThrowsAsync<InvalidDataException>(() => PackageVerifier.VerifyAsync(_root, "0.5.2", Token));
        string extra = Path.Combine(_root, "extra.dll");
        await File.WriteAllTextAsync(extra, "extra");
        await Assert.ThrowsAsync<InvalidDataException>(() => PackageVerifier.VerifyAsync(_root, "0.5.1", Token));
        File.Delete(extra);
        await File.WriteAllBytesAsync(path, [3, 2, 1]);
        await Assert.ThrowsAsync<InvalidDataException>(() => PackageVerifier.VerifyAsync(_root, "0.5.1", Token));
    }

    [Theory]
    [InlineData("../outside.exe")]
    [InlineData("CON.txt")]
    [InlineData("payload.exe:stream")]
    public void UnsafeZipEntriesAreRejected(string entryName)
    {
        string archive = Path.Combine(_root, "package.zip");
        using (ZipArchive zip = ZipFile.Open(archive, ZipArchiveMode.Create))
        using (Stream stream = zip.CreateEntry(entryName).Open()) stream.WriteByte(1);
        string destination = Path.Combine(_root, "stage");
        Directory.CreateDirectory(destination);
        Assert.Throws<InvalidDataException>(() => PackageVerifier.Extract(archive, destination));
    }

    public void Dispose() => Directory.Delete(_root, true);

    private sealed class FakeBackend : ISandboxBackend
    {
        public bool Launched { get; private set; }
        public bool Stopped { get; private set; }
        public Task<SandboxAvailabilityResult> CheckAvailabilityAsync(CancellationToken cancellationToken) => Task.FromResult(new SandboxAvailabilityResult(true, ""));
        public Task<SandboxLaunchResult> LaunchAsync(string configurationPath, CancellationToken cancellationToken)
        {
            Launched = true;
            return Task.FromResult(new SandboxLaunchResult(true, 12345, ""));
        }
        public Task<bool> StopAsync(int processId, CancellationToken cancellationToken) { Stopped = true; return Task.FromResult(true); }
        public void Release(int processId) { }
    }

    private sealed class FakeGenerator : ISandboxConfigurationGenerator
    {
        public Task<string> GenerateAsync(SessionPlan plan, SessionWorkspace workspace, CancellationToken cancellationToken) =>
            Task.FromResult(Path.Combine(workspace.Config, "fake.wsb"));
    }
}
