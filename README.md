<p align="center">
  <img src="assets/logo.svg" alt="SandForge" width="720">
</p>

<p align="center">
  <a href="../../actions/workflows/build.yml"><img alt="Сборка" src="https://img.shields.io/github/actions/workflow/status/Onmaynec/SandForge/build.yml?branch=main&label=сборка"></a>
  <a href="../../actions/workflows/test.yml"><img alt="Тесты" src="https://img.shields.io/github/actions/workflow/status/Onmaynec/SandForge/test.yml?branch=main&label=тесты"></a>
  <a href="../../releases/tag/v0.8.0"><img alt="Версия" src="https://img.shields.io/badge/версия-0.8.0-2ea44f"></a>
  <img alt=".NET 8" src="https://img.shields.io/badge/.NET-8.0-512BD4">
  <img alt="Windows" src="https://img.shields.io/badge/Windows-10%20%7C%2011-0078D4">
  <a href="LICENSE"><img alt="MIT" src="https://img.shields.io/badge/лицензия-MIT-green"></a>
</p>

# SandForge

> **Создавай, запускай и анализируй одноразовые Windows-окружения.**

**SandForge** — .NET 8 менеджер воспроизводимых сессий **Windows Sandbox**. Он копирует цель в отдельный workspace, применяет ограниченный YAML-шаблон, показывает security plan, запускает guest, собирает разрешённые результаты и формирует автономные отчёты.

🌐 English: [README_EN.md](README_EN.md)

## 📌 Текущая версия

**`0.8.0` — Collector SDK v1: подписанные расширения сбора данных.**

- Декларативные .sfcollector пакеты, гостевые before/after collectors, минимальные capabilities.
- Квоты, таймауты и проверка результата до импорта; без загрузки host-кода.
- [Документация и пример Collector SDK](docs/COLLECTOR_SDK.md).

**Сохранены локализация и миграции 0.7.0.**

- подписанные пакеты .sftemplate, fingerprint, локальное доверие и отзыв ключей;
- release metadata с GitHub Artifact Attestation, проверка до обновления;
- trust status в CLI, TUI и отчётах. Подробнее: [Модель доверия](docs/TRUST.md).

**Сохранены исправления безопасности 0.5.1 и цифровые подписи 0.6.0.**

- единый утверждённый план запуска и явный `--allow-risk` для CLI/Matrix;
- повторная проверка хешей входных файлов, квоты и защита путей;
- проверка полного manifest пакета, блокировка параллельного обновления и строгий rollback;
- сохранение workspace при неподтверждённой остановке Sandbox, блокировки сессий и recovery.

- 📚 каталог публичных контрактов в `schemas/catalog.json`;
- ✅ команды `sandforge schema list|describe|validate`;
- 🧩 JSON Schema Draft 2020-12 для config, templates, reports, completion marker и package manifest;
- 🧾 versioned JSON-отчёты с `schemaVersion`, `generatedAt` и `generatorVersion`;
- 📦 portable package manifest с относительными путями, размерами и SHA-256;
- ⚠️ явная поддержка deprecated-версий и блокировка неизвестных схем до выполнения;
- 🧪 contract tests для текущих и legacy-форматов;
- 🌐 RU/EN CLI, TUI и отчёты.

Возможности предыдущих версий сохранены:

- keyboard-first TUI на Spectre.Console;
- security plan и подтверждение ослабления изоляции;
- безопасные `extends/includes` для шаблонов;
- package и local installer provisioning внутри guest;
- Matrix Runner;
- managed cache с квотами;
- обновления через GitHub Releases с SHA-256, Zip Slip protection, backup и rollback;
- SQLite-история с recovery и безопасной очисткой;
- process, installed-app, file, registry, service и scheduled-task collectors;
- console, JSON и автономные HTML reports.

## 📥 Релиз

Стабильная сборка Windows x64 доступна на странице [GitHub Release v0.8.0](../../releases/tag/v0.8.0):

- `SandForge-0.8.0-win-x64.zip`;
- `SandForge-0.8.0-win-x64.zip.sha256`;
- SandForge-0.8.0-win-x64.zip.release.json;
- SandForge-0.8.0-win-x64.zip.bundle.jsonl.

Перед запуском проверьте цифровую подпись и SHA-256 согласно [инструкции доверия](docs/TRUST.md).

## 🚀 Быстрый старт

```powershell
sandforge
```

Без аргументов открывается TUI. Для автоматизации доступны CLI-команды:

```powershell
sandforge doctor
sandforge run .\Application.exe
sandforge test-installer .\Setup.exe
sandforge matrix run .\Application.exe --templates minimal,isolated-analysis
sandforge session list
sandforge report <session-id> --format html
sandforge schema list
sandforge schema migrate old.json --contract config --output migrated.json
sandforge schema validate .\templates\minimal\sandforge.yaml
sandforge recover
sandforge cleanup --dry-run --older-than 30d
sandforge cache list
sandforge update check
```

## 🖥️ TUI

Главный экран показывает состояние Windows Sandbox, SQLite, каталог данных, язык интерфейса и последние сессии.

Мастер запуска:

1. проверяет целевой файл;
2. предлагает доступные шаблоны;
3. вычисляет SHA-256 и строит план;
4. показывает network, clipboard, mounts, timeout, collectors и findings;
5. блокирует запрещённый план;
6. требует подтверждения для High/Critical risk, сети, clipboard или writable mounts;
7. показывает стадии подготовки, запуска, выполнения и импорта;
8. предлагает создать HTML/JSON report.

Подробнее: [docs/TUI.md](docs/TUI.md).

## 🌐 Язык

В `sandforge.json`:

