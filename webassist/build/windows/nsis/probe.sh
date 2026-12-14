#!/usr/bin/env bash
set -euo pipefail

# Изолированная проверка сборки. Результат не является установщиком и не публикуется.
root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../../.." && pwd)"
[[ "$(uname -s)" == Linux ]] || { echo "Для опыта нужен Linux." >&2; exit 1; }
for cmd in dotnet makensis sha256sum stat od find wc; do
  command -v "$cmd" >/dev/null || { echo "Отсутствует обязательный инструмент: $cmd" >&2; exit 1; }
done
sdk="$(dotnet --version)"
[[ "$sdk" == 10.* ]] || { echo "Требуется активный .NET SDK 10." >&2; exit 1; }
version="$(cat "$root/VERSION")"
[[ "$version" =~ ^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$ ]] || exit 1
printf "SDK=%s; VERSION=%s; source=%s\n" "$sdk" "$version" "${WEBASSISTANT_SOURCE_SHA:-unknown}"
makensis -VERSION
work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
mkdir -p "$work/app" "$work/preflight" "$work/branding"

dotnet publish "$root/src/WebAssistant/WebAssistant.csproj" --configuration Release --runtime win-x64 --self-contained true "-p:ProductVersion=$version" --output "$work/app"
dotnet publish "$root/build/windows/upgrade-preflight/WebAssistant.UpgradePreflight.csproj" --configuration Release --runtime win-x64 --self-contained true -p:PublishSingleFile=true -p:PublishTrimmed=true --output "$work/preflight"
dotnet run --project "$root/build/windows/installer/branding/WebAssistant.IconGenerator/WebAssistant.IconGenerator.csproj" --configuration Release -- --input "$root/build/windows/installer/branding/webassistant-icon.svg" --ico "$work/branding/webassistant-icon.ico" --logo "$work/branding/webassistant-logo.png"

for f in "$work/app/WebAssistant.exe" "$work/preflight/WebAssistant.UpgradePreflight.exe"; do
  test -s "$f"
  [[ "$(od -An -tx1 -N2 "$f" | tr -d '[:space:]')" == 4d5a ]] || { echo "Не обнаружена сигнатура MZ." >&2; exit 1; }
done
test -s "$work/branding/webassistant-icon.ico"
test -s "$work/branding/webassistant-logo.png"

# В EXE включается реальный payload, но запуск намеренно запрещён.
# Не изменяет систему, не регистрирует службу, не выдаёт себя за продуктовый EXE.
cat > "$work/probe.nsi" <<'NSIS'
Unicode true
Name "WebAssistant build probe - NOT an installer"
OutFile "nsis-build-probe.exe"
Icon "branding/webassistant-icon.ico"
RequestExecutionLevel user
SilentInstall silent
Function .onInit
  SetErrorLevel 1
  Abort
FunctionEnd
Section
  InitPluginsDir
  SetOutPath "$PLUGINSDIR\app"
  File /r "app/*"
  SetOutPath "$PLUGINSDIR\preflight"
  File "preflight/WebAssistant.UpgradePreflight.exe"
SectionEnd
NSIS
(cd "$work" && makensis -V2 probe.nsi)
test -s "$work/nsis-build-probe.exe"
[[ "$(od -An -tx1 -N2 "$work/nsis-build-probe.exe" | tr -d '[:space:]')" == 4d5a ]]
printf "payload_files=%s; probe_bytes=%s; probe_sha256=%s\n" "$(find "$work/app" -type f | wc -l)" "$(stat -c %s "$work/nsis-build-probe.exe")" "$(sha256sum "$work/nsis-build-probe.exe" | cut -d ' ' -f1)"
echo "NSIS_BUILD_FEASIBILITY=PASS (только сборка; установка не проверялась)"
