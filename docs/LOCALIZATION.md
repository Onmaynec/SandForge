# Локализация RU/EN в SandForge 0.7.0

Русский — neutral fallback. В sandforge.json настройте ui.language: ru, en или auto (английская UI-culture ОС → en, иначе ru). Альтернативно:

    $env:SANDFORGE_LANGUAGE = 'en'
    sandforge

Общие ресурсы CLI/TUI/отчётов: SandForge.Reporting/Resources/Strings*.resx. Диагностика Core, security policy, trust, schema, updater, Sandbox backend и guest bootstrap: SandForge.Domain/Resources/Diagnostics*.resx. DiagnosticText использует выбранный язык в асинхронной области вызова, без глобального изменения языка других библиотечных пользователей. Отсутствующий перевод в en использует нейтральный русский ресурс; CI требует точного паритета ключей и параметров форматирования.

Guest script получает язык хоста при генерации, локализованные сообщения экранируются как PowerShell literals. UTF-8 BOM обеспечивает корректное чтение Windows PowerShell 5.1. Диагностика сторонних компонентов (DISM, Windows, winget, stdout/stderr и исключения ОС) сохраняется в оригинале и может быть на другом языке. Пользовательские названия шаблонов, пути и ранее сохранённые сообщения в истории не переписываются и не переводятся автоматически.

Не переводятся machine-readable identifiers: SecurityFinding.Code (например NETWORK_ENABLED, SECURITY_POLICY), enum values и schema ids, path names, collector IDs, completion marker keys, exit codes и имена команд/флагов. Ошибка security policy получает стабильный код в Exception.Data, CLI возвращает 7 вне зависимости от языка. JSON report сохраняет выбранный language, machine-readable enums, console/HTML используют локализованные подписи.

При добавлении диагностики создайте устойчивый ключ в обоих Diagnostics resx; не вставляйте пользовательский текст в исключения Core/guest напрямую. scripts/check-localization.py проверяет паритет, placeholders, ссылки на ключи и распространённые hardcoded diagnostic patterns. Тесты формируют план, bootstrap (проверка синтаксиса PowerShell без выполнения shutdown) и отчёт на обоих языках. Полный интерактивный сценарий внутри реальной Windows Sandbox остаётся задачей ручной приёмки [#13](https://github.com/Onmaynec/SandForge/issues/13).
