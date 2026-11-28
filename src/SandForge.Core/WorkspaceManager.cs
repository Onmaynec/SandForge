using System.Text.Json;
using System.Security.Cryptography;
using SandForge.Domain;

namespace SandForge.Core;

public sealed class WorkspaceManager : IWorkspaceManager
{
    public const long MaximumWorkspaceBytes = 8L * 1024 * 1024 * 1024;

    public async Task<SessionWorkspace> PrepareAsync(
        SessionPlan plan,
        string dataDirectory,
        CancellationToken cancellationToken)
    {
        string sessionsRoot = Path.Combine(Path.GetFullPath(dataDirectory), "sessions");
        SafePaths.RejectReparsePoints(sessionsRoot);
        Directory.CreateDirectory(sessionsRoot);
        string root = Path.Combine(sessionsRoot, plan.SessionId);
        SafePaths.RequireInside(sessionsRoot, root);
        if (Directory.Exists(root)) throw new InvalidDataException("Рабочий каталог сессии уже существует.");

        var workspace = new SessionWorkspace
        {
            Root = root,
            Input = Path.Combine(root, "input"),
            Output = Path.Combine(root, "output"),
            Bootstrap = Path.Combine(root, "bootstrap"),
            Config = Path.Combine(root, "config"),
            Artifacts = Path.Combine(root, "artifacts"),
            Logs = Path.Combine(root, "logs"),
            Metadata = Path.Combine(root, "metadata")
        };

        foreach (string directory in new[] { workspace.Root, workspace.Input, workspace.Output, workspace.Bootstrap, workspace.Config, workspace.Artifacts, workspace.Logs, workspace.Metadata })
            Directory.CreateDirectory(directory);

        string destination = Path.Combine(workspace.Input, plan.TargetFileName);
        long copied = await CopyAsync(plan.TargetSourcePath, destination, plan.TargetSha256, MaximumWorkspaceBytes, cancellationToken);

        if (plan.Installers.Count > 0)
        {
            string provisioningDirectory = Path.Combine(workspace.Input, "provisioning");
            Directory.CreateDirectory(provisioningDirectory);
            foreach (ProvisioningInstallerPlan installer in plan.Installers)
            {
                string installerDestination = Path.Combine(provisioningDirectory, Path.GetFileName(installer.GuestPath));
                copied += await CopyAsync(installer.SourcePath, installerDestination, installer.Sha256, MaximumWorkspaceBytes - copied, cancellationToken);
            }
        }

        string planPath = Path.Combine(workspace.Metadata, "plan.json");
        await File.WriteAllTextAsync(planPath, JsonSerializer.Serialize(plan, JsonOptions), cancellationToken);
        return workspace;
    }

    private static async Task<long> CopyAsync(string source, string destination, string expectedHash, long remaining, CancellationToken cancellationToken)
    {
        SafePaths.RejectReparsePoints(source);
        SafePaths.RejectReparsePoints(destination);
        await using FileStream input = new(source, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (input.Length > remaining) throw new InvalidDataException("Превышена квота входных файлов сессии.");
        await using FileStream output = new(destination, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.Asynchronous);
        byte[] buffer = new byte[81920];
        long count = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, cancellationToken)) > 0)
        {
            if (read > remaining - count) throw new InvalidDataException("Превышена квота входных файлов сессии.");
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            count += read;
        }
        await output.FlushAsync(cancellationToken);
        output.Position = 0;
        string actual = Convert.ToHexString(await SHA256.HashDataAsync(output, cancellationToken));
        if (!actual.Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Содержимое входного файла изменилось после утверждения плана.");
        return count;
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
}
