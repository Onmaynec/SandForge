using SandForge.Domain;

namespace SandForge.Core;

public sealed class CleanupService(SessionStore store)
{
    public async Task<CleanupResult> CleanupAsync(TimeSpan olderThan, bool orphanedOnly, bool dryRun, CancellationToken cancellationToken)
    {
        if (olderThan < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(olderThan));
        DateTimeOffset threshold = DateTimeOffset.UtcNow - olderThan;
        string sessionsRoot = Path.Combine(store.DataDirectory, "sessions");
        IReadOnlyList<SandboxSession> sessions = await store.LoadAsync(cancellationToken);
        var candidates = new List<CleanupCandidate>();
        foreach (SandboxSession session in sessions)
        {
            bool terminal = session.Status is SessionStatus.Completed or SessionStatus.Partial or SessionStatus.Failed or SessionStatus.Cancelled or SessionStatus.TimedOut or SessionStatus.Orphaned;
            if (!terminal || session.Cleanup is CleanupState.Cleaned or CleanupState.Kept || SessionRecoveryService.IsProcessAlive(session.SandboxProcessId)) continue;
            if (orphanedOnly && session.Status != SessionStatus.Orphaned) continue;
            if ((session.EndedAt ?? session.CreatedAt) > threshold) continue;
            if (!IsInside(sessionsRoot, session.WorkspacePath)) continue;
            try { SafePaths.RequireSessionWorkspace(store.DataDirectory, session.Id, session.WorkspacePath); } catch (InvalidDataException) { continue; }
            using FileStream? lease = SessionLease.TryAcquire(store.DataDirectory, session.Id);
            if (lease is null) continue;
            long size = Directory.Exists(session.WorkspacePath) ? GetSize(session.WorkspacePath) : 0;
            candidates.Add(new CleanupCandidate(session.Id, session.WorkspacePath, size, session.Status));
        }

        if (dryRun) return new CleanupResult(candidates, 0, 0, true);
        int cleaned = 0;
        long reclaimed = 0;
        foreach (CleanupCandidate candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using FileStream? lease = SessionLease.TryAcquire(store.DataDirectory, candidate.SessionId);
            if (lease is null) continue;
            SandboxSession? session = await store.FindAsync(candidate.SessionId, cancellationToken);
            if (session is null || !CanDelete(session) || session.Cleanup != CleanupState.Pending
                || !string.Equals(session.WorkspacePath, candidate.WorkspacePath, StringComparison.OrdinalIgnoreCase)) continue;
            SafePaths.RequireSessionWorkspace(store.DataDirectory, session.Id, candidate.WorkspacePath);
            _ = SafePaths.Measure(candidate.WorkspacePath, long.MaxValue, cancellationToken);
            if (Directory.Exists(candidate.WorkspacePath)) Directory.Delete(candidate.WorkspacePath, recursive: true);
            await store.SaveAsync(session with { Cleanup = CleanupState.Cleaned }, cancellationToken);
            cleaned++;
            reclaimed += candidate.SizeBytes;
        }
        return new CleanupResult(candidates, cleaned, reclaimed, false);
    }

    public async Task DeleteSessionAsync(string sessionId, CancellationToken token, bool confirmStopped = false)
    {
        using FileStream lease = SessionLease.TryAcquire(store.DataDirectory, sessionId)
            ?? throw new InvalidOperationException("Сессия используется другим процессом.");
        SandboxSession session = await store.FindAsync(sessionId, token)
            ?? throw new InvalidDataException("Сессия не найдена.");
        if (!CanDelete(session) || (session.Cleanup == CleanupState.Kept && !confirmStopped))
            throw new InvalidOperationException("Нельзя удалять активную сессию. Для сохранённой сессии проверьте остановку Sandbox и используйте session delete --confirm-stopped.");
        SafePaths.RequireSessionWorkspace(store.DataDirectory, session.Id, session.WorkspacePath);
        _ = SafePaths.Measure(session.WorkspacePath, long.MaxValue, token);
        if (Directory.Exists(session.WorkspacePath)) Directory.Delete(session.WorkspacePath, true);
        await store.DeleteAsync(sessionId, token);
    }

    private static bool CanDelete(SandboxSession session) =>
        (session.Status is SessionStatus.Completed or SessionStatus.Partial or SessionStatus.Failed or SessionStatus.Cancelled or SessionStatus.TimedOut or SessionStatus.Orphaned)
        && !SessionRecoveryService.IsProcessAlive(session.SandboxProcessId);

    public static bool IsInside(string root, string candidate) => SafePaths.IsInside(root, candidate);

    private static long GetSize(string path)
    {
        try { return SafePaths.EnumerateFiles(path).Sum(x => new FileInfo(x).Length); }
        catch (UnauthorizedAccessException) { return 0; }
        catch (IOException) { return 0; }
        catch (InvalidDataException) { return 0; }
    }
}
