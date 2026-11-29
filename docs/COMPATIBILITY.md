# Контракты совместимости SandForge 0.8.0

| Контракт | Текущая версия | Читаемые версии | Deprecated |
|---|---:|---|---|
| template | 2 | 1, 2 | 1 |
| config | 2 | 1, 2 | 1 |
| report | 1 | 0, 1 | 0 |
| completion-marker | 1 | 1 | — |
| package-manifest | 1 | 1 | — |
| template-package | 1 | 1 | — |
| template-signature | 1 | 1 | — |
| collector-manifest | 1 | 1 | — |
| collector-result | 1 | 1 | — |
| release-metadata | 1 | 1 | — |

Машинно-читаемый каталог: [schemas/catalog.json](../schemas/catalog.json). JSON Schema описывает **текущий** формат, runtime также читает явно перечисленные исторические форматы. Структурная проверка schema не заменяет security policy, проверку файловых хешей и криптографическую проверку подписей.

## Миграции

    sandforge schema list
    sandforge schema describe template
    sandforge schema validate old.json --contract report
    sandforge schema migrate old-config.json --contract config --output new-config.json
    sandforge schema migrate old.yaml --contract template --output new.yaml
    sandforge schema migrate old-report.json --contract report --output new-report.json

Команда пишет только новый файл (существующий выход отклоняется). Исходник не изменяется. Временная копия проверяется до преобразования, результат — до атомарной публикации. Лимит 16 MiB на документ. Отсутствующие/неподдерживаемые версии не считаются legacy, кроме исторических raw/envelope reports и YAML с неявной версией 1.

- template 1→2: изменяет объявление schemaVersion; выход должен находиться в каталоге исходника, чтобы не менять пути extends/includes. Подписанные пакеты не мигрируются: сначала распакуйте и проверьте, затем создайте и подпишите новый пакет.
- config 1→2: добавляет отсутствующие cache/updates; autoApply=false, channel=stable. Существующие настройки сохраняются.
- report 0→1: читает raw PascalCase v0.3 и envelope Language/Session v0.4, включая числовые enum, записывает lower camel case и enum-строки. Исходный язык сохраняется (для raw — ru, как исторический writer). generatedAt и generatorVersion относятся к созданию **мигрированной копии**, не к историческому времени генерации. Время сессии остаётся исходным, дополнительные поля сохраняются.
- JSON с неизвестными дополнительными полями в config/report текущей версии читается и сохраняется при миграции. Неизвестные версии схем и недопустимые известные значения блокируются. Подписанные/проверяемые manifest и signature contracts остаются строгими; нельзя игнорировать неизвестные поля или менять подписанные байты.

Коды команды: 0 — успех, 2 — неверное использование, 3 — файл не найден, 4 — несовместимость/ошибка валидации. Система не мигрирует файлы пользователей автоматически. SQLite миграции описаны в [STORAGE.md](STORAGE.md).

## Политика поддержки

До 1.0.0 форматы могут эволюционировать, но каждое изменение версии регистрируется в catalog, имеет миграцию либо явное обоснование невозможности и fixtures. После 1.0.0 несовместимое изменение требует major release. Устаревшая версия сохраняется не менее двух minor-релизов и 180 дней после публичного объявления deprecated; удаление только в следующем major release после обоих сроков. Объявление содержит версию удаления, команду миграции, changelog и критерии тестирования. Старая схема не удаляется из исторической документации. Код не принимает будущую schema version молча.

Machine-readable domain/error codes, имена известных JSON полей и значения enum стабильны. Локализуются человекочитаемые сообщения, не коды. Исторические fixtures (включая реальные config/template/SQLite DDL из ранних коммитов) проверяет отдельный CI job. Реальная ручная приёмка Windows Sandbox остаётся в roadmap.

Подписанные метаданные релиза появились в 0.6.0: см. [TRUST.md](TRUST.md). Политику совместимости и её приёмку отслеживает [#14](https://github.com/Onmaynec/SandForge/issues/14).
