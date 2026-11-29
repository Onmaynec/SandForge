# Collector SDK v1 (SandForge 0.8.0)

SDK v1 — декларативный набор гостевых операций, а не API загрузки DLL, PowerShell-скриптов или произвольных исполняемых модулей. Хост проверяет пакет и строит план; штатный read-only bootstrap Windows Sandbox запускает фиксированный исполнитель. У стороннего пакета нет доступа к host API, ключам, переменным среды, файловой системе или сети хоста. Опции изоляции уже выбранного пользователем шаблона не модифицируются.

## Быстрый старт

Пример [sdk-system](../samples/collectors/system/collector-manifest.json) и [шаблон](../samples/collectors/system/sandforge.yaml) включены в win-x64 ZIP. Манифест можно изменить и подписать своим ключом. Доверие по умолчанию отсутствует; ключи проекта и приватные ключи авторов не включены.

```powershell
sandforge schema validate samples/collectors/system/collector-manifest.json --contract collector-manifest
sandforge trust keygen collector-private.pem collector-public.pem
sandforge trust fingerprint collector-public.pem
# Проверьте fingerprint по независимому доверенному каналу.
sandforge trust add collector-public.pem --fingerprint <SHA256>
sandforge collector pack samples/collectors/system/collector-manifest.json system.sfcollector --key collector-private.pem
sandforge collector inspect system.sfcollector
sandforge collector install system.sfcollector
sandforge collector list
sandforge run C:\path\app.exe --template samples/collectors/system/sandforge.yaml
```

Никогда не передавайте приватный ключ или пароль вместе с пакетом. Ввод пароля — интерактивный. Используется общий локальный trust store с шаблонами; добавление ключа разрешает оба вида подписанных пакетов. Для отзыва: `sandforge trust revoke <SHA256>`. Удалить расширение: `sandforge collector remove sdk-system`. Для обновления сначала изучите новый пакет и явно удалите старую версию; установка не перезаписывает другой пакет. Действующий план повторно сверяется с установленным подписанным манифестом перед запуском.

## Контракт пакета

ZIP `.sfcollector` содержит **ровно** `manifest.json` и, для подписанного пакета, `signature.json`. Дополнительные записи, дубликаты и пути запрещены. Размер архива ≤64 KiB, манифест ≤32 KiB, подпись ≤4 KiB. Подпись ECDSA P-256/SHA-256 покрывает точные байты манифеста, включая `product: SandForge` и `kind: collector` (отдельный домен). Формат подписи совпадает с [template-signature v1](../schemas/template-signature.schema.json). Unsigned/untrusted доступны для inspect, но не install/run. Изменённая подпись отвергается. Автоматическое обнаружение ограничено `data/collectors/*.sfcollector`, без загрузки host-кода и без рекурсивного поиска.

[collector-manifest v1](../schemas/collector-manifest.schema.json) описывает все поля и допустимые версии. ID — lowercase `sdk-*`; версия пакета — числовая major.minor.patch; ID шагов уникальны. Возможности должны точно соответствовать используемым шагам (никаких лишних разрешений):

| Тип шага | Capability | Поля результата кроме stepId |
|---|---|---|
| system-info | guest.system.read | version, build, architecture |
| process-summary | guest.processes.read | processId, name |
| service-summary | guest.services.read | name, status |

Произвольные пути, параметры команд, hostname, командные строки процессов, переменные среды, shell, сетевые запросы, расширение прав и чтение host mounts отсутствуют в SDK. Неизвестный ID или шаг блокирует запуск/пакет. Новые типы требуют обновления штатного исполнителя и документации.

## Жизненный цикл и квоты

1. Планирование: разрешить ID из `artifacts.collectors`, проверить подпись, текущий trust, контракт; зафиксировать манифест и его SHA-256 в private metadata.
2. Подготовка: перепроверить пакет/ключ перед стартом; guest получает только безопасные декларации и хеш манифеста через read-only bootstrap.
3. Before: после provisioning, до запуска цели. After: после завершения цели, перед completion marker. `both` выполняет обе фазы независимо.
4. Каждый этап исполняется отдельным PowerShell job с `Wait-Job -Timeout`; уже полученные записи сохраняются при timeout или ошибке следующего шага, очистка job — best effort. Отмена сессии использует существующую модель остановки sandbox; незавершённые записи не импортируются. Общий таймаут сессии ограничивает и SDK.
5. Импорт: принимаются только фазы из private plan, результат проверяется до копирования; recovery использует тот же план.

Лимиты: до 8 расширений на сессию, до 8 шагов на расширение, 1–30 секунд на фазу, 1–1000 записей, 1 KiB–1 MiB JSON payload на фазу. При превышении item/byte бюджета результат обрезается с `QUOTA_EXCEEDED`. Общие workspace/artifact квоты продолжают действовать. Это логические лимиты, а не Windows filesystem quota.

## Контракт результата

[collector-result v1](../schemas/collector-result.schema.json). Гостевой результат лежит в `output/.sandforge/sdk/<id>/<phase>/` и содержит два файла:

- `items.json` — массив объектов определённой формы, UTF-8 без BOM.
- `result.json` — schemaVersion, ID, версия, manifestSha256, phase, status, errorCode, itemCount и ровно один дескриптор файла (путь `items.json`, размер, SHA-256). Receipt записывается последним атомарным переименованием.

`completed`: errorCode=null; `partial`: получена минимум одна строка и есть ошибка; `failed`: нет строк и есть ошибка. Стабильные коды: TIMEOUT, STEP_FAILED, QUOTA_EXCEEDED. Хост отклоняет отсутствующие, лишние, несоответствующие приватному плану и повреждённые файлы, проверяет точный путь, reparse points, типы полей, длину, число записей и SHA-256. Копируются только проверенные байты; SDK-пути не переимпортируются как user-output или обычные collectors. Отсутствующий/невалидный результат отмечается ошибкой, валидные другие коллекторы сохраняются. В отчёте `sdk-system:before` и `sdk-system:after` — отдельные записи, файлы в `artifacts/collectors/sdk/<id>/<phase>/`.

SHA-256 доказывает согласованность байтов, **не достоверность наблюдений**. Цель внутри гостя может подделать и данные, и receipt. SDK не является антивирусом, форензик-границей или гарантией полной регистрации событий; доверие к ключу также не гарантирует достоверность guest.

## Проверка и совместимость

`dotnet test SandForge.sln -c Release --filter FullyQualifiedName~CollectorSdkTests` — тесты trust, строгих контрактов, квот, инъекций путей/формы данных и импорта, генерации bootstrap, изолированный CI harness фиксированного system-info worker без запуска целевого приложения или shutdown. Полный интерактивный запуск примера требует Windows с Windows Sandbox и остаётся ручным acceptance test.

SDK v1 регистрируется в каталоге публичных контрактов. Неизвестные версии отклоняются. Несовместимое изменение требует новой версии схемы; поддержка и депрекация по [compatibility policy](COMPATIBILITY.md). Публикуйте только декларативный пакет, открытый ключ, fingerprint по независимому каналу и документацию. CLI не устанавливает пакеты из сети автоматически и не добавляет ключи самостоятельно.
