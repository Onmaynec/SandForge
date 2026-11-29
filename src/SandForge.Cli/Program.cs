using System.Globalization;
using System.Text.Json;
using SandForge.Cli;
using SandForge.Core;
using SandForge.Domain;
using SandForge.Reporting;
using SandForge.Sandbox;

return await SandForgeProgram.RunAsync(args);

internal static class SandForgeProgram
{
    private static readonly string CurrentVersion = typeof(SandForgeProgram).Assembly
        .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
        .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().Single().InformationalVersion.Split('+')[0];
    private static UiText Text { get; set; } = UiText.Russian;

    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Length == 1 && args[0].ToLowerInvariant() is "--version" or "version") return Version();
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        string baseDirectory = AppContext.BaseDirectory;
        string dataDirectory = File.Exists(Path.Combine(baseDirectory, "portable.mode"))
            ? Path.Combine(baseDirectory, "data")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SandForge");
        Directory.CreateDirectory(dataDirectory);

        UiConfiguration uiConfiguration;
        try { uiConfiguration = UiConfiguration.Load(baseDirectory); }
        catch (InvalidDataException e) { Console.Error.WriteLine(e.Message); return 4; }
        Text = UiText.FromSetting(uiConfiguration.Language);
        using IDisposable diagnostics = DiagnosticText.Use(Text.LanguageCode);
        CultureInfo.CurrentUICulture = Text.Culture;

        var trust = new TemplateTrustStore(dataDirectory);
        var templatePackages = new TemplatePackageService(trust);
        var templateEngine = new TemplateEngine(templatePackages);
        var compatibility = new CompatibilityService(templateEngine);
        var security = new SecurityPolicyEngine();
        var planner = new SessionPlanner(security, dataDirectory);
        var workspace = new WorkspaceManager();
        var generator = new SandboxConfigurationGenerator();
        var backend = new WindowsSandboxBackend();
        var artifacts = new ArtifactManager();
        var store = new SessionStore(dataDirectory);
        var reports = new ReportWriter(Text, CurrentVersion);
        var coordinator = new SessionCoordinator(templateEngine, planner, workspace, generator, backend, artifacts, store, dataDirectory);
        var recovery = new SessionRecoveryService(store, artifacts);
        var cleanup = new CleanupService(store);
        var cache = new CacheService(dataDirectory);
        var updateSettingsStore = new UpdateSettingsStore(dataDirectory);
        var updater = new UpdateService(baseDirectory, dataDirectory);

        try
        {
            int? automaticUpdateExit = await TryAutomaticUpdateAsync(args, updater, updateSettingsStore, cts.Token);
            if (automaticUpdateExit.HasValue) return automaticUpdateExit.Value;
            if (args.Length == 0)
            {
                if (Console.IsInputRedirected || Console.IsOutputRedirected) return Help();
                var tui = new TuiApplication(
                    templateEngine, planner, coordinator, backend, store, reports, recovery, cleanup, cache,
                    updater, updateSettingsStore, dataDirectory, baseDirectory, Text, uiConfiguration.Animations);
                return await tui.RunAsync(cts.Token);
            }

            return args[0].ToLowerInvariant() switch
            {
                "--help" or "-h" or "help" => Help(),
                "--version" or "version" => Version(),
                "doctor" or "status" => await DoctorAsync(backend, store, cache, updateSettingsStore, dataDirectory, cts.Token),
                "run" => await RunTargetAsync(args, coordinator, reports, baseDirectory, "isolated-analysis", cts.Token),
                "run-script" => await RunTargetAsync(args, coordinator, reports, baseDirectory, "powershell-clean", cts.Token),
                "test-installer" => await RunTargetAsync(args, coordinator, reports, baseDirectory, "installer-test", cts.Token),
                "matrix" => await MatrixAsync(args, coordinator, reports, baseDirectory, cts.Token),
                "session" => await SessionAsync(args, store, reports, dataDirectory, cts.Token),
                "report" => await ReportAsync(args, store, reports, dataDirectory, cts.Token),
                "schema" => await SchemaAsync(args, compatibility, cts.Token),
                "recover" => await RecoverAsync(recovery, cts.Token),
                "cleanup" => await CleanupAsync(args, cleanup, cts.Token),
                "cache" => await CacheAsync(args, cache, cts.Token),
                "trust" => TrustCommand(args, trust),
                "template" => TemplateCommand(args, templatePackages),
                "collector" => CollectorCommand(args, new CollectorPackageService(dataDirectory)),
                "update" => await UpdateAsync(args, updater, updateSettingsStore, cts.Token),
                _ => Unknown(args[0])
            };
        }
        catch (OperationCanceledException) { Console.Error.WriteLine(Text["Error_OperationCancelled"]); return 12; }
        catch (FileNotFoundException e) { Console.Error.WriteLine(e.Message); return 3; }
        catch (InvalidDataException e) { Console.Error.WriteLine(e.Message); return 4; }
        catch (InvalidOperationException e) when (object.Equals(e.Data["SandForgeCode"], DiagnosticText.SecurityPolicyCode)) { Console.Error.WriteLine(e.Message); return 7; }
        catch (Exception e) { Console.Error.WriteLine(Text.Format("Error_Generic", e.Message)); return 1; }
    }

    private static int Help()
    {
        Console.WriteLine(Text["Help_Text"]);
        Console.WriteLine(DiagnosticText.Get("Collector_Help"));
        return 0;
    }

    private static int Version() { Console.WriteLine($"SandForge {CurrentVersion}"); return 0; }

    private static async Task<int?> TryAutomaticUpdateAsync(
        string[] args,
        UpdateService updater,
        UpdateSettingsStore settingsStore,
        CancellationToken cancellationToken)
    {
        if (args.Length > 0 && (args[0].Equals("update", StringComparison.OrdinalIgnoreCase) || args[0].Equals("trust", StringComparison.OrdinalIgnoreCase) || args[0].Equals("template", StringComparison.OrdinalIgnoreCase) || args[0].Equals("schema", StringComparison.OrdinalIgnoreCase) || args[0].Equals("collector", StringComparison.OrdinalIgnoreCase))) return null;
        if (args.Length > 0 && args[0] is "--help" or "-h" or "help" or "--version" or "version") return null;
        UpdateSettings settings = await settingsStore.LoadAsync(cancellationToken);
        if (!settingsStore.IsCheckDue(settings)) return null;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            UpdateCheckResult check = await updater.CheckAsync(CurrentVersion, settings, timeout.Token);
            await settingsStore.RecordCheckAsync(cancellationToken);
            if (!check.IsUpdateAvailable) return null;
            if (settings.AutoApply && args.Length == 0)
            {
                UpdateApplyResult apply = await updater.ApplyAsync(check, cancellationToken);
                Console.WriteLine(apply.Message);
                return apply.Started ? 0 : null;
            }
            Console.Error.WriteLine($"[Update] {check.Message} sandforge update install");
        }
        catch (InvalidDataException exception) { Console.Error.WriteLine(DiagnosticText.Get("Update_AutoRejected", exception.Message)); }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException)
        {
            // Automatic update checks never break the requested command.
        }
        return null;
    }

    private static async Task<int> DoctorAsync(
        ISandboxBackend backend,
        SessionStore store,
        CacheService cache,
        UpdateSettingsStore updateSettingsStore,
        string dataDirectory,
        CancellationToken token)
    {
        SandboxAvailabilityResult result = await backend.CheckAvailabilityAsync(token);
        _ = await store.LoadAsync(token);
        UpdateSettings updates = await updateSettingsStore.LoadAsync(token);
        IReadOnlyList<CacheEntry> entries = await cache.ListAsync(token);
        Console.WriteLine("SANDFORGE DIAGNOSTICS\n" + new string('─', 52));
        Console.WriteLine($"[{(OperatingSystem.IsWindows() ? "OK" : "FAIL")}] Windows");
        Console.WriteLine($"[{(Environment.Is64BitOperatingSystem ? "OK" : "FAIL")}] 64-bit OS");
        Console.WriteLine($"[{(result.IsAvailable ? "OK" : "FAIL")}] {result.Message}");
        Console.WriteLine($"[OK] Data: {dataDirectory}");
        Console.WriteLine($"[OK] SQLite: {store.DatabasePath}");
        Console.WriteLine($"[OK] Managed cache: {FormatBytes(entries.Sum(x => x.SizeBytes))}");
        Console.WriteLine($"[OK] GitHub updates: {(updates.AutoCheck ? "auto-check" : "manual")}, {updates.Channel}");
        return result.IsAvailable ? 0 : 5;
    }

    private static async Task<int> RunTargetAsync(
        string[] args,
        SessionCoordinator coordinator,
        ReportWriter reports,
        string baseDirectory,
        string defaultTemplate,
        CancellationToken token)
    {
        if (args.Length < 2) return Unknown($"{args[0]} requires a file path");
        string template = ReadOption(args, "--template") ?? FindTemplate(baseDirectory, defaultTemplate);
        SessionPlan plan = await coordinator.PlanAsync(template, args[1], token);
        bool accepted = ConfirmPlan(plan, args);
        SessionRunResult result = await coordinator.RunAsync(plan, accepted, null, token);
        Console.WriteLine(reports.ToConsole(result.Session));
        return ExitCode(result.Session.Status);
    }

    private static async Task<int> MatrixAsync(
        string[] args,
        SessionCoordinator coordinator,
        ReportWriter reports,
        string baseDirectory,
        CancellationToken token)
    {
        if (args.Length < 3 || !args[1].Equals("run", StringComparison.OrdinalIgnoreCase))
            return Unknown("matrix run <file> --templates <name1,name2>");
        string? templatesOption = ReadOption(args, "--templates");
        if (string.IsNullOrWhiteSpace(templatesOption)) return Unknown("matrix requires --templates");
        int parallel = ReadIntOption(args, "--parallel", 1, 1, 4);
        string[] templates = templatesOption.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (templates.Length == 0) return Unknown("matrix template list is empty");

        var planned = new List<(string Name, SessionPlan Plan, bool Accepted)>();
        foreach (string name in templates)
        {
            string path = File.Exists(name) ? Path.GetFullPath(name) : FindTemplate(baseDirectory, name);
            SessionPlan plan = await coordinator.PlanAsync(path, args[2], token);
            planned.Add((name, plan, ConfirmPlan(plan, args)));
        }

        using var gate = new SemaphoreSlim(parallel, parallel);
        Task<MatrixItem>[] tasks = planned.Select(async item =>
        {
            await gate.WaitAsync(token);
            try
            {
                SessionRunResult result = await coordinator.RunAsync(item.Plan, item.Accepted, null, token);
                return new MatrixItem(item.Name, result, null);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                return new MatrixItem(item.Name, null, exception.Message);
            }
            finally { gate.Release(); }
        }).ToArray();

        MatrixItem[] results = await Task.WhenAll(tasks);
        Console.WriteLine("MATRIX RUN\n" + new string('─', 70));
        foreach (MatrixItem item in results)
        {
            if (item.Result is null) Console.WriteLine($"{item.Template,-24} ERROR     {item.Error}");
            else Console.WriteLine($"{item.Template,-24} {StatusText(item.Result.Session.Status),-16} {item.Result.Session.Id}");
        }
        MatrixItem? detailed = results.FirstOrDefault(x => x.Result is not null);
        if (detailed?.Result is not null) Console.WriteLine("\n" + reports.ToConsole(detailed.Result.Session));
        return results.All(x => x.Result is not null && x.Result.Session.Status == SessionStatus.Completed) ? 0 : 9;
    }

    private static bool ConfirmPlan(SessionPlan plan, string[] args)
    {
        Console.Error.WriteLine($"{DiagnosticText.Get("Report_Trust")}: {plan.TemplateTrust?.Status.ToString() ?? DiagnosticText.Get("Report_TrustLocal")} {plan.TemplateTrust?.Fingerprint}");
        Console.Error.WriteLine($"{plan.TemplateName}: {RiskText(plan.Security.Risk)}, SHA-256 {plan.TargetSha256}");
        foreach (var extension in plan.CollectorExtensions)
            Console.Error.WriteLine($"{extension.Manifest.Id}@{extension.Manifest.Version} [{extension.Manifest.Phase}] {string.Join(", ", extension.Manifest.Capabilities)} SHA-256 {extension.ManifestSha256}");
        foreach (SecurityFinding finding in plan.Security.Findings)
            Console.Error.WriteLine($"[{finding.Code}] {finding.Message}");
        if (plan.Security.IsBlocked || (plan.Security.RequiresConfirmation && !args.Contains("--allow-risk", StringComparer.OrdinalIgnoreCase)))
            throw DiagnosticText.SecurityError("SF0171");
        return plan.Security.RequiresConfirmation;
    }

    private static async Task<int> SessionAsync(string[] args, SessionStore store, ReportWriter reports, string dataDirectory, CancellationToken token)
    {
        if (args.Length < 2 || args[1].Equals("list", StringComparison.OrdinalIgnoreCase))
        {
            IReadOnlyList<SandboxSession> sessions = await store.LoadAsync(token);
            Console.WriteLine("ID                         TEMPLATE             STATUS             RISK       CLEANUP");
            foreach (SandboxSession s in sessions)
                Console.WriteLine($"{s.Id,-26} {s.TemplateId,-20} {StatusText(s.Status),-18} {RiskText(s.Risk),-10} {CleanupText(s.Cleanup)}");
            return 0;
        }
        if (args[1].Equals("show", StringComparison.OrdinalIgnoreCase) && args.Length >= 3)
        {
            SandboxSession? session = await store.FindAsync(args[2], token);
            if (session is null) return Unknown("session not found");
            Console.WriteLine(reports.ToConsole(session));
            return 0;
        }
        if (args[1].Equals("delete", StringComparison.OrdinalIgnoreCase) && args.Length >= 3)
        {
            SandboxSession? session = await store.FindAsync(args[2], token);
            if (session is null) return Unknown("session not found");
            await new CleanupService(store).DeleteSessionAsync(session.Id, token, args.Contains("--confirm-stopped", StringComparer.OrdinalIgnoreCase));
            Console.WriteLine(Text.Format("Sessions_Deleted", session.Id));
            return 0;
        }
        return Unknown("unsupported session command");
    }

    private static async Task<int> ReportAsync(string[] args, SessionStore store, ReportWriter reports, string dataDirectory, CancellationToken token)
    {
        if (args.Length < 2) return Unknown("report requires a session ID");
        SandboxSession? session = await store.FindAsync(args[1], token);
        if (session is null) return Unknown("session not found");
        string format = ReadOption(args, "--format") ?? "console";
        string directory = Path.Combine(dataDirectory, "reports", session.Id);
        Directory.CreateDirectory(directory);
        if (format.Equals("json", StringComparison.OrdinalIgnoreCase))
            Console.WriteLine(await reports.WriteJsonAsync(session, Path.Combine(directory, "report.json"), token));
        else if (format.Equals("html", StringComparison.OrdinalIgnoreCase))
            Console.WriteLine(await reports.WriteHtmlAsync(session, Path.Combine(directory, "report.html"), token));
        else Console.WriteLine(reports.ToConsole(session));
        return 0;
    }

    private static async Task<int> RecoverAsync(SessionRecoveryService recovery, CancellationToken token)
    {
        RecoveryResult result = await recovery.RecoverAsync(token);
        Console.WriteLine(Text.Format("Recovery_Result", result.Inspected, result.Recovered, result.Orphaned, result.Failed));
        return result.Failed == 0 ? 0 : 9;
    }

    private static async Task<int> CleanupAsync(string[] args, CleanupService cleanup, CancellationToken token)
    {
        bool dry = args.Contains("--dry-run", StringComparer.OrdinalIgnoreCase);
        bool orphaned = args.Contains("--orphaned", StringComparer.OrdinalIgnoreCase);
        TimeSpan age = ParseAge(ReadOption(args, "--older-than") ?? "30d");
        CleanupResult result = await cleanup.CleanupAsync(age, orphaned, dry, token);
        foreach (CleanupCandidate candidate in result.Candidates)
            Console.WriteLine($"{candidate.SessionId}  {StatusText(candidate.Status),-10}  {FormatBytes(candidate.SizeBytes),10}  {candidate.WorkspacePath}");
        Console.WriteLine(dry
            ? Text.Format("Cleanup_Preview", result.Candidates.Count, FormatBytes(result.Candidates.Sum(x => x.SizeBytes)))
            : Text.Format("Cleanup_Result", result.CleanedCount, FormatBytes(result.ReclaimedBytes)));
        return 0;
    }

    private static async Task<int> CacheAsync(string[] args, CacheService cache, CancellationToken token)
    {
        string action = args.Length > 1 ? args[1].ToLowerInvariant() : "list";
        if (action == "list")
        {
            IReadOnlyList<CacheEntry> entries = await cache.ListAsync(token);
            Console.WriteLine("TYPE      SIZE         PATH");
            foreach (CacheEntry entry in entries) Console.WriteLine($"{entry.Type,-9} {FormatBytes(entry.SizeBytes),10}  {entry.Path}");
            return 0;
        }
        if (action == "clean")
        {
            string? type = args.Length > 2 && !args[2].StartsWith("--", StringComparison.Ordinal) ? args[2] : null;
            bool dryRun = args.Contains("--dry-run", StringComparer.OrdinalIgnoreCase);
            CacheCleanupResult result = await cache.CleanupAsync(type, dryRun, token);
            Console.WriteLine(Text.Format("Cache_Result", result.RemovedEntries, FormatBytes(result.ReclaimedBytes)));
            return 0;
        }
        return Unknown("unsupported cache command");
    }

    private static int TrustCommand(string[] args, TemplateTrustStore trust)
    {
        if (args.Length == 2 && args[1] == "list")
        {
            foreach (TrustedTemplateKey key in trust.List()) Console.WriteLine($"{key.Status} {key.Fingerprint}");
            return 0;
        }
        if (args.Length == 3 && args[1] == "fingerprint")
        {
            Console.WriteLine(TemplateTrustStore.Fingerprint(args[2]));
            return 0;
        }
        if (args.Length == 4 && args[1] == "keygen")
        {
            string password = ReadKeyPassword(DiagnosticText.Get("Trust_Password"));
            if (password != ReadKeyPassword(DiagnosticText.Get("Trust_RepeatPassword"))) throw new InvalidDataException(DiagnosticText.Get("SF0172"));
            Console.WriteLine(TemplateTrustStore.GenerateKeyPair(args[2], args[3], password));
            return 0;
        }
        if (args.Length == 5 && args[1] == "add" && args[3] == "--fingerprint")
        {
            trust.Add(args[2], args[4]);
            Console.WriteLine("Trusted " + args[4].ToUpperInvariant());
            return 0;
        }
        if (args.Length == 3 && args[1] == "revoke")
        {
            trust.Revoke(args[2]);
            Console.WriteLine("Revoked " + args[2].ToUpperInvariant());
            return 0;
        }
        return Unknown("trust list|fingerprint <public.pem>|keygen <private.pem> <public.pem>|add <public.pem> --fingerprint <sha256>|revoke <sha256>");
    }

    private static int TemplateCommand(string[] args, TemplatePackageService packages)
    {
        if (args.Length == 3 && args[1] == "inspect")
        {
            TemplateTrustInfo result = packages.Inspect(args[2]);
            Console.WriteLine($"{result.Status} {result.Fingerprint} — {result.Message}");
            return result.Status == TemplateTrustStatus.Modified ? 4 : 0;
        }
        if ((args.Length == 5 || (args.Length == 7 && args[5] == "--key")) && args[1] == "pack")
        {
            string? key = args.Length == 7 ? args[6] : null;
            packages.Pack(args[2], args[3], args[4], key, key is null ? null : ReadKeyPassword(DiagnosticText.Get("Trust_KeyPassword")));
            Console.WriteLine(DiagnosticText.Get("Trust_Created", args[4]));
            return 0;
        }
        return Unknown("template pack <root> <entry.yaml> <output.sftemplate> [--key <private.pem>] | template inspect <package>");
    }

    private static int CollectorCommand(string[] args, CollectorPackageService packages)
    {
        if (args.Length == 2 && args[1] == "list")
        {
            foreach (var info in packages.List()) Console.WriteLine($"{info.Manifest.Id} {info.Manifest.Version} {info.Status} {info.Fingerprint}");
            return 0;
        }
        if (args.Length == 3 && args[1] is "inspect" or "install")
        {
            var information = args[1] == "inspect" ? packages.Inspect(args[2]) : packages.Install(args[2]);
            Console.WriteLine(JsonSerializer.Serialize(information, new JsonSerializerOptions { WriteIndented = true, Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } }));
            return 0;
        }
        if ((args.Length == 4 || (args.Length == 6 && args[4] == "--key")) && args[1] == "pack")
        {
            string? key = args.Length == 6 ? args[5] : null;
            packages.Pack(args[2], args[3], key, key is null ? null : ReadKeyPassword(DiagnosticText.Get("Trust_KeyPassword")));
            Console.WriteLine(DiagnosticText.Get("Trust_Created", args[3]));
            return 0;
        }
        if (args.Length == 3 && args[1] == "remove")
        {
            packages.Remove(args[2]);
            return 0;
        }
        return Unknown("collector pack <manifest.json> <output.sfcollector> [--key <private.pem>] | inspect <package> | install <package> | list | remove <id>");
    }

    private static string ReadKeyPassword(string prompt)
    {
        if (Console.IsInputRedirected) throw new InvalidDataException(DiagnosticText.Get("SF0173"));
        Console.Error.Write(prompt);
        var buffer = new System.Text.StringBuilder();
        while (true)
        {
            ConsoleKeyInfo key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter) break;
            if (key.Key == ConsoleKey.Escape) throw new OperationCanceledException();
            if (key.Key == ConsoleKey.Backspace) { if (buffer.Length > 0) buffer.Length--; }
            else if (!char.IsControl(key.KeyChar)) buffer.Append(key.KeyChar);
        }
        Console.Error.WriteLine();
        return buffer.ToString();
    }

    private static async Task<int> UpdateAsync(string[] args, UpdateService updater, UpdateSettingsStore settingsStore, CancellationToken token)
    {
        string action = args.Length > 1 ? args[1].ToLowerInvariant() : "status";
        if (action == "verify-release")
        {
            if (args.Length != 5) return Unknown("update verify-release <archive> <release.json> <bundle.jsonl>");
            ReleaseMetadata metadata = await new ReleaseVerifier().VerifyAsync(args[2], args[3], args[4], null, token);
            Console.WriteLine($"OK: signed SandForge {metadata.Version} ({metadata.Commit}), SHA-256 {metadata.Sha256}");
            return 0;
        }
        if (action == "verify-package")
        {
            if (args.Length < 3) return Unknown("update verify-package <directory> [--version <version>]");
            await PackageVerifier.VerifyAsync(args[2], ReadOption(args, "--version") ?? CurrentVersion, token);
            Console.WriteLine("OK: package manifest");
            return 0;
        }
        UpdateSettings settings = await settingsStore.LoadAsync(token);
        if (action == "status")
        {
            Console.WriteLine($"{DiagnosticText.Get("Update_AutoCheck")}: {settings.AutoCheck}");
            Console.WriteLine($"{DiagnosticText.Get("Update_AutoApply")}: {settings.AutoApply}");
            Console.WriteLine($"{DiagnosticText.Get("Update_Channel")}: {settings.Channel}");
            Console.WriteLine($"{DiagnosticText.Get("Update_Interval")}: {settings.IntervalHours} h");
            Console.WriteLine($"GitHub {DiagnosticText.Get("Update_Repository")}: {settings.Repository}");
            return 0;
        }
        if (action == "check")
        {
            UpdateCheckResult check = await updater.CheckAsync(CurrentVersion, settings, token);
            await settingsStore.RecordCheckAsync(token);
            Console.WriteLine(check.Message);
            return check.IsUpdateAvailable ? 20 : 0;
        }
        if (action is "install" or "apply")
        {
            UpdateCheckResult check = await updater.CheckAsync(CurrentVersion, settings, token);
            await settingsStore.RecordCheckAsync(token);
            if (!check.IsUpdateAvailable) { Console.WriteLine(check.Message); return 0; }
            if (!args.Contains("--yes", StringComparer.OrdinalIgnoreCase))
            {
                Console.Write(DiagnosticText.Get("Update_InstallPrompt", check.LatestVersion));
                string? answer = Console.ReadLine();
                if (!string.Equals(answer, "y", StringComparison.OrdinalIgnoreCase) && !string.Equals(answer, "yes", StringComparison.OrdinalIgnoreCase)) return 0;
            }
            UpdateApplyResult apply = await updater.ApplyAsync(check, token);
            Console.WriteLine(apply.Message);
            return apply.Started ? 0 : 1;
        }
        if (action == "auto")
        {
            if (args.Length < 3) return Unknown("update auto requires on or off");
            bool enabled = args[2].Equals("on", StringComparison.OrdinalIgnoreCase);
            if (!enabled && !args[2].Equals("off", StringComparison.OrdinalIgnoreCase)) return Unknown("update auto requires on or off");
            settings = settings with
            {
                AutoCheck = enabled,
                AutoApply = enabled && args.Contains("--apply", StringComparer.OrdinalIgnoreCase)
            };
            await settingsStore.SaveAsync(settings, token);
            Console.WriteLine($"{DiagnosticText.Get("Update_AutoCheck")}: {settings.AutoCheck}; {DiagnosticText.Get("Update_AutoApply")}: {settings.AutoApply}.");
            return 0;
        }
        if (action == "channel")
        {
            string channel = args.Length > 2 ? args[2].ToLowerInvariant() : string.Empty;
            if (channel is not ("stable" or "preview")) return Unknown("update channel requires stable or preview");
            settings = settings with { Channel = channel };
            await settingsStore.SaveAsync(settings, token);
            Console.WriteLine($"{DiagnosticText.Get("Update_Channel")}: {settings.Channel}.");
            return 0;
        }
        return Unknown("unsupported update command");
    }

    private static async Task<int> SchemaAsync(
        string[] args,
        CompatibilityService compatibility,
        CancellationToken cancellationToken)
    {
        string action = args.Length > 1 ? args[1].ToLowerInvariant() : "list";
        if (action == "list")
        {
            Console.WriteLine(Text["Schema_Title"] + "\n" + new string('─', 92));
            Console.WriteLine($"{Text["Schema_Id"],-22} {Text["Schema_Current"],-9} {Text["Schema_Supported"],-14} {Text["Schema_Deprecated"],-12} {Text["Schema_Syntax"],-7} {Text["Schema_File"]}");
            foreach (ContractDescriptor contract in compatibility.ListContracts())
            {
                string supported = string.Join(',', contract.SupportedVersions);
                string deprecated = contract.DeprecatedVersions.Count == 0 ? "—" : string.Join(',', contract.DeprecatedVersions);
                Console.WriteLine($"{contract.Id,-22} {contract.CurrentVersion,-9} {supported,-14} {deprecated,-12} {contract.Syntax,-7} {contract.SchemaFile}");
            }
            return 0;
        }

        if (action is "describe" or "show")
        {
            if (args.Length < 3) return SchemaUsage();
            ContractDescriptor? contract = compatibility.FindContract(args[2]);
            if (contract is null)
            {
                Console.Error.WriteLine(Text.Format("Schema_UnknownContract", args[2]));
                return 4;
            }
            Console.WriteLine($"{Text["Schema_Id"]}: {contract.Id}");
            Console.WriteLine($"{Text["Schema_Current"]}: {contract.CurrentVersion}");
            Console.WriteLine($"{Text["Schema_Supported"]}: {string.Join(", ", contract.SupportedVersions)}");
            Console.WriteLine($"{Text["Schema_Deprecated"]}: {(contract.DeprecatedVersions.Count == 0 ? "—" : string.Join(", ", contract.DeprecatedVersions))}");
            Console.WriteLine($"{Text["Schema_Syntax"]}: {contract.Syntax}");
            Console.WriteLine($"{Text["Schema_File"]}: {contract.SchemaFile}");
            return 0;
        }

        if (action == "migrate")
        {
            string? requestedContract = ReadOption(args, "--contract");
            string? outputPath = ReadOption(args, "--output");
            if (args.Length != 7 || string.IsNullOrWhiteSpace(requestedContract) || string.IsNullOrWhiteSpace(outputPath))
            {
                Console.Error.WriteLine(DiagnosticText.Get("Migration_Usage"));
                return 2;
            }
            var result = await new ContractMigrationService(compatibility).MigrateAsync(args[2], outputPath, requestedContract, cancellationToken);
            Console.WriteLine(DiagnosticText.Get("Migration_Done", result.FromVersion, result.ToVersion, result.OutputPath));
            return 0;
        }

        if (action == "validate")
        {
            if (args.Length < 3) return SchemaUsage();
            string? requestedContract = ReadOption(args, "--contract");
            ContractValidationResult result = await compatibility.ValidateAsync(args[2], requestedContract, cancellationToken);
            Console.WriteLine(Text.Format("Schema_Detected", result.ContractId));
            Console.WriteLine(Text.Format("Schema_Version", result.DetectedVersion?.ToString(CultureInfo.InvariantCulture) ?? "—"));
            foreach (string warning in result.Warnings)
                Console.WriteLine(Text.Format("Schema_Warning", warning));
            foreach (string error in result.Errors)
                Console.Error.WriteLine(Text.Format("Schema_Error", error));
            Console.WriteLine(Text[result.IsValid ? "Schema_Valid" : "Schema_Invalid"]);
            return result.IsValid ? 0 : 4;
        }

        return SchemaUsage();
    }

    private static int SchemaUsage()
    {
        Console.Error.WriteLine(Text["Schema_Usage"]);
        return 2;
    }

    private static string? ReadOption(string[] args, string name)
    {
        int index = Array.FindIndex(args, x => x.Equals(name, StringComparison.OrdinalIgnoreCase));
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }

    private static int ReadIntOption(string[] args, string name, int fallback, int minimum, int maximum)
    {
        string? value = ReadOption(args, name);
        if (value is null) return fallback;
        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int result) || result < minimum || result > maximum)
            throw new InvalidDataException($"{name} must be between {minimum} and {maximum}.");
        return result;
    }

    private static string FindTemplate(string baseDirectory, string name)
    {
        string[] candidates =
        [
            Path.Combine(baseDirectory, "templates", name, "sandforge.yaml"),
            Path.GetFullPath(Path.Combine(baseDirectory, "..", "..", "..", "..", "..", "templates", name, "sandforge.yaml")),
            Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "templates", name, "sandforge.yaml"))
        ];
        return candidates.FirstOrDefault(File.Exists) ?? candidates[0];
    }

    private static TimeSpan ParseAge(string text)
    {
        text = text.Trim().ToLowerInvariant();
        if (text.EndsWith('d') && double.TryParse(text[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out double days)) return TimeSpan.FromDays(days);
        if (text.EndsWith('h') && double.TryParse(text[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out double hours)) return TimeSpan.FromHours(hours);
        throw new InvalidDataException("Age must be specified as 30d or 12h.");
    }

    private static int ExitCode(SessionStatus status) => status switch
    {
        SessionStatus.Completed => 0,
        SessionStatus.Partial => 9,
        SessionStatus.TimedOut => 11,
        _ => 10
    };

    private static string FormatBytes(long value)
    {
        string[] units = ["B", "KB", "MB", "GB"];
        double number = value;
        int index = 0;
        while (number >= 1024 && index < units.Length - 1) { number /= 1024; index++; }
        return $"{number.ToString("0.##", Text.Culture)} {units[index]}";
    }

    private static string StatusText(SessionStatus value) => Text.Status(value);
    private static string RiskText(RiskLevel value) => Text.Risk(value);
    private static string CleanupText(CleanupState value) => Text.Cleanup(value);

    private static int Unknown(string value)
    {
        Console.Error.WriteLine(Text.Format("Error_UnknownCommand", value));
        return 2;
    }

    private sealed record MatrixItem(string Template, SessionRunResult? Result, string? Error);
}
