using System.Diagnostics;
using System.Collections.Concurrent;
using SandForge.Core;
using SandForge.Domain;

namespace SandForge.Sandbox;

public sealed class WindowsSandboxBackend : ISandboxBackend
{
    private readonly ConcurrentDictionary<int, Process> _owned = new();

    public async Task<SandboxAvailabilityResult> CheckAvailabilityAsync(CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows()) return new(false, DiagnosticText.Get("SF0159"));
        if (!Environment.Is64BitOperatingSystem) return new(false, DiagnosticText.Get("SF0160"));

        string windowsSandbox = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "WindowsSandbox.exe");
        if (File.Exists(windowsSandbox)) return new(true, DiagnosticText.Get("SF0161"));

        string dism = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "dism.exe");
        if (!File.Exists(dism)) return new(false, DiagnosticText.Get("SF0162"));

        var startInfo = new ProcessStartInfo(dism)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("/Online");
        startInfo.ArgumentList.Add("/Get-FeatureInfo");
        startInfo.ArgumentList.Add("/FeatureName:Containers-DisposableClientVM");
        using Process process = Process.Start(startInfo) ?? throw new InvalidOperationException(DiagnosticText.Get("SF0163"));
        Task<string> outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        Task<string> errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        string output = await outputTask;
        _ = await errorTask;
        bool enabled = process.ExitCode == 0 && output.Contains("Enabled", StringComparison.OrdinalIgnoreCase);
        return enabled
            ? new(true, DiagnosticText.Get("SF0164"))
            : new(false, DiagnosticText.Get("SF0165"));
    }

    public Task<SandboxLaunchResult> LaunchAsync(string configurationPath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!File.Exists(configurationPath)) return Task.FromResult(new SandboxLaunchResult(false, null, DiagnosticText.Get("SF0166")));
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = configurationPath,
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(configurationPath)!
            };
            DateTimeOffset launchTime = DateTimeOffset.UtcNow;
            Process? process = Process.Start(startInfo);
            if (process is null)
                return Task.FromResult(new SandboxLaunchResult(false, null, DiagnosticText.Get("SF0167")));
            // Keep the original handle, never reopen an arbitrary PID for termination.
            _ = process.Handle;
            if (process.StartTime.ToUniversalTime() < launchTime.UtcDateTime)
            {
                int pid = process.Id;
                process.Dispose();
                return Task.FromResult(new SandboxLaunchResult(true, pid, DiagnosticText.Get("SF0168")));
            }
            if (!_owned.TryAdd(process.Id, process))
            {
                process.Dispose();
                return Task.FromResult(new SandboxLaunchResult(false, null, DiagnosticText.Get("SF0169")));
            }
            return Task.FromResult(new SandboxLaunchResult(true, process.Id, DiagnosticText.Get("SF0170")));
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return Task.FromResult(new SandboxLaunchResult(false, null, exception.Message));
        }
    }
    public async Task<bool> StopAsync(int processId, CancellationToken cancellationToken)
    {
        if (!_owned.TryGetValue(processId, out Process? process)) return false;
        try
        {
            // A shell launcher may already have exited while a guest still exists.
            if (process.HasExited) return false;
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(cancellationToken);
            return process.HasExited;
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or OperationCanceledException)
        {
            return false;
        }
    }

    public void Release(int processId)
    {
        if (_owned.TryRemove(processId, out Process? process)) process.Dispose();
    }
}
