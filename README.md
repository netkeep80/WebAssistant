# WebAssistant

WebAssistant — локальная общесистемная служба для браузерных операций с возможностями рабочей станции.

Текущий модуль сканирования предоставляет версионированный API `/v1`, передачу необработанного PDF, явный выбор устройства и единый блокировщик физической операции сканирования. Корень продукта находится в `webassist/` и остаётся автономно переносимым как самостоятельный проект.

Поддерживаемые платформы: Windows 10+ и ALT Linux. Среда выполнения: .NET 10 / ASP.NET Core.

Каноническая версия продукта хранится в [`webassist/VERSION`](webassist/VERSION) и переносится вместе с корнем продукта без `.git`. Сборка, метаданные сборки .NET, метаданные пакета и диагностика времени выполнения используют это сохранённое значение как единственный источник версии продукта; история Git и номера запусков CI его не заменяют.

Конфигурация времени выполнения формируется стандартными источниками конфигурации ASP.NET Core; на Windows active `appsettings.json` является persistent machine state в `%ProgramData%\WebAssistant\config`, а package-time config служит seed для первой установки/миграции. Linux сохраняет packaged-config модель. Полная структура, значения по умолчанию, приоритет источников и различия платформ описаны в [`webassist/docs/configuration.md`](webassist/docs/configuration.md), а полный Windows reference-example — в `webassist/build/common/appsettings.example.json`. CORS по умолчанию выключен и включается только явным списком разрешённых origins. Текущая реализация кандидата v0.3 предоставляет файловый обмен с несколькими логическими корнями: каждый путь начинается с настроенного logical root, публичная filesystem API начинается с `GET /v1/filesystem/list` и использует только `GET` и `POST`, а визуальный клиент доступен по `/filesystem.html`. Текущей принятой парой contract/conformance является v0.2.2; v0.3 остаётся кандидатом. Для Windows physical roots с пробелами поддерживаются; допустимы `C:/Program Files (x86)/Example App`, стандартная JSON-форма с `\\\\` и native copy-paste форма `C:\\Program Files (x86)\\Example App` с одиночными обратными слешами, которую bootstrap нормализует до стандартного JSON parsing.

Продуктовая документация: [`webassist/README.md`](webassist/README.md), [`webassist/docs/api.md`](webassist/docs/api.md), [`webassist/docs/configuration.md`](webassist/docs/configuration.md) и машиночитаемая [`webassist/docs/appsettings.schema.json`](webassist/docs/appsettings.schema.json). Карта всех актуальных документов и правила обязательного полного аудита документации находятся в [`docs/documentation-governance.md`](docs/documentation-governance.md).

Каталог `docs/superpowers/**` содержит датированные исторические материалы разработки — планы и проектные решения конкретных транзакций. Они не являются нормативным описанием текущего продукта; актуальное поведение определяется текущим кодом, принятой парой contract/conformance и канонической документацией продукта.

Версионированные артефакты контракта и соответствия сохраняются монотонно; какая пара является текущей, определяет только `contract_conformance.current` в [`repo-policy.json`](repo-policy.json). Текущая принятая пара — v0.2.2:
- [`contracts/webassistant-contract-v0.1.json`](contracts/webassistant-contract-v0.1.json)
- [`contracts/webassistant-conformance-v0.1.json`](contracts/webassistant-conformance-v0.1.json)
- [`contracts/webassistant-contract-v0.2.json`](contracts/webassistant-contract-v0.2.json)
- [`contracts/webassistant-conformance-v0.2.json`](contracts/webassistant-conformance-v0.2.json)
- [`contracts/webassistant-contract-v0.2.1.json`](contracts/webassistant-contract-v0.2.1.json)
- [`contracts/webassistant-conformance-v0.2.1.json`](contracts/webassistant-conformance-v0.2.1.json)
- [`contracts/webassistant-contract-v0.2.2.json`](contracts/webassistant-contract-v0.2.2.json)
- [`contracts/webassistant-conformance-v0.2.2.json`](contracts/webassistant-conformance-v0.2.2.json)

Цепочка «требование → вектор соответствия → граф доказательств» проверяется валидатором репозитория в `tests/core`; автоматизированное доказательство должно быть связано со стабильной поверхностью CI, а физическое или ручное доказательство не считается автоматически принятым без явного факта приёмки.

## Управление репозиторием

Политика репозитория задаётся в [`repo-policy.json`](repo-policy.json) и исполняется `repo-guard` в блокирующем режиме. Принятая пара contract/conformance, обязательные пути репозитория, автономность `webassist/` и критичные связи «источник → актуальные документы» являются частью этой исполняемой границы. При семантических изменениях, изменениях времени выполнения, упаковки, установщика, сканирования или файлового обмена PR обязан выполнять полный аудит по [`docs/documentation-governance.md`](docs/documentation-governance.md), а не обновлять только первый очевидный документ.

Язык актуальной человекочитаемой документации определяется канонической политикой [`webassist/docs/documentation-language-policy.md`](webassist/docs/documentation-language-policy.md): повествовательный текст должен быть на русском, а без перевода сохраняются только буквальные технические идентификаторы, собственные имена, команды, коды, пути и машинные значения.

Постоянная проверка управления находится в [`.github/workflows/repo-guard.yml`](.github/workflows/repo-guard.yml). Процесс запускает точно закреплённый `netkeep80/repo-guard@92432809fcddc290080beb51ba151e13a5761869` в `mode: check-pr` и `enforcement: blocking`; ошибка управления или отменённый запуск не являются допустимым состоянием для слияния.

Оркестрация CI для PR находится в [`.github/workflows/ci.yml`](.github/workflows/ci.yml). Её стабильная внешняя проверка называется `ci-required`. Классификатор `ci/change-plan.sh` определяет обязательные наборы проверок по изменённым путям. При изменении установщика соответствующая проверка его жизненного цикла заменяет отдельную проверку службы; изменение классификатора требует проверки обоих установщиков. Имя внешнего шлюза `ci-required` остаётся неизменным.

`ci-required` работает с закрытием при неопределённости: обязательный набор принимается только со значением `success`; явно необязательный набор может иметь `success` или `skipped`; `failure`, `cancelled`, неизвестный результат и некорректный признак обязательности блокируют шлюз. Самопроверка таблицы истинности выполняется внутри принадлежащего политике `ci.yml` до оценки фактических результатов заданий.

`ci-required` и `repo-guard` — отдельные границы доверия. Агрегатор продуктовых проверок не вызывает и не агрегирует `repo-guard`. Защита ветки или ruleset для `main` должна требовать обе проверки отдельно и запрещать обычную прямую запись. Пока настройки GitHub ещё не включены, применяется дисциплина фиксированной вершины: свежий `main`, зелёные применимые проверки, `behind_by=0`, точный ожидаемый SHA вершины и повторное чтение состояния после слияния.

Каждый обычный PR объявляет `ChangeIntent`. Канонический блок находится в [`.github/PULL_REQUEST_TEMPLATE.md`](.github/PULL_REQUEST_TEMPLATE.md); форма Issue — в [`.github/ISSUE_TEMPLATE/change-intent.yml`](.github/ISSUE_TEMPLATE/change-intent.yml). Минимальные обязательные поля: `change_type`, `scope` и `anchors.affects`; `budgets`, `must_touch`, `must_not_touch` и `expected_effects` уточняют исполняемую форму изменения.

Изменение путей управления требует отдельного `GovernanceGrant` в связанной Issue. Разрешение, записанное только в PR, не считается доверенным источником. Широкое ослабление корневой политики не является штатным способом разработки.
