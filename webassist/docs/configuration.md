# Конфигурация WebAssistant

Этот документ является каноническим человекочитаемым описанием конфигурации времени выполнения WebAssistant. Машиночитаемая проекция JSON-файла находится в `docs/appsettings.schema.json`.

## Где находится `appsettings.json`

На Windows рабочая конфигурация является persistent machine state и хранится отдельно от Program Files:

```text
%ProgramData%\WebAssistant\config\appsettings.json
```

На Linux рабочая конфигурация установленной службы также отделена от installation payload:

```text
/etc/webassist/appsettings.json
```

При ручном запуске опубликованного Linux-каталога вне `/opt/webassist` конфигурация находится рядом с приложением.

Канонические упаковщики выбирают **начальный seed** во время формирования пакета:

1. если `src/WebAssistant/appsettings.json` существует, используются его точные байты;
2. иначе используется `build/common/default-appsettings.json`.

На Windows seed является **только build/installer input** и после новой установки не остаётся как `appsettings.json` в Program Files. MSI устанавливает его непосредственно в `%ProgramData%\WebAssistant\config\appsettings.json` с persistent/no-overwrite semantics. При upgrade существующей установки до 0.3.68 включительно Burn `UpgradePreflight` сначала запоминает legacy install root, штатно останавливает WebAssistant/worker, затем **до запуска MSI** копирует старые `appsettings*.json` из Program Files в ProgramData byte-for-byte. Если persistent файл уже существует, он не перезаписывается; при первом transition-конфликте persistent-файл остаётся authority, а отличающиеся legacy bytes сохраняются отдельным `legacy-*.json` backup. Одноразовый lifecycle marker не позволяет последующим repair/upgrade повторно принять package seed за legacy user config. Install, upgrade, repair и reinstall существующий persistent config не изменяют.

