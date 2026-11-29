using SandForge.Domain;
using SandForge.Core;
using SandForge.Sandbox;
using System.Diagnostics;
using SandForge.Reporting;
using Xunit;

namespace SandForge.Core.Tests;

public sealed class LocalizationTests
{
    [Theory]
    [InlineData("ru")]
    [InlineData("en")]
    public void EveryLanguageContainsAllRequiredKeys(string language)
    {
        Assert.Empty(UiText.MissingKeys(language));
    }

    [Fact]
    public void DiagnosticCatalogHasExactParityAndScopedLanguage()
    {
        Assert.True(DiagnosticText.Keys("ru").SetEquals(DiagnosticText.Keys("en")));
        Assert.True(DiagnosticText.Keys("ru").Count > 200);
        string russian = DiagnosticText.Get("SF0077");
        using (DiagnosticText.Use("en"))
        {
            Assert.Equal("Target file not found.", DiagnosticText.Get("SF0077"));
            Assert.Equal(DiagnosticText.SecurityPolicyCode, DiagnosticText.SecurityError("SF0059").Data["SandForgeCode"]);
        }
        Assert.Equal(russian, DiagnosticText.Get("SF0077"));
    }

    [Theory]
    [InlineData("ru", "winget.exe не найден", "Сетевой доступ Sandbox включён.")]
    [InlineData("en", "winget.exe not found", "Sandbox network access is enabled.")]
    public async Task PlanGuestAndReportUseSelectedLanguage(string language, string guestMessage, string networkMessage)
    {
        using var locale = DiagnosticText.Use(language);
        string root = Directory.CreateTempSubdirectory("sandforge-localize-").FullName;
        try
        {
            string target = Path.Combine(root, "sample.ps1");
            await File.WriteAllTextAsync(target, "Write-Output 'sample'");
            string templatePath = Path.Combine(root, "sandforge.yaml");
            await File.WriteAllTextAsync(templatePath, "schemaVersion: 2\nmetadata:\n  name: demo\nsandbox:\n  network: enabled\n");
            var engine = new TemplateEngine();
            TemplateDefinition template = await engine.LoadAsync(templatePath, CancellationToken.None);
            var planner = new SessionPlanner(new SecurityPolicyEngine(), root);
            SessionPlan plan = await planner.CreateAsync(template, target, CancellationToken.None);
            Assert.Contains(plan.Security.Findings, finding => finding.Code == "NETWORK_ENABLED" && finding.Message == networkMessage);
            SessionWorkspace workspace = await new WorkspaceManager().PrepareAsync(plan, root, CancellationToken.None);
            await new SandboxConfigurationGenerator().GenerateAsync(plan, workspace, CancellationToken.None);
            string script = Path.Combine(workspace.Bootstrap, "bootstrap.ps1");
            byte[] bytes = File.ReadAllBytes(script);
            Assert.True(bytes.AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }));
            Assert.Contains(guestMessage, await File.ReadAllTextAsync(script));
            if (OperatingSystem.IsWindows())
            {
                // Syntax-check only. Never execute the bootstrap or its shutdown command on the host.
                var start = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
                start.Environment["SF_BOOTSTRAP_TEST_PATH"] = script;
                start.ArgumentList.Add("-NoProfile");
                start.ArgumentList.Add("-NonInteractive");
                start.ArgumentList.Add("-Command");
                start.ArgumentList.Add("$tokens=$null; $errors=$null; [System.Management.Automation.Language.Parser]::ParseFile($env:SF_BOOTSTRAP_TEST_PATH,[ref]$tokens,[ref]$errors) | Out-Null; if($errors.Count){ $errors | Out-String | Write-Error; exit 1 }");
                using Process process = Process.Start(start)!;
                string errors = await process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync();
                Assert.True(process.ExitCode == 0, errors);
            }
            var session = new SandboxSession
            {
                Id = plan.SessionId, TemplateId = plan.TemplateName, CreatedAt = DateTimeOffset.UtcNow,
                Status = SessionStatus.Completed, WorkspacePath = workspace.Root, ConfigurationPath = "config",
                Risk = plan.Security.Risk, TargetFileHash = plan.TargetSha256
            };
            var writer = new ReportWriter(UiText.FromSetting(language));
            string report = Path.Combine(root, "report.json");
            await writer.WriteJsonAsync(session, report, CancellationToken.None);
            Assert.Contains(language == "en" ? "Template trust" : "Доверие к шаблону", writer.ToConsole(session));
            Assert.Contains($"\"language\": \"{language}\"", File.ReadAllText(report));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void EnglishReportUsesEnglishLabelsAndPreservesLanguageInJson()
    {
        var session = new SandboxSession
        {
            Id = "session-1",
            TemplateId = "minimal",
            CreatedAt = DateTimeOffset.UtcNow,
            Status = SessionStatus.Completed,
            WorkspacePath = "workspace",
            ConfigurationPath = "sandbox.wsb",
            TargetFileHash = new string('A', 64),
            Risk = RiskLevel.Low,
            Cleanup = CleanupState.Cleaned
        };
        var writer = new ReportWriter(UiText.English);

        string console = writer.ToConsole(session);

        Assert.Contains("SANDFORGE SESSION REPORT", console, StringComparison.Ordinal);
        Assert.Contains("Completed", console, StringComparison.Ordinal);
        Assert.DoesNotContain("ОТЧЁТ", console, StringComparison.Ordinal);
    }
}
