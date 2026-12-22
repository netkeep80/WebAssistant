#!/usr/bin/env bash
set -euo pipefail

if [[ "${EUID:-$(id -u)}" -ne 0 ]]; then
    echo "Запустите uninstall.sh от root." >&2
    exit 1
fi

purge_data=false
purge_config=false
for argument in "$@"; do
    case "$argument" in
        --purge-data) purge_data=true ;;
        --purge-config) purge_config=true ;;
        *) echo "Использование: $0 [--purge-data] [--purge-config]" >&2; exit 2 ;;
    esac
done

script_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
install_dir="/opt/webassist"
config_dir="/etc/webassist"
[[ -f "$script_dir/configuration-lifecycle.sh" ]] || {
    echo "Package повреждён: отсутствует configuration-lifecycle.sh" >&2
    exit 1
}
# shellcheck source=/dev/null
source "$script_dir/configuration-lifecycle.sh"

[[ ! -L "$install_dir" ]] || { echo "Недопустимая ссылка на installation root." >&2; exit 1; }
webassistant_stop_installed_service
if [[ "$purge_config" == false ]]; then
    # Также защищает legacy config, если новый uninstall запущен до upgrade.
    webassistant_config_preserve_legacy
fi
systemctl disable webassist.service >/dev/null 2>&1 || true
rm -f -- /etc/systemd/system/webassist.service
systemctl daemon-reload
systemctl reset-failed webassist.service >/dev/null 2>&1 || true
rm -rf -- "$install_dir"

userdel webassist >/dev/null 2>&1 || true
groupdel webassist >/dev/null 2>&1 || true

if [[ "$purge_config" == true ]]; then
    rm -rf -- "$config_dir"
    echo "Постоянная конфигурация удалена по явному запросу."
else
    echo "Постоянная конфигурация сохранена: $config_dir"
fi

if [[ "$purge_data" == true ]]; then
    rm -rf -- /var/log/webassistant /var/lib/webassistant
    echo "WebAssistant удалён вместе с журналами и данными."
else
    echo "WebAssistant удалён. /var/log/webassistant и /var/lib/webassistant сохранены."
fi