```json
{
  "ui": {
    "language": "ru"
  }
}
```

Значения: `ru`, `en`, `auto`. Временное переопределение:

```powershell
$env:SANDFORGE_LANGUAGE = 'en'
sandforge
```

Подробнее: [docs/LOCALIZATION.md](docs/LOCALIZATION.md).

## 🧩 Шаблоны

```yaml
schemaVersion: 2
extends: "../common/base.yaml"
metadata:
  name: build-test
  displayName: Build test
sandbox:
  network: enabled
provisioning:
  failurePolicy: stop
  packages:
    - id: Microsoft.DotNet.SDK.8
      version: "8.0.0"
      source: winget
cache:
  enabled: true
  maximumSizeMb: 2048
  types:
    - nuget
```

Ссылки `extends/includes` разрешаются только внутри доверенного корня `templates`; циклы и path traversal блокируются.

Проверка шаблона без запуска:

```powershell
sandforge schema describe template
sandforge schema validate .\templates\minimal\sandforge.yaml
```

## 🔄 Совместимость форматов

| Контракт | Текущая версия | Поддерживаемые | Устаревшие |
|---|---:|---|---|
| `template` | 2 | 1, 2 | 1 |
| `config` | 2 | 2 | — |
| `report` | 1 | 0, 1 | 0 |
| `completion-marker` | 1 | 1 | — |
| `package-manifest` | 1 | 1 | — |

Неизвестная или неподдерживаемая версия отклоняется до выполнения или импорта с exit code `4`. Подробности: [docs/COMPATIBILITY.md](docs/COMPATIBILITY.md).

## 🔐 Безопасность по умолчанию

| Параметр | Значение |
|---|---|
| Сеть | `Disabled` |
| Буфер обмена | `Disabled` |
| Входные данные | копия в session workspace |
| Host mounts | только явно заданные |
| Output | отдельная пустая папка |
| Timeout | обязателен |
| Артефакты | не открываются автоматически |
| Критические mounts | блокируются |

> [!WARNING]
> Windows Sandbox уменьшает риск, но не является абсолютной защитой от вредоносного ПО. Не запускайте экспортированные исполняемые артефакты без отдельной проверки.

## 🧱 Архитектура

```mermaid
flowchart LR
  T[Template YAML] --> P[SessionPlan + SHA-256]
  P --> S[Security Policy]
  S --> W[Workspace]
  W --> B[Windows Sandbox]
  B --> C[Before/After collectors]
  C --> A[Artifact import]
  A --> DB[(SQLite)]
  DB --> R[TUI / Console / JSON / HTML]
```

| Проект | Ответственность |
|---|---|
| `SandForge.Domain` | language-neutral модели, статусы и compatibility contracts |
| `SandForge.Core` | шаблоны, планирование, schema validation, storage, recovery, cleanup, updates |
| `SandForge.Sandbox` | `.wsb`, guest bootstrap и collectors |
| `SandForge.Reporting` | RU/EN resources и console/JSON/HTML reports |
| `SandForge.Cli` | CLI и Spectre.Console TUI |

## 📚 Документация

- [Команды](docs/COMMANDS.md)
- [Compatibility policy](docs/COMPATIBILITY.md)
- [TUI](docs/TUI.md)
- [Локализация](docs/LOCALIZATION.md)
- [Шаблоны](docs/TEMPLATES.md)
- [Provisioning](docs/PROVISIONING.md)
- [Matrix Runner](docs/MATRIX.md)
- [Managed cache](docs/CACHE.md)
- [Обновления](docs/UPDATES.md)
- [Коллекторы](docs/COLLECTORS.md)
- [SQLite и миграции](docs/STORAGE.md)
- [Восстановление и очистка](docs/RECOVERY.md)
- [Модель безопасности](docs/SECURITY.md)
- [Roadmap](docs/ROADMAP.md)

## 🛠️ Сборка

Требования: Windows 10/11 x64 и .NET 8 SDK.

```powershell
dotnet restore
dotnet build SandForge.sln -c Release
dotnet test SandForge.sln -c Release
dotnet run --project src/SandForge.Cli -- --help
```

Portable ZIP:

```powershell
.\scripts\package.ps1 -Version 0.8.0
```

## ⚠️ Ограничения 0.8.0

- остановка клиента Sandbox выполняется по принадлежащему сессии дескриптору процесса; невозможность подтвердить уничтожение guest требует ручной проверки;
- квота workspace проверяется до запуска, периодически во время работы и при импорте; это не файловая квота ОС и не гарантирует предотвращение любого кратковременного переполнения диска;

- публичные file-format contracts зафиксированы, но долгосрочные гарантии совместимости окончательно вступят в силу после `1.0.0`;
- collectors отражают только guest-систему; недоверенный guest может подделать данные и SHA-256;
- file snapshot ограничен первыми 50 000 файлами выбранных каталогов;
- registry snapshot охватывает выбранные Run/Uninstall-разделы;
- драйверы, обязательная перезагрузка и kernel-level изменения могут не поддерживаться Sandbox;
- включение сети, clipboard или writable mounts уменьшает изоляцию;
- диагностика SandForge использует RU/EN; тексты Windows, сторонних инструментов и ранее сохранённых отчётов остаются исходными;
- для проверки подписи релиза требуется официальный GitHub CLI; подпись не гарантирует безопасность содержимого и не является Authenticode.

## 🤝 Участие и безопасность

Правила: [CONTRIBUTING.md](CONTRIBUTING.md). Уязвимости: [SECURITY.md](SECURITY.md). Публичный backlog ведётся в [GitHub Issues](../../issues).

## 📄 Лицензия

MIT — [LICENSE](LICENSE).
