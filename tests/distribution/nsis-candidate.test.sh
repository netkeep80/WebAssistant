#!/usr/bin/env bash
set -euo pipefail

root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../.." && pwd)"
tmp="$(mktemp -d)"
trap 'rm -rf -- "$tmp"' EXIT
product="$tmp/product"
mkdir -p "$product/build/windows/nsis" "$product/build/common" "$product/src/WebAssistant" "$tmp/bin"
cp "$root/webassist/build/windows/nsis/"{package.sh,installer.nsi} "$product/build/windows/nsis/"
cp "$root/webassist/build/common/"{write-provenance.sh,default-appsettings.json,appsettings.example.json} "$product/build/common/"
printf '0.3.105\n' > "$product/VERSION"
bash -n "$product/build/windows/nsis/package.sh"
export FIXTURE_PRODUCT="$product"

# Подменяем только внешние инструменты; producer, provenance и файловая система реальные.
cat > "$tmp/bin/dotnet" <<'DOTNET'
#!/usr/bin/env bash
set -euo pipefail
if [[ "$1" == --version ]]; then
    echo 10.0.403
    exit 0
fi
project=
out=
ico=
logo=
while (( $# )); do
    case "$1" in
        --project) project="$2"; shift;;
        *.csproj) project="$1";;
        --output) out="$2"; shift;;
        --ico) ico="$2"; shift;;
        --logo) logo="$2"; shift;;
    esac
    shift
done
case "$project" in
    *ProductMetadataResolver*)
        name=WebAssistant
        [[ "${MOCK_MODE:-}" != metadata ]] || name='bad"$value'
        {
            echo metadataMode=defaults
            for key in applicationName installerBaseName fileDescription companyName copyright; do
                value=WebAssistant
                [[ "$key" != applicationName ]] || value="$name"
                printf '%sBase64=%s\n' "$key" "$(printf '%s' "$value" | base64 -w0)"
            done
            printf 'metadataInputSha256=%064d\neffectiveMetadataSha256=%064d\n' 0 0
        } > "$out";;
    *UpgradePreflight*)
        printf 'MZpreflight' > "$out/WebAssistant.UpgradePreflight.exe";;
    *IconGenerator*)
        printf 'ico' > "$ico"
        printf 'logo' > "$logo";;
    *WebAssistant.csproj)
        mkdir -p "$out/runtimes/win-x64/native"
        printf 'MZapp' > "$out/WebAssistant.exe"
        printf 'DLL' > "$out/runtimes/win-x64/native/dependency.dll"
        printf 'must not be installed in Program Files' > "$out/appsettings.json"
        printf 'old example' > "$out/appsettings.example.json"
        if [[ "${MOCK_MODE:-}" == collision ]]; then
            printf 'duplicate' > "$out/webassistant.exe"
        fi
        if [[ "${MOCK_MODE:-}" == reserved ]]; then
            printf 'duplicate' > "$out/Uninstall.exe"
        fi;;
    *) echo "Unexpected mock project: $project" >&2; exit 1;;
esac
DOTNET
cat > "$tmp/bin/makensis" <<'MAKENSIS'
#!/usr/bin/env bash
set -euo pipefail
if [[ "$1" == -VERSION ]]; then
    echo v3.09-4
    exit 0
fi
[[ "$*" == "-V2 -INPUTCHARSET UTF8 installer.nsi" ]]
test -s branding/webassistant-icon.ico
test -s app/WebAssistant.exe
test -s app/WebAssistant.UpgradePreflight.exe
test ! -e app/appsettings.json
test ! -e app/appsettings.example.json
seed="$FIXTURE_PRODUCT/build/common/default-appsettings.json"
[[ ! -f "$FIXTURE_PRODUCT/src/WebAssistant/appsettings.json" ]] || seed="$FIXTURE_PRODUCT/src/WebAssistant/appsettings.json"
cmp "$seed" config/appsettings.json
cmp "$FIXTURE_PRODUCT/build/common/appsettings.example.json" config/appsettings.example.json
grep -Fq 'Delete "$INSTDIR\runtimes\win-x64\native\dependency.dll"' remove-files.nsh
grep -Fq 'Delete "$INSTDIR\WebAssistant.UpgradePreflight.exe"' remove-files.nsh
grep -Fq '!insertmacro CheckDirectory "$INSTDIR\runtimes\win-x64\native"' check-dirs.nsh
grep -Fq 'RequestExecutionLevel admin' installer.nsi
grep -Fq 'CRCCheck force' installer.nsi
# Регрессия прежней блокировки сохранённого состояния и scope удаления.
! grep -Fq '!insertmacro RequireAbsent "$APPDATA\WebAssistant"' installer.nsi
grep -Fq '!insertmacro EnsureStateDirectory "$APPDATA\WebAssistant\config"' installer.nsi
grep -Fq '!insertmacro EnsureStateDirectory "$APPDATA\WebAssistant\logs"' installer.nsi
grep -Fq '!insertmacro EnsureStateDirectory "$APPDATA\WebAssistant\data"' installer.nsi
grep -Fq 'SetOverwrite off' installer.nsi
grep -Fq '!insertmacro RemoveKnownFile "$APPDATA\WebAssistant\config\appsettings.example.json"' installer.nsi
grep -Fq '!insertmacro CheckFreeInstallation' installer.nsi
! grep -iFq 'msiexec' installer.nsi
! grep -Eq '^[[:space:]]*RMDir[[:space:]]+/r' installer.nsi
[[ "${MOCK_MODE:-}" != compile-fail ]] || exit 17
artifact="$(sed -n 's/^!define WA_ARTIFACT "\(.*\)"$/\1/p' metadata.nsh)"
[[ "$artifact" == WebAssistant-win-x64-nsis-0.3.105.exe ]]
printf 'MZmock-candidate' > "$artifact"
MAKENSIS
chmod +x "$tmp/bin/"*
export PATH="$tmp/bin:$PATH"
export WEBASSISTANT_SOURCE_SHA=0123456789012345678901234567890123456789
producer="$product/build/windows/nsis/package.sh"
artifact=WebAssistant-win-x64-nsis-0.3.105.exe
bash "$producer" "$tmp/default"
(cd "$tmp/default" && sha256sum -c "$artifact.sha256")
grep -Fq '"rid": "win-x64"' "$tmp/default/$artifact.provenance.json"
grep -Fq '"configMode": "generated-default"' "$tmp/default/$artifact.provenance.json"
grep -Fq '"packageEntrypoint": "build/windows/nsis/package.sh"' "$tmp/default/$artifact.provenance.json"
printf '{"test":"source seed"}\n' > "$product/src/WebAssistant/appsettings.json"
bash "$producer" "$tmp/custom"
(cd "$tmp/custom" && sha256sum -c "$artifact.sha256")
grep -Fq '"configMode": "source-appsettings"' "$tmp/custom/$artifact.provenance.json"
if bash "$producer" "$tmp/custom"; then
    echo 'Existing output was accepted' >&2
    exit 1
fi
(cd "$tmp/custom" && sha256sum -c "$artifact.sha256")
for mode in metadata collision reserved compile-fail; do
    if MOCK_MODE="$mode" bash "$producer" "$tmp/fail-$mode"; then
        echo "Unexpected success: $mode" >&2
        exit 1
    fi
    [[ -z "$(find "$tmp/fail-$mode" -mindepth 1 -print -quit)" ]]
done
echo 'NSIS candidate packaging orchestration with mocked tools: PASS'
