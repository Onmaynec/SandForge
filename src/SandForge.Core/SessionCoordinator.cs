using System.Text.Json;
using SandForge.Domain;

namespace SandForge.Core;

public sealed class SessionCoordinator(
    ITemplateEngine templateEngine,
    ISessionPlanner sessionPlanner,
    IWorkspaceManager workspaceManager,
    ISandboxConfigurationGenerator configurationGenerator,
    ISandboxBackend sandboxBackend,
    IArtifactManager artifactManager,
    SessionStore sessionStore,
    string dataDirectory)
{
    public async Task<SessionPlan> PlanAsync(string templatePath, string targetPath, CancellationToken cancellationToken)
    {
        TemplateDefinition template = await templateEngine.LoadAsync(templatePath, cancellationToken);
        return await sessionPlanner.CreateAsync(template, targetPath, cancellationToken);
    }

    public async Task<SessionRunResult> RunAsync(string templatePath, string targetPath, CancellationToken cancellationToken)
    {
        SessionPlan plan = await PlanAsync(templatePath, targetPath, cancellationToken);
        return await RunAsync(plan, false, null, cancellationToken);
    }

    public async Task<SessionRunResult> RunAsync(
        SessionPlan plan, bool riskAccepted, IProgress<SessionProgress>? progress, CancellationToken cancellationToken)
    {
        if (plan.Security.IsBlocked || (plan.Security.RequiresConfirmation && !riskAccepted))
            throw DiagnosticText.SecurityError("SF0059");
        if (plan.TemplateTrust is { } trust && (trust.Status != TemplateTrustStatus.Trusted || trust.Fingerprint is null ||
            new TemplateTrustStore(dataDirectory).Status(trust.Fingerprint) != TemplateTrustStatus.Trusted))
            throw new InvalidDataException(DiagnosticText.Get("SF0060"));
        CollectorContracts.ValidatePlan(plan);
        var resolved = new CollectorPackageService(dataDirectory).Resolve(plan.ArtifactCollectors);
        foreach (var extension in plan.CollectorExtensions)
        {
            var current = resolved.Single(x => x.Manifest.Id == extension.Manifest.Id);
            if (current.Fingerprint != extension.Fingerprint || current.ManifestSha256 != extension.ManifestSha256 ||
                JsonSerializer.Serialize(current.Manifest) != JsonSerializer.Serialize(extension.Manifest))
                throw CollectorContracts.Invalid("Collector_Untrusted");
        }
        using FileStream lease = SessionLease.TryAcquire(dataDirectory, plan.SessionId)
            ?? throw new InvalidOperationException(DiagnosticText.Get("SF0061"));
        if (await sessionStore.FindAsync(plan.SessionId, cancellationToken) is not null)
            throw new InvalidDataException(DiagnosticText.Get("SF0062"));
        using FileStream? cacheLease = plan.CacheMounts.Count == 0 ? null : SessionLease.TryAcquire(dataDirectory, "shared-cache")
            ?? throw new InvalidOperationException(DiagnosticText.Get("SF0063"));
        int collectorCount = plan.ArtifactCollectors.Count + plan.CollectorExtensions.Count(x => x.Manifest.Phase == "both");
        progress?.Report(new SessionProgress(SessionStatus.Validating));
        foreach (SessionMount mount in plan.Mounts.Concat(plan.CacheMounts))
        {
            SafePaths.RejectReparsePoints(mount.HostPath);
            if (!Directory.Exists(mount.HostPath)) throw new InvalidDataException(DiagnosticText.Get("SF0064"));
            string managed = Path.GetFullPath(dataDirectory);
            if (plan.Mounts.Contains(mount) && (SafePaths.IsInside(managed, mount.HostPath) || SafePaths.IsInside(mount.HostPath, managed)
                || Path.TrimEndingDirectorySeparator(managed).Equals(Path.TrimEndingDirectorySeparator(mount.HostPath), StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException(DiagnosticText.Get("SF0065"));
        }

        if (plan.CacheMounts.Count > 0)
            await new CacheService(dataDirectory).EnforceQuotaAsync(plan.CacheMounts.Select(m => Path.GetFileName(m.HostPath)), plan.CacheMaximumSizeMb, cancellationToken);
        progress?.Report(new SessionProgress(SessionStatus.Preparing, TotalCollectors: collectorCount));
        string workspaceRoot = Path.Combine(Path.GetFullPath(dataDirectory), "sessions", plan.SessionId);
        if (Directory.Exists(workspaceRoot)) throw new InvalidDataException(DiagnosticText.Get("SF0066"));
        var session = new SandboxSession
        {
            Id = plan.SessionId, TemplateId = plan.TemplateName, TemplateTrust = plan.TemplateTrust, CreatedAt = DateTimeOffset.UtcNow,
            Status = SessionStatus.Preparing, WorkspacePath = workspaceRoot, ConfigurationPath = string.Empty,
            TargetFileHash = plan.TargetSha256, Risk = plan.Security.Risk,
            Cleanup = plan.Session.KeepWorkspace ? CleanupState.Kept : CleanupState.Pending
        };
        await sessionStore.SaveAsync(session, cancellationToken);
        int? ownedPid = null;
        bool launchAttempted = false;
        try
        {
            SessionWorkspace workspace = await workspaceManager.PrepareAsync(plan, dataDirectory, cancellationToken);
            string configurationPath = await configurationGenerator.GenerateAsync(plan, workspace, cancellationToken);
            SafePaths.Measure(workspace.Root, WorkspaceManager.MaximumWorkspaceBytes, cancellationToken);
            session = session with { Status = SessionStatus.Ready, ConfigurationPath = configurationPath };
            await sessionStore.SaveAsync(session, cancellationToken);
            progress?.Report(new SessionProgress(SessionStatus.Ready, TotalCollectors: collectorCount));

            SandboxAvailabilityResult availability = await sandboxBackend.CheckAvailabilityAsync(cancellationToken);
            if (!availability.IsAvailable)
                return await FailAsync(session, availability.Message, collectorCount, progress, cancellationToken);

            session = session with { Status = SessionStatus.Starting, StartedAt = DateTimeOffset.UtcNow };
            await sessionStore.SaveAsync(session, cancellationToken);
            progress?.Report(new SessionProgress(SessionStatus.Starting, TotalCollectors: collectorCount));
            launchAttempted = true;
            SandboxLaunchResult launch = await sandboxBackend.LaunchAsync(configurationPath, cancellationToken);
            if (!launch.Started)
                return await FailAsync(session with { Cleanup = CleanupState.Kept }, launch.Message, collectorCount, progress, cancellationToken);

            ownedPid = launch.ProcessId;
            session = session with { Status = SessionStatus.Running, SandboxProcessId = ownedPid };
            await sessionStore.SaveAsync(session, cancellationToken);
            progress?.Report(new SessionProgress(SessionStatus.Running, TotalCollectors: collectorCount));
            string marker = Path.Combine(workspace.Output, ".sandforge", "completed.json");
            if (!await WaitForCompletionAsync(workspace, marker, plan.Session.Timeout, cancellationToken))
            {
                bool stopped = await StopOwnedAsync(ownedPid);
                ArtifactImportResult partialImport;
                try { partialImport = await artifactManager.ImportAsync(workspace, cancellationToken); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    partialImport = new ArtifactImportResult(Array.Empty<SessionArtifact>(), Array.Empty<CollectorResult>());
                }
                session = session with
                {
                    Status = SessionStatus.TimedOut,
                    Cleanup = CleanupState.Kept,
                    EndedAt = DateTimeOffset.UtcNow,
                    Artifacts = partialImport.Artifacts,
                    Collectors = partialImport.Collectors,
                    Error = stopped ? DiagnosticText.Get("SF0067") : DiagnosticText.Get("SF0068")
                };
                await sessionStore.SaveAsync(session, cancellationToken);
                progress?.Report(new SessionProgress(
                    session.Status,
                    partialImport.Collectors.Count,
                    collectorCount));
                return new SessionRunResult(session, null);
            }

            CompletionMarker completion = await ReadMarkerAsync(marker, plan.SessionId, cancellationToken);
            session = session with { Status = SessionStatus.Collecting };
            await sessionStore.SaveAsync(session, cancellationToken);
            progress?.Report(new SessionProgress(SessionStatus.Collecting, TotalCollectors: collectorCount));
            ArtifactImportResult imported = await artifactManager.ImportAsync(workspace, cancellationToken);
            bool collectorFailed = imported.IsTruncated || imported.Collectors.Any(x => !string.IsNullOrWhiteSpace(x.Error));
            session = session with
            {
                Status = completion.TargetExitCode == 0 && !collectorFailed ? SessionStatus.Completed : SessionStatus.Partial,
                EndedAt = DateTimeOffset.UtcNow,
                Artifacts = imported.Artifacts,
                Collectors = imported.Collectors,
                Error = completion.TargetExitCode != 0
                    ? DiagnosticText.Get("SF0069", completion.TargetExitCode)
                    : collectorFailed ? DiagnosticText.Get("SF0070") : null
            };
            await sessionStore.SaveAsync(session, cancellationToken);
            progress?.Report(new SessionProgress(session.Status, imported.Collectors.Count, collectorCount));
            return new SessionRunResult(session, null);
        }
        catch (OperationCanceledException)
        {
            bool stopped = await StopOwnedAsync(ownedPid);
            session = session with { Status = SessionStatus.Cancelled, EndedAt = DateTimeOffset.UtcNow,
                Cleanup = launchAttempted ? CleanupState.Kept : session.Cleanup, Error = stopped ? DiagnosticText.Get("SF0071") : DiagnosticText.Get("SF0072") };
            await sessionStore.SaveAsync(session, CancellationToken.None);
            progress?.Report(new SessionProgress(session.Status));
            throw;
        }
        catch (Exception exception)
        {
            bool stopped = await StopOwnedAsync(ownedPid);
            session = session with { Status = SessionStatus.Failed, EndedAt = DateTimeOffset.UtcNow,
                Cleanup = launchAttempted ? CleanupState.Kept : session.Cleanup, Error = stopped || !launchAttempted ? exception.Message : exception.Message + DiagnosticText.Get("SF0073") };
            await sessionStore.SaveAsync(session, CancellationToken.None);
            throw;
        }
        finally
        {
            if (ownedPid is int pid) sandboxBackend.Release(pid);
        }
    }

    private async Task<bool> StopOwnedAsync(int? processId)
    {
        if (processId is not int pid) return false;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        return await sandboxBackend.StopAsync(pid, timeout.Token);
    }

    private async Task<SessionRunResult> FailAsync(
        SandboxSession session,
        string error,
        int collectorCount,
        IProgress<SessionProgress>? progress,
        CancellationToken cancellationToken)
    {
        session = session with { Status = SessionStatus.Failed, EndedAt = DateTimeOffset.UtcNow, Error = error };
        await sessionStore.SaveAsync(session, cancellationToken);
        progress?.Report(new SessionProgress(SessionStatus.Failed, TotalCollectors: collectorCount));
        return new SessionRunResult(session, null);
    }

    internal static async Task<CompletionMarker> ReadMarkerAsync(string path, string expectedSessionId, CancellationToken cancellationToken)
    {
        SafePaths.RejectReparsePoints(path);
        if (new FileInfo(path).Length > 65536) throw new InvalidDataException(DiagnosticText.Get("SF0074"));
        await using FileStream stream = File.OpenRead(path);
        CompletionMarker marker = await JsonSerializer.DeserializeAsync<CompletionMarker>(stream, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }, cancellationToken)
            ?? throw new InvalidDataException(DiagnosticText.Get("SF0075"));
        if (marker.SchemaVersion != 1 || !string.Equals(marker.SessionId, expectedSessionId, StringComparison.Ordinal))
            throw new InvalidDataException(DiagnosticText.Get("SF0076"));
        return marker;
    }

    private static async Task<bool> WaitForCompletionAsync(SessionWorkspace workspace, string marker, TimeSpan timeout, CancellationToken cancellationToken)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SafePaths.Measure(workspace.Root, WorkspaceManager.MaximumWorkspaceBytes, cancellationToken);
            if (File.Exists(marker)) return true;
            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
        }
        return false;
    }

    internal sealed record CompletionMarker(int SchemaVersion, string SessionId, int TargetExitCode);
}
