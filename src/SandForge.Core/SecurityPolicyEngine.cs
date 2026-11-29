using SandForge.Domain;

namespace SandForge.Core;

public sealed class SecurityPolicyEngine : ISecurityPolicyEngine
{
    private static readonly string[] SensitiveSegments =
    [
        @"\windows", @"\program files", @"\programdata", @"\.ssh", @"\.gnupg",
        @"\appdata\roaming\microsoft\credentials", @"\users"
    ];

    public Task<SecurityEvaluationResult> EvaluateAsync(
        TemplateDefinition template,
        string targetPath,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var findings = new List<SecurityFinding>();

        if (template.Sandbox.Network != NetworkPolicy.Disabled)
            findings.Add(new(RiskLevel.Medium, "NETWORK_ENABLED", DiagnosticText.Get("SF0040"), false));
        if (template.Sandbox.Clipboard == ClipboardPolicy.Enabled)
            findings.Add(new(RiskLevel.Medium, "CLIPBOARD_ENABLED", DiagnosticText.Get("SF0041"), false));
        if (!template.Sandbox.ProtectedClient)
            findings.Add(new(RiskLevel.High, "PROTECTED_CLIENT_DISABLED", DiagnosticText.Get("SF0042"), false));
        if (template.Session.Timeout <= TimeSpan.Zero)
            findings.Add(new(RiskLevel.Critical, "INVALID_TIMEOUT", DiagnosticText.Get("SF0043"), true));
        if (template.Session.Timeout > TimeSpan.FromHours(2))
            findings.Add(new(RiskLevel.High, "LONG_TIMEOUT", DiagnosticText.Get("SF0044"), false));

        if (template.Provisioning.Packages.Count > 0 && template.Sandbox.Network == NetworkPolicy.Disabled)
            findings.Add(new(RiskLevel.Critical, "PROVISIONING_NETWORK_DISABLED", DiagnosticText.Get("SF0045"), true));
        foreach (PackageDefinition package in template.Provisioning.Packages)
        {
            if (!package.Source.Equals("winget", StringComparison.OrdinalIgnoreCase))
                findings.Add(new(RiskLevel.Critical, "UNSUPPORTED_PACKAGE_SOURCE", DiagnosticText.Get("SF0046", package.Source), true));
            if (string.IsNullOrWhiteSpace(package.Version))
                findings.Add(new(RiskLevel.Medium, "UNPINNED_PACKAGE", DiagnosticText.Get("SF0047", package.Id), false));
        }
        if (template.Provisioning.Installers.Any(x => string.IsNullOrWhiteSpace(x.Sha256)))
            findings.Add(new(RiskLevel.Medium, "INSTALLER_HASH_AUTO", DiagnosticText.Get("SF0048"), false));

        if (template.Cache.Enabled)
        {
            findings.Add(new(RiskLevel.Medium, "MANAGED_CACHE_WRITABLE", DiagnosticText.Get("SF0049"), false));
            foreach (string type in template.Cache.Types)
            {
                if (!CacheService.AllowedTypes.Contains(type, StringComparer.OrdinalIgnoreCase))
                    findings.Add(new(RiskLevel.Critical, "UNKNOWN_CACHE_TYPE", DiagnosticText.Get("SF0050", type), true));
            }
        }

        var guestPaths = new List<string> { @"C:\Sandbox\Input", @"C:\Sandbox\Output", @"C:\Sandbox\Bootstrap" };
        var hostPaths = new List<string>();
        foreach (MountDefinition mount in template.Mounts)
        {
            string expanded = Environment.ExpandEnvironmentVariables(mount.Source);
            string fullPath = Path.GetFullPath(expanded);
            try { SafePaths.RejectReparsePoints(fullPath); }
            catch (InvalidDataException) { findings.Add(new(RiskLevel.Critical, "REPARSE_MOUNT", DiagnosticText.Get("SF0051"), true)); }
            string guest = mount.Destination.Replace('/', '\\').TrimEnd('\\');
            bool validGuest = guest.Length > 3 && char.IsAsciiLetter(guest[0]) && guest[1] == ':' && guest[2] == '\\'
                && guest.Split('\\').Skip(1).All(part => part.Length > 0 && part != "." && part != ".." && !part.Contains(':') && !part.EndsWith('.') && !part.EndsWith(' '));
            if (!validGuest || guestPaths.Any(path => Overlaps(path, guest)) || (template.Cache.Enabled && Overlaps(@"C:\Sandbox\Cache", guest)))
                findings.Add(new(RiskLevel.Critical, "OVERLAPPING_GUEST_MOUNT", DiagnosticText.Get("SF0052"), true));
            guestPaths.Add(guest);
            if (hostPaths.Any(path => path.Equals(fullPath, StringComparison.OrdinalIgnoreCase) || SafePaths.IsInside(path, fullPath) || SafePaths.IsInside(fullPath, path)))
                findings.Add(new(RiskLevel.Critical, "OVERLAPPING_HOST_MOUNT", DiagnosticText.Get("SF0053"), true));
            hostPaths.Add(fullPath);
            if (mount.Mode is not (MountMode.ReadOnly or MountMode.ReadWrite))
                findings.Add(new(RiskLevel.Critical, "UNSUPPORTED_MOUNT_MODE", DiagnosticText.Get("SF0054"), true));
            string normalized = fullPath.TrimEnd(Path.DirectorySeparatorChar).ToLowerInvariant();
            bool root = Path.GetPathRoot(fullPath)?.TrimEnd(Path.DirectorySeparatorChar)
                .Equals(fullPath.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase) == true;
            bool sensitive = root || (OperatingSystem.IsWindows() && fullPath.StartsWith(@"\\", StringComparison.Ordinal)) || SensitiveSegments.Any(segment => normalized.Contains(segment, StringComparison.OrdinalIgnoreCase));

            if (mount.Mode == MountMode.ReadOnly)
                findings.Add(new(RiskLevel.Medium, "READ_ONLY_HOST_MOUNT", DiagnosticText.Get("SF0055", Redact(fullPath)), false));
            if (mount.Mode == MountMode.ReadWrite)
                findings.Add(new(RiskLevel.High, "WRITABLE_HOST_MOUNT", DiagnosticText.Get("SF0056", Redact(fullPath)), false));
            if (sensitive && mount.Mode == MountMode.ReadWrite)
                findings.Add(new(RiskLevel.Critical, "SENSITIVE_WRITABLE_MOUNT", DiagnosticText.Get("SF0057", Redact(fullPath)), true));
        }

        string extension = Path.GetExtension(targetPath);
        if (string.IsNullOrWhiteSpace(extension))
            findings.Add(new(RiskLevel.Medium, "UNKNOWN_TARGET_TYPE", DiagnosticText.Get("SF0058"), false));

        RiskLevel risk = findings.Count == 0 ? RiskLevel.Low : findings.Max(x => x.Level);
        return Task.FromResult(new SecurityEvaluationResult { Risk = risk, Findings = findings });
    }

    private static bool Overlaps(string a, string b) =>
        a.Equals(b, StringComparison.OrdinalIgnoreCase) ||
        a.StartsWith(b + @"\", StringComparison.OrdinalIgnoreCase) ||
        b.StartsWith(a + @"\", StringComparison.OrdinalIgnoreCase);

    private static string Redact(string path)
    {
        string? root = Path.GetPathRoot(path);
        return string.IsNullOrEmpty(root) ? "<host-path>" : $"{root}<redacted>";
    }
}