При обновлении подтверждённой NSIS-установки также сохраняются рабочие и дополнительные файлы настроек. Справочный образец обновляется при успехе; при отказе установщик пытается восстановить прежние байты или исходное отсутствие образца. Вновь созданный рабочий файл при восстановлении не удаляется. См. [восстановление после отказа NSIS](windows-service.md#восстановление-после-отказа).

Обычный uninstall Windows сохраняет каталог `%ProgramData%\WebAssistant\config`. Полное удаление конфигурации является отдельным явным purge-действием.

NSIS проверяет всё приватное дерево постоянных данных до установки, обновления, при восстановлении и после запуска службы. Новые служебные каталоги создаются с защищённой DACL; runtime-файлы наследуют безопасные права. При редактировании администратором сохраняйте владельца и ACL (не перемещайте поверх файла объект с внешними ACL). Проверяется реальная область действия разрешающих записей и возможное наследование; права существующих объектов не исправляются автоматически. Рабочие и дополнительные настройки остаются неизменными, справочный пример публикуется через общий механизм замены с сохранением DACL. При небезопасных или непроверяемых правах установка останавливается; см. [проверку прав NSIS](windows-service.md#проверка-прав-постоянных-данных-nsis).

На Linux seed используется только для отсутствующего активного файла. До замены payload после остановки службы `install.sh` переносит прежние `appsettings*.json` (кроме примера) из `/opt/webassist` в `/etc/webassist` без изменения байтов. Существующий постоянный файл остаётся главным; отличающаяся старая копия сохраняется как `legacy-<имя>-<sha256>.bak` вне runtime providers. Повтор установки не перезаписывает рабочие файлы. Установщик не копирует `appsettings*.json` в `/opt/webassist`. Каталог постоянных настроек имеет root-владельца и группу `webassist`, активные файлы доступны службе только на чтение; при повторном создании группы установщик восстанавливает этот доступ. Обычный uninstall и `--purge-data` оставляют настройки; `--purge-config` удаляет их явно. Новый uninstall также сохраняет legacy-файлы до удаления payload. Если старая версия уже уничтожила прежний конфиг, автоматическое восстановление невозможно.

## Всегда свежий пример

Оба установщика также устанавливают актуальный пример:

```text
%ProgramData%\WebAssistant\config\appsettings.example.json
/etc/webassist/appsettings.example.json
```

Этот файл принадлежит **установленной версии WebAssistant**, а не администратору. При install/upgrade/repair/reinstall он заменяется свежей package-версией и служит справочным примером всей актуальной configuration surface.

`appsettings.example.json` **никогда не является runtime configuration provider**, в том числе если environment случайно называется `example`. Рабочие настройки изменяются только в `appsettings.json` и стандартных environment-specific runtime-файлах. Repository-owned source полного примера: `build/common/appsettings.example.json`.

В примере есть Windows-пути; на Linux замените их на явно разрешённые абсолютные пути Linux. `build/common/default-appsettings.json` имеет другую роль: это минимальный безопасный seed. Default и example намеренно не совпадают.
## Полная структура

Безопасная конфигурация репозитория по умолчанию:

```json
{
  "Logging": {
    "LogLevel": {
      "Default": "Information",
      "WebAssistant": "Information"
    }
  },
  "WebAssistant": {
    "Port": 17654,
    "LogDirectory": "",
    "Cors": {
      "Enabled": false,
      "AllowedOrigins": []
    },
    "FileSystem": {}
  }
}
```

### `Logging`

Это стандартная конфигурационная поверхность журналирования ASP.NET Core/.NET. WebAssistant поставляет значения `Information` для `Logging:LogLevel:Default` и `Logging:LogLevel:WebAssistant`, но не вводит собственную закрытую схему для всех возможных категорий и провайдеров .NET.

Практически используемые уровни: `Trace`, `Debug`, `Information`, `Warning`, `Error`, `Critical`, `None`.

### `WebAssistant:Port`

Тип: целое число.

Допустимый диапазон: 1024..65535.

Значение по умолчанию: 17654.

Адрес прослушивания не настраивается: WebAssistant всегда привязывается к loopback-интерфейсу. Параметры `urls`, `http_ports`, `https_ports` и непустой `Kestrel:Endpoints` запрещены и приводят к отказу запуска.

### `WebAssistant:LogDirectory`

Тип: строка.

Поле необязательно. Пустое или отсутствующее значение означает каталог по умолчанию для платформы:

- Windows: `%ProgramData%\WebAssistant\logs`;
- Linux: `/var/log/webassistant`;
- другие платформы: подкаталог `logs` рядом с приложением.

Непустое значение преобразуется в абсолютный путь через `Path.GetFullPath`.

### `WebAssistant:Cors:Enabled`

Тип: boolean.

Значение по умолчанию: `false`.

Если поле отсутствует или пустое в итоговой конфигурации, CORS выключен. Значение, которое нельзя разобрать как логическое значение, приводит к отказу запуска.

### `WebAssistant:Cors:AllowedOrigins`

Тип: JSON-массив строк.

Используется только при `WebAssistant:Cors:Enabled=true`.

Каждый элемент должен быть точным origin с HTTP/HTTPS-схемой, host и необязательным port. Запрещены wildcard `*`, user-info, path, query и fragment. Сравнение выполняется без учёта регистра после канонизации authority. Пустые элементы пропускаются.

### `WebAssistant:FileSystem`

Тип: JSON-объект, отображающий `logicalRootName -> physicalRootPath`.

Число логических корней не имеет жёстко заданного продуктового максимума. Пустая или отсутствующая карта означает, что файловая подсистема не настроена.

Имя логического корня должно:

- начинаться с ASCII letter/digit;
- далее содержать только ASCII letters/digits, `.`, `_`, `-`;
- не быть `.` или `..`;
- не дублировать другое имя только изменением регистра.

Значение логического корня — непустой полностью квалифицированный физический путь. Каждый логический корень создаёт отдельную нативную область полномочий; недоступность одного корня не подменяет его другим.

На Windows пробелы, круглые скобки и другие обычные символы имени каталога допустимы. WebAssistant поддерживает три формы записи Windows path:

```json
{
  "WebAssistant": {
    "FileSystem": {
      "forward": "C:/Program Files (x86)/Example App",
      "escaped": "C:\\Program Files (x86)\\Example App",
      "native": "C:\Program Files (x86)\Example App"
    }
  }
}
```

Первые две формы являются обычным JSON. Третья форма — расширение WebAssistant для удобного copy-paste native Windows path из Explorer/Far/другого приложения. До стандартного ASP.NET Core JSON provider bootstrap-препроцессор распознаёт строковые значения вида `C:\...\` и `\\server\share\...`, кодирует одиночные `\` как JSON `\\` и передаёт результат штатному parser. Исходный `appsettings.json` при этом не переписывается.

Распознавание ограничено Windows-path строками. Поэтому обычные JSON escapes вне таких значений — например `\n`, `\u0410` и `\"` — сохраняют стандартную JSON-семантику. Уже экранированные paths с `\\` и paths с `/` не преобразуются повторно.

Комментарии `// ...` и `/* ... */` поддерживаются стандартным JSON configuration provider ASP.NET Core; bootstrap-препроцессор сохраняет их без изменений.

Для UNC-path можно использовать как `//server/share/import`, так и native форму `\\server\share\import`.

Поле `WebAssistant:FileSystem:RootDirectory` с допустимым абсолютным путём задаёт обычный логический корень с публичным именем `RootDirectory`. При переходе с однокорневой конфигурации администратор явно задаёт требуемое имя, например `archive`; до изменения действует имя `RootDirectory`.

## Минимальная конфигурация

WebAssistant может запускаться без секции `WebAssistant`; тогда используются значения времени выполнения по умолчанию, а файловая подсистема остаётся не настроена. Для явного минимального seed/active JSON:

```json
{
  "WebAssistant": {
    "FileSystem": {}
  }
}
```

## Пример полной конфигурации

```json
{
  "Logging": {
    "LogLevel": {
      "Default": "Information",
      "WebAssistant": "Debug"
    }
  },
  "WebAssistant": {
    "Port": 17654,
    "LogDirectory": "D:/WebAssistant/logs",
    "Cors": {
      "Enabled": true,
      "AllowedOrigins": [
        "http://localhost:8080",
        "https://example.internal"
      ]
    },
    "FileSystem": {
      "archive": "D:/archive",
      "import": "//192.168.1.20/import"
    }
  }
}
```

На Linux физические пути обычно имеют POSIX-форму, например `/srv/archive`.

## Источники и приоритет

Обычный startup использует стандартный `WebApplication.CreateBuilder(args)`. Если в `appsettings*.json` найден native Windows path с одиночными обратными слешами, bootstrap сначала создаёт временную нормализованную копию этих JSON-файлов, а затем запускает тот же стандартный builder на ней. Изменения исходного файла во время работы зеркалируются в нормализованную копию, поэтому стандартный `reloadOnChange` сохраняется. Для конфигурации приложения более поздний источник переопределяет более ранний:

1. `appsettings.json`;
2. `appsettings.{Environment}.json`, если такой файл дополнительно присутствует в том же active configuration root (`%ProgramData%\WebAssistant\config` на Windows; `/etc/webassist` для установленной Linux-службы; application root для отдельного ручного запуска);
3. переменные окружения;
4. аргументы командной строки.

Публичный проект WebAssistant не задаёт `UserSecretsId`, поэтому user secrets не являются поддерживаемым источником конфигурации, принадлежащим репозиторию.

Для переменных окружения вложенные ключи задаются через двойное подчёркивание, например `WebAssistant__Port=17655`. Для командной строки применяется стандартная форма ASP.NET Core, например `--WebAssistant:Port 17655`.

Независимо от источника применяются те же проверки времени выполнения: диапазоны, origins, ограничения listener и файловые корни. На Windows persistent JSON принадлежит машине/администратору и не перезаписывается installer lifecycle; на Linux packaged JSON сохраняет текущую package-owned семантику. Это различие не меняет стандартный приоритет переменных окружения и аргументов командной строки.

## Неизвестные и некорректные поля

WebAssistant вручную читает только принадлежащие ему известные ключи. Неизвестные ключи обычно остаются в общей `IConfiguration` и сами по себе не создают нового поведения WebAssistant.

Исключение — запрещённые способы изменения listener:

- непустые `urls`;
- непустые `http_ports`;
- непустые `https_ports`;
- непустой `Kestrel:Endpoints`.

Они приводят к отказу запуска.

Некорректные известные значения `Port`, `Cors` или карты файловых корней также завершают соответствующую загрузку конфигурации с закрытием при неопределённости, а не заменяются скрытой подстановкой.

## Совместимость и изменение схемы

У модели конфигурации времени выполнения нет скрытого механизма миграции и отдельного номера версии JSON-структуры. Изменение имени, типа, значения по умолчанию, диапазона, приоритета источника или смысла поля является семантическим изменением и должно в одной транзакции изменения обновлять:

- код чтения и проверки конфигурации;
- `build/common/default-appsettings.json`, если меняется default;
- этот документ;
- `docs/appsettings.schema.json`;
- все актуальные обзорные документы, которых касается изменение;
- кандидатные contract/conformance, если изменение входит в их область.

`accepted immutable` contract/conformance не переписываются задним числом.
