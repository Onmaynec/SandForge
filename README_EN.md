# SandForge

> Forge disposable Windows environments.

The primary project documentation is maintained in Russian: [README.md](README.md).

SandForge `0.8.0` is a .NET 8 manager for reproducible Windows Sandbox sessions. It includes a keyboard-first Spectre.Console TUI, security-plan preview, safe templates, SHA-256 verification, SQLite history, installer before/after collectors, recovery, managed cache, GitHub Release updates, offline reports and explicit compatibility contracts for public file formats.

The stable Windows x64 package is available in [GitHub Release v0.8.0](../../releases/tag/v0.8.0) together with a SHA-256 checksum, signed release metadata and a Sigstore bundle. See [trust model](docs/TRUST.md) for verification and template signing.

```powershell
sandforge
```

Running without arguments opens the interactive dashboard. CLI commands remain available:

```powershell
sandforge doctor
sandforge run .\Application.exe
sandforge test-installer .\Setup.exe
sandforge matrix run .\Application.exe --templates minimal,isolated-analysis
sandforge session list
sandforge report <session-id> --format html
sandforge schema list
sandforge schema describe template
sandforge schema validate .\templates\minimal\sandforge.yaml
sandforge recover
sandforge cleanup --dry-run --older-than 30d
```

SandForge 0.8.0 adds the declarative signed [Collector SDK](docs/COLLECTOR_SDK.md): before/after guest queries, explicit trust, typed capabilities, per-phase quotas and verified result import. No arbitrary plug-in or host code loading.

SandForge registers versioned contracts for templates, configuration, JSON reports, completion markers and portable package manifests. Unsupported schema versions are rejected before execution or import.

Set the UI language in `sandforge.json`:

```json
{
  "ui": {
    "language": "en"
  }
}
```

Supported values are `ru`, `en` and `auto`. You can also set `SANDFORGE_LANGUAGE=en` for a temporary override.

See [docs/COMPATIBILITY.md](docs/COMPATIBILITY.md), [docs/COMMANDS.md](docs/COMMANDS.md), [docs/TUI.md](docs/TUI.md), [docs/LOCALIZATION.md](docs/LOCALIZATION.md) and the Russian README for the complete command and security reference.
