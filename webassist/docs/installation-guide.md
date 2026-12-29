# Установка WebAssistant

Эта инструкция относится к WebAssistant **{{VERSION}}**, собранному из исходного commit `{{SOURCE_SHA}}`.

Она описывает установку двух канонических дистрибутивов:

- Windows: `{{WINDOWS_FILENAME}}`;
- ALT Linux 10.1: `{{LINUX_FILENAME}}`.

## Проверка полученных файлов

Перед установкой убедитесь, что имя файла и SHA-256 совпадают с метаданными выпуска.

| Платформа | Файл | SHA-256 |
| --- | --- | --- |
| Windows | `{{WINDOWS_FILENAME}}` | `{{WINDOWS_SHA256}}` |
| ALT Linux 10.1 | `{{LINUX_FILENAME}}` | `{{LINUX_SHA256}}` |

Начальная конфигурация выбирается **во время сборки**. На Windows она является только installer seed: MSI устанавливает active config непосредственно в `%ProgramData%\WebAssistant\config\appsettings.json`, а `appsettings.json` в Program Files новой установки отсутствует. Существующий persistent config при install/upgrade/repair/reinstall не заменяется. На Linux аналогично используется постоянная конфигурация `/etc/webassist/appsettings.json`: начальный файл пакета применяется только при отсутствии рабочего файла. Полная структура, миграция и приоритет источников описаны в [`configuration.md`](configuration.md).

# Windows

## 1. Проверка идентичности установщика

Проверьте имя и SHA-256 файла `{{WINDOWS_FILENAME}}`.

{{WIN_ARTIFACT_IDENTITY}}

## 2. Установка

Запустите:

```text
{{WINDOWS_FILENAME}}
```

Подтвердите повышение прав UAC. Канонический установщик выполняет общесистемную установку в Program Files, устанавливает самодостаточное приложение, регистрирует Windows Service `WebAssistant`, настраивает автоматический запуск и запускает службу.

{{WIN_INSTALL_UAC}}

