# WebAssistant как Windows Service

## Канонический артефакт

Дистрибутив Windows собирается только через канонический сценарий:

```bat
build\windows\package.bat
```

Он создаёт пользовательский установочный артефакт:

```text
<installerBaseName>-win-x64-<VERSION>.exe
```

где `<VERSION>` равен точному содержимому файла `VERSION`, а `<installerBaseName>` берётся из фактических метаданных продукта. Публичное значение `installerBaseName` по умолчанию равно `WebAssistant`, поэтому без переопределения имя имеет вид:

```text
WebAssistant-win-x64-<VERSION>.exe
```

Рядом создаются `.sha256` и `.provenance.json` для итогового EXE.

Сценарий сначала собирает самодостаточный payload приложения `win-x64`, затем внутренний MSI и итоговый WiX 7 Burn bundle. Внутренний MSI — промежуточный результат сборки; устанавливать его вручную не требуется. Отображаемые метаданные, задаваемые при сборке, не меняют стабильные технические идентификаторы: исполняемый файл `WebAssistant.exe` и Windows Service `WebAssistant` остаются прежними.

## Persistent-конфигурация Windows

Рабочая конфигурация Windows находится вне installation root:

```text
%ProgramData%\WebAssistant\config\appsettings.json
```

Во время упаковки выбирается начальный seed:

```text
src/WebAssistant/appsettings.json существует
  -> используются точные байты этого файла

файл отсутствует
  -> используется build/common/default-appsettings.json
```

На Windows seed используется только как input сборки MSI: новая установка кладёт active `appsettings.json` непосредственно в `%ProgramData%\WebAssistant\config`, а в Program Files этого файла после установки нет. При upgrade установки до 0.3.68 включительно Burn `UpgradePreflight` получает legacy install root, завершает service/worker lifecycle и затем копирует старые `appsettings*.json` из Program Files в ProgramData **до запуска MSI**. Если persistent config уже существует, он не заменяется; отличающиеся legacy bytes сохраняются отдельным backup только в первом transition. Lifecycle marker делает migration idempotent и не позволяет repair новой версии повторно трактовать package seed как legacy user config.

Отдельный файл:

```text
%ProgramData%\WebAssistant\config\appsettings.example.json
```

является installer-owned примером всей текущей configuration surface. Installer принудительно заменяет его свежей package-версией. Он не используется runtime как `appsettings.{Environment}.json`, даже при environment `example`.

Безопасный default seed содержит пустую карту `WebAssistant:FileSystem`; полный пример находится в `appsettings.example.json`. Полная структура и приоритет источников описаны в [`configuration.md`](configuration.md).

Ключ `WebAssistant:FileSystem:RootDirectory` с допустимым абсолютным путём задаёт **обычный логический корень** с именем `RootDirectory`. Каталог `%ProgramData%\WebAssistant\data` используется для состояния службы; полномочия файлового обмена задаются явной конфигурацией корней.
## Установка

Запустите установщик от имени пользователя, который может подтвердить повышение прав UAC:

```text
<installerBaseName>-win-x64-<VERSION>.exe
```

При публичном значении по умолчанию это `WebAssistant-win-x64-<VERSION>.exe`.

Канонический установщик:

- запрашивает повышение прав;
- выполняет общесистемную установку в Program Files;
- устанавливает самодостаточное приложение, поэтому целевая рабочая станция не требует заранее установленного .NET Runtime, SDK, NuGet или инструментов сборки;
- регистрирует Windows Service `WebAssistant`;
- настраивает автоматический запуск службы;
- запускает службу после установки;
- регистрирует фактическую отображаемую идентичность продукта в Installed Apps / Programs and Features;
- записывает `DisplayVersion`, совпадающий с `VERSION` продукта.

После установки и запуска служба использует persistent `%ProgramData%\WebAssistant\config\appsettings.json`; `%ProgramFiles%\WebAssistant\appsettings.json` в новой модели отсутствует.

## Проверка

Состояние службы можно проверить стандартными средствами Windows, например PowerShell:

```powershell
Get-Service -Name WebAssistant
```

Точка проверки состояния доступна только через loopback:

```text
http://127.0.0.1:17654/v1/health
```

Пример проверки:

```powershell
Invoke-WebRequest http://127.0.0.1:17654/v1/health
```

В Installed Apps / Programs and Features должно присутствовать фактическое отображаемое имя приложения с ожидаемым `DisplayVersion`.

При отказе сканирования откройте технические сведения в диагностической панели и сопоставьте `operationId` с суточным журналом. Для исследования TWAIN при уровне `Debug` доступны проверенные события получения, освобождения и завершения worker, известные стадии и идентичность загруженных модулей без их путей. Идентификатор операции связывается с PID при фактической выдаче worker; остальные события SDK не получают недоказанный идентификатор из контекста фоновой задачи. Старые журналы сохраняются на диске, но панель получает только новое поколение суточных файлов. Общий отказ обмена не доказывает отсутствие бумаги или неисправность конкретного драйвера. В режиме `auto` после безопасно завершившегося типизированного отказа ADF с доказанным нулём страниц и подтверждённой поддержкой стекла допустима одна альтернативная попытка. При неизвестном числе страниц (например, начавшаяся передача без готового изображения), timeout/recovery или отмене переход запрещён. Для закреплённого TWAIN SDK отсутствие `PageStart` не доказывает, что передача не началась: событие может потеряться. Технический отказ с нулём выданных изображений оставляет число страниц неизвестным и исключает расширенный переход; прежний явно типизированный исход пустого податчика сохранён. При необходимости явно выберите стекло. Первичный технический отказ остаётся в журнале на уровне `Error`, успешный итог не означает отсутствия неисправности податчика.

## Состояние времени выполнения

Общесистемное состояние расположено отдельно от Program Files:

```text
%ProgramData%\WebAssistant\config
%ProgramData%\WebAssistant\logs
%ProgramData%\WebAssistant\data
```

`%ProgramData%\WebAssistant\data` остаётся каталогом состояния жизненного цикла службы и сохраняется установщиком для совместимости. Он не является скрытым или автоматическим файловым корнем. Области полномочий файлового обмена определяются только явно настроенными элементами `WebAssistant:FileSystem`; браузерный API не может менять их физические пути.

Служба слушает только `127.0.0.1`; порт по умолчанию — `17654`.

## Удаление

Используйте стандартное удаление фактического продукта WebAssistant через Installed Apps / Programs and Features либо штатное удаление канонического bundle.

Удаление останавливает и удаляет Windows Service, регистрацию продукта и installation payload. `%ProgramData%\WebAssistant\config`, `logs` и `data` сохраняются. Поэтому последующая чистая установка автоматически использует прежний `appsettings.json`. Удаление конфигурации допускается только отдельным явным purge-действием; исторический `uninstall.ps1` предоставляет для этого `-PurgeConfig`.

После обычного canonical uninstall администратор может явно удалить только сохранённую конфигурацию:

```powershell
Remove-Item -LiteralPath "$env:ProgramData\WebAssistant\config" -Recurse -Force
```

Это действие необратимо и не выполняется обычным/silent uninstall автоматически. Для repository-owned historical/manual lifecycle `webassist/install/windows/uninstall.ps1 -PurgeConfig` предоставляет эквивалентный явный purge config; `-PurgeData` остаётся отдельным действием для logs/data.

Для установки версионированного дистрибутива Windows используется канонический `<installerBaseName>-win-x64-<VERSION>.exe`.
