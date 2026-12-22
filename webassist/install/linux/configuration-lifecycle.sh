#!/usr/bin/env bash
# Общий жизненный цикл конфигурации канонических install.sh и uninstall.sh.
# Вызывается от root после остановки службы.

webassistant_config_regular() {
    if [[ ! -f "$1" || -L "$1" ]]; then
        echo "Ожидался обычный файл конфигурации без символической ссылки: $1" >&2
        return 1
    fi
}

webassistant_config_directory() {
    if [[ -L "$config_dir" || ( -e "$config_dir" && ! -d "$config_dir" ) ]]; then
        echo "Недопустимый каталог постоянной конфигурации: $config_dir" >&2
        return 1
    fi
    mkdir -p -- "$config_dir" || return 1
    chown root:webassist -- "$config_dir" || return 1
    chmod 0750 -- "$config_dir"
}

# Публикация через временный файл в том же каталоге. Без replace даже
# если целевой файл неожиданно появился после проверки.
webassistant_config_publish() {
    local source="$1" destination="$2" owner="$3" mode="$4" replace="${5:-no}" temporary
    webassistant_config_regular "$source" || return 1
    temporary="$(mktemp "$config_dir/.config.XXXXXXXX")" || return 1
    if ! { cp -- "$source" "$temporary" &&
           chown "$owner" -- "$temporary" &&
           chmod "$mode" -- "$temporary" &&
           if [[ "$replace" == yes ]]; then
               mv -T -- "$temporary" "$destination"
           else
               ln -T -- "$temporary" "$destination"
           fi; }; then
        rm -f -- "$temporary"
        return 1
    fi
    rm -f -- "$temporary"
}

webassistant_config_preserve_legacy() {
    local legacy name destination digest backup
    for legacy in "$install_dir"/appsettings*.json; do
        [[ -e "$legacy" || -L "$legacy" ]] || continue
        name="${legacy##*/}"
        [[ "${name,,}" != appsettings.example.json ]] || continue
        webassistant_config_regular "$legacy" || return 1
        webassistant_config_directory || return 1
        destination="$config_dir/$name"
        if [[ ! -e "$destination" && ! -L "$destination" ]]; then
            webassistant_config_publish "$legacy" "$destination" root:webassist 0640 || return 1
            echo "Сохранена прежняя конфигурация: $destination"
        else
            webassistant_config_regular "$destination" || return 1
            if ! cmp -s -- "$legacy" "$destination"; then
                digest="$(sha256sum < "$legacy")" || return 1
                backup="$config_dir/legacy-$name-${digest%% *}.bak"
                if [[ -e "$backup" || -L "$backup" ]]; then
                    webassistant_config_regular "$backup" || return 1
                    cmp -s -- "$legacy" "$backup" || return 1
                else
                    webassistant_config_publish "$legacy" "$backup" root:root 0600 || return 1
                fi
                echo "Постоянная конфигурация сохранена; прежние отличающиеся байты: $backup"
            fi
        fi
    done
}

webassistant_config_install() {
    local source name destination active
    webassistant_config_directory || return 1
    webassistant_config_preserve_legacy || return 1
    for source in "$source_app"/appsettings*.json; do
        [[ -e "$source" || -L "$source" ]] || continue
        name="${source##*/}"
        [[ "${name,,}" != appsettings.example.json ]] || continue
        webassistant_config_regular "$source" || return 1
        destination="$config_dir/$name"
        if [[ ! -e "$destination" && ! -L "$destination" ]]; then
            webassistant_config_publish "$source" "$destination" root:webassist 0640 || return 1
        fi
    done
    # При reinstall группа службы может получить новый GID. Рабочие файлы
    # остаются root-owned и доступны службе только на чтение.
    for active in "$config_dir"/appsettings*.json; do
        [[ -e "$active" || -L "$active" ]] || continue
        name="${active##*/}"
        [[ "${name,,}" != appsettings.example.json ]] || continue
        webassistant_config_regular "$active" || return 1
        chown root:webassist -- "$active" || return 1
        chmod 0640 -- "$active" || return 1
    done
    webassistant_config_regular "$config_dir/appsettings.json" || return 1
    webassistant_config_publish "$source_app/appsettings.example.json" "$config_dir/appsettings.example.json" root:webassist 0640 yes
}

webassistant_stop_installed_service() {
    local state
    state="$(systemctl show --property=LoadState --value webassist.service)" || return 1
    if [[ "$state" != not-found ]]; then
        systemctl stop webassist.service
    fi
}
