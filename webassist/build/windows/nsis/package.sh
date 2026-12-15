#!/usr/bin/env bash
set -euo pipefail

# A2a: тестовая установка в свободный Program Files root, включая ручной переход после WiX/MSI.
root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../../.." && pwd)"
out="$(realpath -m -- "${1:-$root/artifacts/windows-nsis-candidate}")"
fail() { printf '%s\n' "$*" >&2; exit 1; }
[[ "$(uname -s)" == Linux ]] || fail "Требуется Linux."
for tool in dotnet makensis base64 sha256sum stat find od realpath; do
    command -v "$tool" >/dev/null || fail "Отсутствует $tool."
done
cd "$root"
sdk="$(dotnet --version)"
[[ "$sdk" == 10.* ]] || fail "Требуется активный .NET SDK 10."
nsis_version="$(makensis -VERSION)"
[[ "$nsis_version" =~ ^v?3\.09(-[0-9]+)?$ ]] || fail "Для A2a требуется NSIS 3.09."
version="$(<"$root/VERSION")"
[[ "$version" =~ ^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$ ]] || fail "Некорректный VERSION."
IFS=. read -r major minor patch <<< "$version"
for part in "$major" "$minor" "$patch"; do
    [[ ${#part} -le 5 ]] && (( part <= 65535 )) || fail "VERSION не помещается в PE version."
done
mkdir -p -- "$out"
work="$(mktemp -d "$out/.nsis-stage.XXXXXX")"
trap 'rm -rf -- "$work"' EXIT
mkdir -p "$work/app" "$work/preflight" "$work/branding" "$work/config"

dotnet run --project "$root/build/common/ProductMetadataResolver/ProductMetadataResolver.csproj" --configuration Release -- \
    --defaults "$root/build/common/product-metadata.defaults.json" \
    --override "$root/src/WebAssistant/product-metadata.json" \
    --output "$work/metadata.env"

declare -A meta=()
while IFS= read -r line; do
    key="${line%%=*}"
    [[ "$key" =~ ^[A-Za-z][A-Za-z0-9]*$ && -z "${meta[$key]+x}" ]] || fail "Некорректный metadata key."
    meta["$key"]="${line#*=}"
done < "$work/metadata.env"
for key in metadataMode applicationNameBase64 installerBaseNameBase64 fileDescriptionBase64 companyNameBase64 copyrightBase64 metadataInputSha256 effectiveMetadataSha256; do
    [[ -n "${meta[$key]:-}" ]] || fail "Не хватает metadata: $key."
done
[[ "${meta[metadataMode]}" == defaults || "${meta[metadataMode]}" == override ]] || fail "Некорректный metadataMode."
for key in metadataInputSha256 effectiveMetadataSha256; do
    [[ "${meta[$key]}" =~ ^[a-f0-9]{64}$ ]] || fail "Некорректный metadata hash."
done
decode() { printf '%s' "$1" | base64 --decode; }
name="$(decode "${meta[applicationNameBase64]}")"
basename="$(decode "${meta[installerBaseNameBase64]}")"
description="$(decode "${meta[fileDescriptionBase64]}")"
company="$(decode "${meta[companyNameBase64]}")"
copyright="$(decode "${meta[copyrightBase64]}")"
[[ "$basename" =~ ^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$ ]] || fail "Некорректный basename."
# Строки уже валидированы общим resolver. Не допускаем физические переносы строк.
for value in "$name" "$description" "$company" "$copyright"; do
    [[ -n "$value" && ! "$value" =~ [[:cntrl:]] ]] || fail "Некорректный metadata literal."
done
# NSIS 3.09: препроцессор сначала раскрывает U+24, затем разбирает кавычки.
# Генерируем непосредственно команды, не !define с повторным раскрытием значения.
# В PE сохраняется один $, в runtime strings $$ компилируется в один $.
nsis_literal() {
    local kind="$1" value="$2" i ch
    for ((i=0; i<${#value}; i++)); do
        ch="${value:i:1}"
        case "$ch" in
            '$')
                printf '%s' '${U+24}'
                if [[ "$kind" == runtime ]]; then printf '%s' '${U+24}'; fi;;
            '"'|$'\x27'|$'\x60') printf '%s%s' '${U+24}\' "$ch";;
            *) printf '%s' "$ch";;
        esac
    done
}
# Один Windows argv: слеши перед кавычкой удваиваются плюс escape,
# перед закрывающей кавычкой — удваиваются. Не вызываем cmd.exe.
windows_arg() {
    local value="$1" i ch slashes=''
    printf '"'
    for ((i=0; i<${#value}; i++)); do
        ch="${value:i:1}"
        case "$ch" in
            \\) slashes+='\' ;;
            '"') printf '%s%s\\"' "$slashes" "$slashes"; slashes='' ;;
            *) printf '%s%s' "$slashes" "$ch"; slashes='' ;;
        esac
    done
    printf '%s%s"' "$slashes" "$slashes"
}
export ProductApplicationName="$name" ProductDisplayName="$name" ProductFileDescription="$description" ProductCompanyName="$company" ProductCopyright="$copyright"
artifact="$basename-win-x64-nsis-$version.exe"
for f in "$artifact" "$artifact.sha256" "$artifact.provenance.json"; do
    [[ ! -e "$out/$f" && ! -L "$out/$f" ]] || fail "Артефакт уже существует: $f."
done

dotnet publish "$root/src/WebAssistant/WebAssistant.csproj" --configuration Release --runtime win-x64 --self-contained true "-p:ProductVersion=$version" --output "$work/app"
dotnet publish "$root/build/windows/upgrade-preflight/WebAssistant.UpgradePreflight.csproj" --configuration Release --runtime win-x64 --self-contained true -p:PublishSingleFile=true -p:PublishTrimmed=true --output "$work/preflight"
dotnet run --project "$root/build/windows/installer/branding/WebAssistant.IconGenerator/WebAssistant.IconGenerator.csproj" --configuration Release -- --input "$root/build/windows/installer/branding/webassistant-icon.svg" --ico "$work/branding/webassistant-icon.ico" --logo "$work/branding/webassistant-logo.png"
for f in "$work/app/WebAssistant.exe" "$work/preflight/WebAssistant.UpgradePreflight.exe"; do
    [[ -s "$f" && "$(od -An -tx1 -N2 "$f" | tr -d '[:space:]')" == 4d5a ]] || fail "Не сформирован Windows PE payload."
done
test -s "$work/branding/webassistant-icon.ico"
test -s "$work/branding/webassistant-logo.png"
if [[ -f "$root/src/WebAssistant/appsettings.json" ]]; then
    cp -- "$root/src/WebAssistant/appsettings.json" "$work/config/appsettings.json"
    config_mode=source-appsettings
else
    cp -- "$root/build/common/default-appsettings.json" "$work/config/appsettings.json"
    config_mode=generated-default
fi
cp -- "$root/build/common/appsettings.example.json" "$work/config/appsettings.example.json"
rm -f -- "$work/app/appsettings.json" "$work/app/appsettings.example.json"
[[ ! -e "$work/app/WebAssistant.UpgradePreflight.exe" && ! -e "$work/app/uninstall.exe" ]] || fail "Коллизия служебного имени."
cp -- "$work/preflight/WebAssistant.UpgradePreflight.exe" "$work/app/"

# Удалять только известный состав поставки, никогда не рекурсивно.
declare -A paths=()
find "$work/app" -mindepth 1 -print0 > "$work/entries"
: > "$work/remove-files.nsh"
: > "$work/check-dirs.nsh"
: > "$work/remove-dirs.nsh"
while IFS= read -r -d '' entry; do
    rel="${entry#"$work/app/"}"
    [[ "$rel" =~ ^[A-Za-z0-9._/-]+$ && ! -L "$entry" ]] || fail "Недопустимый путь Windows payload."
    IFS=/ read -ra parts <<< "$rel"
    for part in "${parts[@]}"; do
        [[ "$part" != *. ]] || fail "Путь оканчивается точкой."
        stem="${part%%.*}"
        case "${stem^^}" in CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9]) fail "Зарезервированное имя Windows.";; esac
    done
    folded="${rel,,}"
    [[ "$folded" != uninstall.exe ]] || fail "Коллизия имени uninstaller."
    [[ -z "${paths[$folded]+x}" ]] || fail "Коллизия регистра Windows payload."
    paths["$folded"]=1
    win="${rel//\//\\}"
    if [[ -d "$entry" ]]; then
        printf '  !insertmacro CheckDirectory "$INSTDIR\\%s"\n' "$win" >> "$work/check-dirs.nsh"
    elif [[ -f "$entry" ]]; then
        printf '  ClearErrors\n  Delete "$INSTDIR\\%s"\n  IfErrors failed\n' "$win" >> "$work/remove-files.nsh"
    else
        fail "Недопустимый тип Windows payload."
    fi
done < "$work/entries"
find "$work/app" -depth -mindepth 1 -type d -print0 > "$work/dirs"
while IFS= read -r -d '' dir; do
    rel="${dir#"$work/app/"}"
    win="${rel//\//\\}"
    printf '  !insertmacro RemoveDirectory "$INSTDIR\\%s"\n' "$win" >> "$work/remove-dirs.nsh"
done < "$work/dirs"
{
    printf '!define WA_VERSION "%s"\n' "$version"
    printf '!define WA_ARTIFACT "%s"\n' "$artifact"
    printf 'Name "%s"\n' "$(nsis_literal runtime "$name")"
    printf 'Caption "%s — кандидат NSIS"\n' "$(nsis_literal runtime "$name")"
} > "$work/metadata.nsh"
{
    printf 'VIAddVersionKey /LANG=1049 "ProductName" "%s"\n' "$(nsis_literal pe "$name")"
    printf 'VIAddVersionKey /LANG=1049 "FileDescription" "%s"\n' "$(nsis_literal pe "$description")"
    printf 'VIAddVersionKey /LANG=1049 "CompanyName" "%s"\n' "$(nsis_literal pe "$company")"
    printf 'VIAddVersionKey /LANG=1049 "LegalCopyright" "%s"\n' "$(nsis_literal pe "$copyright")"
} > "$work/metadata-version.nsh"
{
    printf '  StrCpy $R1 "%s"\n' "$(nsis_literal runtime "$(windows_arg "$name")")"
    printf '  StrCpy $R2 "%s"\n' "$(nsis_literal runtime "$(windows_arg "$description")")"
    printf '  StrCpy $R3 "%s"\n' "$(nsis_literal runtime "$name")"
    printf '  StrCpy $R4 "%s"\n' "$(nsis_literal runtime "$description")"
    printf '  StrCpy $R5 "%s"\n' "$(nsis_literal runtime "$company")"
} > "$work/metadata-runtime.nsh"
cp -- "$root/build/windows/nsis/installer.nsi" "$work/installer.nsi"
(cd "$work" && makensis -V2 -INPUTCHARSET UTF8 installer.nsi)
[[ -s "$work/$artifact" && "$(od -An -tx1 -N2 "$work/$artifact" | tr -d '[:space:]')" == 4d5a ]] || fail "NSIS EXE не сформирован."
bash "$root/build/common/write-provenance.sh" "$work/$artifact" "$version" "${WEBASSISTANT_SOURCE_SHA:-unknown}" win-x64 "$sdk" "$config_mode" build/windows/nsis/package.sh "${meta[metadataMode]}" "$name" "$basename" "${meta[metadataInputSha256]}" "${meta[effectiveMetadataSha256]}" >/dev/null
(cd "$work" && sha256sum -c "$artifact.sha256")
for f in "$artifact" "$artifact.sha256" "$artifact.provenance.json"; do
    ln -- "$work/$f" "$out/$f"
done
printf 'NSIS A2b: %s; SDK=%s; makensis=%s; установка NOT RUN\n' "$artifact" "$sdk" "$nsis_version"
