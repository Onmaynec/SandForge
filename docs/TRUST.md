# Модель доверия SandForge 0.8.0

Подпись подтверждает происхождение и целостность, а не безопасность содержимого. Даже доверенный шаблон проходит обычную security policy и требует подтверждения рисков. Локальные YAML остаются доступными как явно выбранные пользователем файлы без подписи.

## Создание и обмен подписанными шаблонами

    sandforge trust keygen author-private.pem author-public.pem
    sandforge trust fingerprint author-public.pem
    sandforge template pack templates/minimal sandforge.yaml minimal.sftemplate --key author-private.pem
    sandforge template inspect minimal.sftemplate

Приватный ECDSA P-256 ключ хранится в зашифрованном PKCS#8 (AES-256-CBC, PBKDF2 SHA-256, 600 000 итераций); пароль вводится скрыто, не через аргументы. Не распространяйте private.pem, храните его и пароль отдельно, резервные копии защищайте. Для пакета выбирайте корень, включающий все extends/includes. В архив включаются только YAML, максимум 256 файлов и 16 MiB, без ссылок, бинарников и внешних локальных установщиков.

Получатель сверяет полный SHA-256 отпечаток публичного SPKI-ключа независимым каналом до добавления:

    sandforge trust add author-public.pem --fingerprint <64-hex-fingerprint>
    sandforge trust list
    sandforge template inspect minimal.sftemplate
    sandforge run Application.exe --template minimal.sftemplate

| Статус | Значение | Запуск пакета |
|---|---|---|
| Trusted | Подпись действительна, ключ явно доверен | По обычной security policy |
| Untrusted | Подпись действительна, ключ не добавлен | Нет |
| Unsigned | Подпись отсутствует | Нет |
| Modified | Повреждение, нарушение manifest или подписи | Нет |
| Revoked | Подпись действительна, ключ отозван локально | Нет |

Команда template inspect показывает статус, fingerprint и ограниченное экранированное превью точки входа без выполнения YAML. TUI «Доверие к шаблонам» показывает ключи и позволяет проверить пакет; доверенные пакеты в каталогах templates доступны в мастере запуска. Статус на момент запуска хранится в SQLite и отчётах. Неподписанные пакеты можно создать без --key для просмотра, но запуск невозможен.

Ротация: сгенерируйте новую пару, сообщите новый fingerprint по независимому каналу, добавьте новый публичный ключ и переподпишите пакеты. Отзовите старый ключ на каждом клиенте:

    sandforge trust revoke <старый-64-hex-fingerprint>

Отзыв сохраняется локально в data/trust/keys.json (или LocalAppData), повторное добавление отозванного fingerprint запрещено. Это локальная модель доверия, не глобальная PKI или сетевой список отзыва. Защищайте локальный профиль пользователя.

## Формат v1

ZIP с расширением .sftemplate: manifest.json, signature.json (необязателен для просмотра), templates/ с файлами. Подписываются точные байты UTF-8 manifest посредством ECDSA P-256 / SHA-256, P1363 (64 байта), публичный SPKI и подпись в base64. Manifest содержит entryPoint, размеры и хеши всего YAML payload. Контракты: [template-package](../schemas/template-package.schema.json), [template-signature](../schemas/template-signature.schema.json), [release-metadata](../schemas/release-metadata.schema.json). Проверка schema сама по себе не проверяет криптографию.

## Релизы

Release workflow из main официального репозитория создаёт подписанную [GitHub Artifact Attestation](https://docs.github.com/en/actions/security-for-github-actions/using-artifact-attestations), без постоянного приватного ключа. Метаданные v1 связывают ZIP, размер, SHA-256, версию, runtime, commit и репозиторий. Проверка требует происхождения из Onmaynec/SandForge (неизменяемый ID 1319128332), workflow release.yml, refs/heads/main, GitHub-hosted runner и commit из metadata. Для установки нужен актуальный официальный GitHub CLI в Program Files/GitHub CLI и авторизация через gh auth login. При отсутствии/ошибке verifier обновление отклоняется.

Для перехода с 0.5.x не используйте старый updater как подтверждение подписи: сначала скачайте четыре assets и проверьте подпись независимо, до распаковки. Пример (PowerShell):

    $zip = 'SandForge-0.8.0-win-x64.zip'
    $m = Get-Content "$zip.release.json" -Raw | ConvertFrom-Json
    $id = gh attestation verify "$zip.release.json" --bundle "$zip.bundle.jsonl" --repo Onmaynec/SandForge --signer-workflow Onmaynec/SandForge/.github/workflows/release.yml --source-ref refs/heads/main --source-digest $m.commit --deny-self-hosted-runners --format json --jq '.[].verificationResult.signature.certificate.sourceRepositoryIdentifier'
    if ($LASTEXITCODE -ne 0 -or @($id).Count -eq 0 -or @($id | Where-Object { $_ -ne '1319128332' }).Count -gt 0) { throw 'Attestation failed' }
    if ($m.schemaVersion -ne 1 -or $m.product -ne 'SandForge' -or $m.repository -ne 'Onmaynec/SandForge' -or $m.version -ne '0.8.0' -or $m.runtimeIdentifier -ne 'win-x64' -or $m.artifact -ne $zip -or $m.size -ne (Get-Item $zip).Length -or $m.sha256 -ne (Get-FileHash $zip -Algorithm SHA256).Hash) { throw 'Metadata mismatch' }

В установленной версии 0.6.0+ используйте sandforge update verify-release <zip> <release.json> <bundle.jsonl>; команда проверяет подпись и архив, не устанавливает его. Updater дополнительно проверяет checksum и внутренний manifest, затем применяет staging/backup/rollback. Проверка требует сети для доверенных корней GitHub CLI. GitHub attestation не является Windows Authenticode; SmartScreen может предупреждать о неподписанном EXE.

## Collector SDK

Подписанные .sfcollector пакеты используют тот же локальный trust store; добавление ключа разрешает подписанные шаблоны и декларативные коллекторы. SDK не загружает исполняемые модули. См. [COLLECTOR_SDK.md](COLLECTOR_SDK.md).
