#!/usr/bin/env bash
set -euo pipefail

if [[ "${EUID:-$(id -u)}" -ne 0 ]]; then
    echo "Запустите install.sh от root." >&2
    exit 1
fi

script_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
source_app="$script_dir/app"
source_config="$source_app/appsettings.json"
source_service="$script_dir/webassist.service"
runtime_helper="$script_dir/runtime-dependencies.sh"
config_helper="$script_dir/configuration-lifecycle.sh"
install_dir="/opt/webassist"
log_dir="/var/log/webassistant"
data_dir="/var/lib/webassistant"
service_unit="/etc/systemd/system/webassist.service"
config_dir="/etc/webassist"
config_file="$config_dir/appsettings.json"

[[ -d "$source_app" ]] || {
    echo "Не найден каталог package app: $source_app" >&2
    exit 1
}
[[ -f "$source_config" ]] || {
    echo "Package повреждён: отсутствует appsettings.json" >&2
    exit 1
}
[[ -f "$source_service" ]] || {
    echo "Не найден webassist.service: $source_service" >&2
    exit 1
}
[[ -f "$runtime_helper" ]] || {
    echo "Package повреждён: отсутствует runtime-dependencies.sh" >&2
    exit 1
}

[[ -f "$source_app/appsettings.example.json" && -f "$config_helper" ]] || {
    echo "Package повреждён: отсутствует configuration example или lifecycle helper." >&2
    exit 1
}

for command_name in systemctl groupadd groupdel useradd userdel usermod getent install sha256sum cmp mktemp ln; do
    command -v "$command_name" >/dev/null 2>&1 || {
        echo "Не найдена обязательная системная команда: $command_name" >&2
        exit 1
    }
done

# shellcheck source=/dev/null
source "$runtime_helper"
# shellcheck source=/dev/null
source "$config_helper"
ensure_webassistant_runtime_dependencies

if ! getent group webassist >/dev/null 2>&1; then
    groupadd --system webassist
fi
if ! id webassist >/dev/null 2>&1; then
    echo "Создание учётной записи службы webassist."
    nologin_shell="$(command -v nologin || true)"
    [[ -n "$nologin_shell" ]] || nologin_shell="/sbin/nologin"
    useradd --system --gid webassist --home-dir "$data_dir" --no-create-home --shell "$nologin_shell" webassist
fi

for scanner_group in scanner scaner lp; do
    if getent group "$scanner_group" >/dev/null 2>&1; then
        usermod -a -G "$scanner_group" webassist
    fi
done

# До остановки установленной службы проверяем загрузку от её имени.
echo "Учётная запись службы:"
id webassist
airscan_library="$(webassistant_airscan_library)" || {
    echo "Не найдена библиотека sane-airscan после подготовки зависимостей." >&2
    exit 1
}
if ! webassistant_airscan_loadable "$airscan_library" webassist; then
    echo "Не удалось загрузить библиотеку sane-airscan от имени webassist. Проверьте права доступа и динамические зависимости." >&2
    exit 1
fi
echo "Регистрация драйверов SANE и права службы определяются административной конфигурацией; для диагностики используйте scanimage -L от имени webassist."

# Сначала останавливаем службу и устойчиво сохраняем прежние настройки.
# Ошибка сохранения не позволяет удалять прежний payload.
[[ ! -L "$install_dir" ]] || { echo "Недопустимая ссылка на installation root." >&2; exit 1; }
webassistant_stop_installed_service
webassistant_config_install

mkdir -p -- "$install_dir" "$log_dir" "$data_dir"
(
    shopt -s dotglob nullglob
    rm -rf -- "$install_dir"/*
    for item in "$source_app"/*; do
        case "${item##*/}" in
            appsettings*.json) continue ;;
        esac
        cp -a -- "$item" "$install_dir"/
    done
)
chmod 0755 -- "$install_dir/WebAssistant"

chown -R root:root -- "$install_dir"
chown -R webassist:webassist -- "$log_dir" "$data_dir"
chmod 0750 -- "$log_dir" "$data_dir"

install -m 0644 -- "$source_service" "$service_unit"
systemctl daemon-reload
systemctl enable webassist.service
systemctl restart webassist.service

if ! systemctl is-active --quiet webassist.service; then
    systemctl status webassist.service --no-pager >&2 || true
    journalctl -u webassist.service -n 100 --no-pager >&2 || true
    exit 1
fi

echo "WebAssistant установлен в $install_dir"
echo "Настройки: $config_file"