Для NSIS EXE: при уже установленном подтверждённом NSIS запустите новую версию без предварительного удаления или остановки. Повторный запуск EXE той же версии восстанавливает поставляемые файлы; понижение запрещено. При переходе с MSI/Burn установщик предложит сначала штатно удалить старую версию. При ошибке сохраните журнал и сообщение мастера, не удаляйте рабочую область или прежнюю установку. Повторите запуск после устранения причины, а при неясном состоянии обратитесь к администратору. При отказе ACL администратор проверяет указанный путь; штатное обновление не требует удаления. Для несовместимых экспериментальных установок см. [отдельное ручное восстановление с резервной копией](windows-service.md#ручное-восстановление-экспериментальной-установки-при-несовместимых-acl): обычное удаление сохраняет ProgramData и не исправляет права. См. [восстановление после отказа](windows-service.md#восстановление-после-отказа).

## 3. Installed Apps и версия

После установки WebAssistant должен присутствовать в Installed Apps / Programs and Features. `DisplayVersion` должен совпадать с `{{VERSION}}`.

{{WIN_INSTALLED_APPS}}

## 4. Проверка службы и точки состояния

В PowerShell:

```powershell
Get-Service -Name WebAssistant
Invoke-WebRequest http://127.0.0.1:17654/v1/health
```

Служба слушает только loopback. Адрес по умолчанию: `http://127.0.0.1:17654`.

{{WIN_SERVICE_HEALTH}}

Общесистемное состояние времени выполнения расположено отдельно от Program Files:

```text
%ProgramData%\WebAssistant\config\appsettings.json
%ProgramData%\WebAssistant\config\appsettings.example.json
%ProgramData%\WebAssistant\logs
%ProgramData%\WebAssistant\data
```

`appsettings.json` принадлежит администратору и сохраняется между обновлением, удалением и повторной установкой. `appsettings.example.json` принадлежит installer и при каждой установке/обновлении/repair заменяется свежим примером текущей версии.

## 5. Удаление

Используйте стандартное удаление WebAssistant через Installed Apps / Programs and Features либо штатное удаление канонического bundle.

Удаление останавливает и удаляет Windows Service, регистрацию продукта и installation payload. `%ProgramData%\WebAssistant\config`, `logs` и `data` сохраняются; reinstall снова использует прежний `appsettings.json`. Полное удаление конфигурации выполняется только явным purge-действием.

Если требуется именно забыть сохранённые настройки после штатного удаления, администратор выполняет отдельное явное действие:

```powershell
Remove-Item -LiteralPath "$env:ProgramData\WebAssistant\config" -Recurse -Force
```

Обычный и тихий uninstall эту команду не выполняют.

{{WIN_UNINSTALL}}

# ALT Linux 10.1

Подтверждённая целевая среда для этой инструкции: **{{ALT_OS_NAME}} {{ALT_OS_VERSION}}**.

## 1. Проверка идентичности пакета

Проверьте имя и SHA-256 файла `{{LINUX_FILENAME}}`.

{{ALT_ARTIFACT_IDENTITY}}

## 2. Установка

Распакуйте `{{LINUX_FILENAME}}`, перейдите в распакованный каталог и запустите:

```bash
sudo ./install.sh
```

Payload приложения самодостаточен: целевая рабочая станция не требует заранее установленного .NET Runtime, .NET SDK, NuGet или инструментов компиляции и сборки.

`install.sh` проверяет ICU, GTK3, SANE, `scanimage`, пакет `sane-airscan`, возможность загрузки его библиотеки и `airscan-discover`. Недостающие пакеты устанавливаются штатным apt-rpm до запуска службы; версия ICU выбирается по доступным пакетам. Для прямой проверки загрузки AirScan от имени службы используется штатный Python 3 с `ctypes`, который при необходимости устанавливается через apt-rpm. При отсутствии `runuser` устанавливается `util-linux`. Python не требуется для работы службы. Наличие сканера не требуется. Если при пакетной операции RPM создаёт новый файл `dll.d/airscan.rpmnew` рядом с существующим штатным файлом, установщик сохраняет новую копию вне чтения SANE, не интерпретируя исходную регистрацию. Ранее существовавший конфликтующий файл блокирует установку до разрешения администратором, даже если пакет уже установлен. До пакетной операции сохраняется устойчивое свидетельство в `/etc/sane.d.webassistant-airscan-pending`; при нарушении исходной конфигурации или прерывании оно блокирует повтор независимо от наличия `.rpmnew`. Администратор проверяет и разрешает конфликт до удаления свидетельства; порядок действий приведён в руководстве службы Linux. Администратор отвечает за сеть, WSD/eSCL на МФУ и нестандартные настройки SANE. Подробная диагностика сетевого сканера приведена в [`linux-service.md`](linux-service.md).

Установщик сохраняет рабочие настройки в `/etc/webassist`, до замены payload переносит прежние `appsettings*.json` без изменения байтов, при конфликте сохраняет отличающуюся старую копию отдельно, обновляет `appsettings.example.json`. Затем устанавливает приложение в `/opt/webassist`, создаёт учётную запись службы и каталоги состояния времени выполнения, устанавливает `webassist.service`, выполняет перечитывание конфигурации systemd, включает и запускает службу и с закрытием при неопределённости проверяет её активность.

{{ALT_INSTALL}}

## 3. Проверка systemd и состояния HTTP

```bash
systemctl status webassist.service
curl http://127.0.0.1:17654/v1/health
```

Состояние времени выполнения:

```text
application: /opt/webassist
config:      /etc/webassist
logs:        /var/log/webassistant
data:        /var/lib/webassistant
unit:        /etc/systemd/system/webassist.service
```

{{ALT_SYSTEMD_HEALTH}}

## 4. Перезапуск службы

```bash
sudo systemctl restart webassist.service
systemctl status webassist.service
curl http://127.0.0.1:17654/v1/health
```

{{ALT_RESTART}}

## 5. Удаление

Из распакованного канонического пакета:

```bash
sudo ./uninstall.sh
```

По умолчанию сохраняются:

```text
/etc/webassist
/var/log/webassistant
/var/lib/webassistant
```

Для явного удаления состояния времени выполнения:

```bash
sudo ./uninstall.sh --purge-data
```

Настройки сохраняются даже при `--purge-data`. Для полного удаления конфигурации отдельно используется `sudo ./uninstall.sh --purge-config`.

{{ALT_UNINSTALL}}

# Диагностика

Если установка или запуск завершились ошибкой, сначала проверяйте состояние системной службы и `/v1/health`. Если служба работает, но сканирование завершилось отказом, откройте технические сведения сканирования и найдите `operationId` в суточном журнале. Для сетевого МФУ отдельно убедитесь, что разрешён поддерживаемый протокол сетевого сканирования; при общем сбое обмена `auto` может безопасно перейти на стекло по правилам API; если переход невозможен, явно выберите стекло. При итоговом успехе первичный технический отказ остаётся в журнале; убедитесь, что ожидаемый документ не остался в податчике. На Windows изменяйте только persistent `%ProgramData%\WebAssistant\config\appsettings.json`; Program Files не является местом пользовательской конфигурации. На Linux изменяйте `/etc/webassist/appsettings.json`, а не файлы распакованного пакета или `/opt/webassist`. При наличии старой конфигурации не запускайте старый uninstall до миграции.

Windows:

```powershell
Get-Service -Name WebAssistant
Invoke-WebRequest http://127.0.0.1:17654/v1/health
```

ALT Linux 10.1:

```bash
systemctl status webassist.service
journalctl -u webassist.service
curl http://127.0.0.1:17654/v1/health
```
