# Changelog

## [0.8.0] - 2026-11-29

### Collector SDK v1
- Подписанные декларативные .sfcollector пакеты; явное доверие, отзыв и пере-проверка перед запуском.
- CLI collector pack/inspect/install/list/remove, discovery без загрузки host-кода.
- Allow-list гостевых шагов system-info, process-summary, service-summary с минимальными capabilities.
- Before/after/both, timeout, partial results, квоты; проверка пути, размера, SHA-256 и формы данных перед импортом.
- Два versioned JSON Schema, sample collector и шаблон в portable ZIP, RU/EN диагностика и Windows CI harness.
- Полная ручная проверка в Windows Sandbox остаётся открытой; хеши не подтверждают достоверность наблюдений из недоверенного guest.

## [0.7.0] - 2026-11-29

### Добавлено
- Общий RU/EN-каталог диагностик Core, Sandbox, trust, updater и schema; локализация guest bootstrap с UTF-8 BOM для Windows PowerShell 5.1.
- Команда schema migrate для template 1→2, config 1→2, report 0→1 (raw v0.3 и envelope v0.4); исходный документ не изменяется, результат проверяется до публикации.
- SQLite schema 3: последовательные транзакционные миграции, однократный импорт legacy index по SHA-256, сохранение SQLite при конфликтах, отказ от будущих схем.
- Исторические fixtures и отдельный CI job для миграций и RU/EN.

### Исправлено
- Exit code 7 больше не зависит от языка текста ошибки.
- Некорректная явная версия JSON-отчёта не принимается как legacy.
- Ошибка проверки подписи автообновления не блокирует открытие TUI.

### Ограничения
- Реальная приёмка Windows Sandbox остаётся ручной; сообщения Windows и сторонних инструментов сохраняются без перевода.

## [0.6.0] - 2026-11-29

### Добавлено
- Подписанные пакеты .sftemplate: ECDSA P-256/SHA-256, manifest всех YAML, fingerprint SPKI, явное доверие и постоянный локальный отзыв.
- CLI trust/template, безопасное превью, TUI trust и статус подписи в отчётах и SQLite.
- Release metadata v1 и GitHub Artifact Attestation из main; подпись проверяется до установки отдельно от checksum.
- Три новых versioned JSON-контракта, проверки изменённых и неподписанных пакетов, отзыв ключей и проверка release metadata.

### Ограничения
- Для проверки подписи релиза нужен официальный GitHub CLI и доступ к GitHub. См. docs/TRUST.md.
- Подпись не заменяет security policy; локальные YAML остаются неподписанными.
- Реальная приёмка Windows Sandbox и внешний security review остаются задачами roadmap.

## [0.5.1] - 2026-11-29

### Исправлено
- CLI, TUI и Matrix выполняют утверждённый план; риск выше Low требует явного подтверждения.
- Повторная проверка SHA-256 входных файлов, безопасные пути и проверки пересечений mounts.
- Общие квоты workspace и артефактов, маркировка частичного импорта.
- Блокировки активных сессий, recovery с учётом ошибок коллекторов и осторожная остановка клиента Sandbox.
- Проверка полного manifest, лимиты ZIP, блокировка параллельной установки, откат с восстановлением исходного набора файлов.
- Универсальный workflow выпуска, проверка номера версии и smoke-тест portable пакета.

### Ограничения
- Остановка клиентского процесса не доказывает уничтожение guest: при timeout workspace сохраняется.
- Цифровые подписи и долгосрочные schema migrations остаются задачами следующих версий.

## [0.5.0] - 2026-08-02

### Добавлено
- каталог публичных контрактов `schemas/catalog.json`;
- команды `sandforge schema list`, `schema describe` и `schema validate`;
- JSON Schema Draft 2020-12 для templates, config, reports, completion marker и package manifest;
- versioned JSON-отчёты с `schemaVersion`, `generatedAt` и `generatorVersion`;
- portable package manifest с относительными путями, размером и SHA-256 payload-файлов;
- поддержка legacy template schema `1` и report schema `0` с предупреждением;
- contract tests для текущих и устаревших форматов;
- compatibility policy и машинно-читаемые сведения о supported/deprecated versions;
- стабильный GitHub Release `v0.5.0` с Windows x64 ZIP и SHA-256 checksum.

### Изменено
- версия проекта повышена с `0.4.0-alpha` до стабильной `0.5.0`;
- неизвестные и неподдерживаемые версии схем блокируются до выполнения или импорта с exit code `4`;
- JSON property names и enum values публичных контрактов зафиксированы в lower camel case;
- release packaging теперь формирует и проверяет `manifest.json`.

### Документация
- README, английский обзор, команды, roadmap и compatibility policy синхронизированы с `0.5.0`;
- публичные issues обновлены с учётом завершённых работ и оставшихся задач перед `1.0.0`.

## [0.4.0-alpha] - 2026-08-01

### Добавлено
- полноценный keyboard-first TUI на Spectre.Console;
- dashboard состояния Windows Sandbox и последних сессий;
- мастер запуска с выбором шаблона и предварительным security plan;
- live-статусы подготовки, запуска, выполнения и импорта collectors;
- интерактивные экраны сессий, отчётов, recovery, cleanup, cache и updates;
- общий ресурсный слой локализации для CLI, TUI и отчётов;
- английские ресурсы и режимы `ui.language: ru|en|auto`;
- CI-тест, проверяющий parity обязательных ключей RU/EN.

### Изменено
- запуск без аргументов открывает TUI, а существующие CLI-команды сохранены без изменений сценария вызова;
- console и HTML reports используют выбранный язык;
- JSON report сохраняет код языка вместе с данными сессии;
- прогресс сессии передаётся language-neutral событиями `SessionProgress`;
- версия проекта повышена до `0.4.0-alpha`.

## [0.3.0-alpha] - 2026-08-01

### Добавлено
- безопасные `extends` и `includes` для schemaVersion 2;
- package и local installer provisioning внутри guest;
- Matrix Runner с ограничением параллелизма;
- отдельный managed cache с quota;
- команды `update check/install/auto/channel`;
- GitHub Releases updater с SHA-256, безопасной распаковкой и rollback;
- документация `UPDATES`, `PROVISIONING`, `MATRIX`, `CACHE`.

### Изменено
- версия проекта повышена до `0.3.0-alpha`;
- built-in templates переведены на наследование от общего безопасного base;
- release workflow публикует package и checksum, совместимые с updater.

## [0.2.0-alpha] — 2026-08-01

### Добавлено

- SQLite SessionStore и таблица миграций ([#2](https://github.com/Onmaynec/SandForge/issues/2));
- автоматический перенос истории из `sessions/index.json`;
- команда `test-installer` и шаблон `installer-test` ([#5](https://github.com/Onmaynec/SandForge/issues/5));
- process, installed-app, file, registry, service и scheduled-task collectors ([#3](https://github.com/Onmaynec/SandForge/issues/3), [#4](https://github.com/Onmaynec/SandForge/issues/4));
- before/after JSON-diff внутри guest;
- отображение collector results в console/JSON/HTML;
- команды `recover` и `cleanup` с dry-run ([#6](https://github.com/Onmaynec/SandForge/issues/6));
- русская документация, CLI и отчёты по умолчанию ([#7](https://github.com/Onmaynec/SandForge/issues/7));
- тесты SQLite, recovery, collector payload и cleanup;
- проверка workspace path перед очисткой или удалением;
- независимое выполнение collectors и импорт частичных результатов при timeout.

### Изменено

- `README.md` стал основной русской документацией;
- локальная история перенесена с JSON на SQLite;
- версия CLI обновлена до `0.2.0-alpha`.

## [0.1.0-alpha] — 2026-08-01

- архитектурное ядро и доменные контракты;
- безопасный Template Engine;
- Session Planner и Security Policy Engine;
- workspace, `.wsb` и guest bootstrap;
- completion marker, SHA-256 и импорт user-output;
- CLI, отчёты, тесты и GitHub Actions.
