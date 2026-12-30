#!/usr/bin/env bash
set -euo pipefail

root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../.." && pwd)"
tmp="$(mktemp -d)"
trap 'rm -rf -- "$tmp"' EXIT
product="$tmp/product"
mkdir -p "$product/build/windows/nsis" "$product/build/common" "$product/src/WebAssistant" "$tmp/bin"
cp "$root/webassist/build/windows/nsis/"{package.sh,installer.nsi,NsisPackager.csproj,Program.cs} "$product/build/windows/nsis/"
cp "$root/webassist/build/common/"{write-provenance.sh,default-appsettings.json,appsettings.example.json} "$product/build/common/"
printf '0.3.105\n' > "$product/VERSION"
bash -n "$product/build/windows/nsis/package.sh"
export FIXTURE_PRODUCT="$product"
export FIXTURE_METADATA='Тест "имя" '\''апостроф'\'' `метка` $INSTDIR ${WA_VERSION} $%PATH% $(^Name) $$ $\n \" конец\'
# Опционально используем реальный компилятор и настоящий ICO (фиктивный payload не устанавливать).
if [[ "${NSIS_NATIVE_COMPILER:-0}" == 1 ]]; then
    export REAL_MAKENSIS="$(command -v makensis)" REAL_DOTNET="$(command -v dotnet)" FIXTURE_SOURCE="$root"
    test -x "$REAL_MAKENSIS" && test -x "$REAL_DOTNET"
else
    unset REAL_MAKENSIS REAL_DOTNET
fi

# Подменяем только внешние инструменты; producer, provenance и файловая система реальные.
cat > "$tmp/bin/fixture-dotnet" <<'DOTNET'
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
        [[ "${MOCK_MODE:-}" != metadata ]] || name="$FIXTURE_METADATA"
        [[ "${MOCK_MODE:-}" != control ]] || name=$'bad\n!error injected'
        {
            echo metadataMode=defaults
            for key in applicationName installerBaseName fileDescription companyName copyright; do
                value=WebAssistant
                [[ "$key" == installerBaseName ]] || value="$name"
                printf '%sBase64=%s\n' "$key" "$(printf '%s' "$value" | base64 -w0)"
            done
            printf 'metadataInputSha256=%064d\neffectiveMetadataSha256=%064d\n' 0 0
        } > "$out";;
    *UpgradePreflight*)
        printf 'MZpreflight' > "$out/WebAssistant.UpgradePreflight.exe";;
    *IconGenerator*)
        if [[ -n "${REAL_DOTNET:-}" ]]; then
            "$REAL_DOTNET" run --project "$FIXTURE_SOURCE/webassist/build/windows/installer/branding/WebAssistant.IconGenerator/WebAssistant.IconGenerator.csproj" --configuration Release -- --input "$FIXTURE_SOURCE/webassist/build/windows/installer/branding/webassistant-icon.svg" --ico "$ico" --logo "$logo"
        else
            printf 'ico' > "$ico"
            printf 'logo' > "$logo"
        fi;;
    *WebAssistant.csproj)
        if [[ "${MOCK_MODE:-}" == metadata ]]; then
            [[ "$ProductApplicationName" == "$FIXTURE_METADATA" && "$ProductFileDescription" == "$FIXTURE_METADATA" && "$ProductCompanyName" == "$FIXTURE_METADATA" && "$ProductCopyright" == "$FIXTURE_METADATA" ]]
        fi
        mkdir -p "$out/runtimes/win-x64/native"
        printf 'MZapp' > "$out/WebAssistant.exe"
        printf 'MZworker' > "$out/NAPS2.Worker.exe"
        printf 'DLL' > "$out/runtimes/win-x64/native/dependency.dll"
        printf 'must not be installed in Program Files' > "$out/appsettings.json"
        printf 'old example' > "$out/appsettings.example.json"
        if [[ "${MOCK_MODE:-}" == collision ]]; then
            printf 'duplicate' > "$out/webassistant.exe"
        fi
        if [[ "${MOCK_MODE:-}" == reserved ]]; then
            printf 'duplicate' > "$out/Uninstall.exe"
        fi
        if [[ "${MOCK_MODE:-}" == symlink ]]; then
            ln -s WebAssistant.exe "$out/link.dll"
        fi
        if [[ "${MOCK_MODE:-}" == fifo ]]; then
            mkfifo "$out/pipe.dll"
        fi;;
    *) echo "Unexpected mock project: $project" >&2; exit 1;;
esac
DOTNET
cat > "$tmp/bin/makensis" <<'MAKENSIS'
#!/usr/bin/env bash
set -euo pipefail
if [[ "$1" == -VERSION ]]; then
    if [[ -n "${REAL_MAKENSIS:-}" ]]; then exec "$REAL_MAKENSIS" -VERSION; fi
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
# grep возвращает 1 только при отсутствии совпадения. Ошибка чтения тоже должна прервать тест.
reject_match() {
    if grep "$@"; then
        printf 'Запрещённая конструкция в установщике: %s\n' "$*" >&2
        return 1
    else
        [[ $? == 1 ]]
    fi
}
grep -Fq 'RequestExecutionLevel admin' installer.nsi
grep -Fq '!define MUI_UNICON "branding\webassistant-icon.ico"' installer.nsi
sed -n '/^Section "WebAssistant"$/,/^SectionEnd$/p' installer.nsi |
    sed -n '/^done:$/,$p' | grep -Fq 'WriteRegStr HKLM "${ARP}" "DisplayIcon" "$INSTDIR\uninstall.exe,0"'
# Ошибка удаления должна закрыть мастер с ошибкой и без страницы «Удаление прервано».
sed -n '/^Section "Uninstall"$/,/^SectionEnd$/p' installer.nsi |
    awk '/WebAssistant-UpgradePreflight\.log/ && /повторите удаление/ { hint=1 }
         /^failed:$/ { failed=1 }
         /SetErrorLevel 1$/ && failed { error=1 }
         /MessageBox .*\$FailureReason.*\/SD IDOK/ && error { shown=1 }
         /^  Quit$/ && shown { quit=1 }
         /^  Abort/ { abort=1 }
         END { exit !(hint && quit && !abort) }'
grep -Fq 'CRCCheck force' installer.nsi
# Native Windows makensis splits File wildcards on backslashes, not forward slashes.
# Linux makensis also accepts the documented NSIS source path syntax.
grep -Fxq '  File /r "app\*"' installer.nsi
grep -Eq '^[[:space:]]+File "config\\appsettings.json"$' installer.nsi
grep -Eq '^[[:space:]]+File "config\\appsettings.example.json"$' installer.nsi
# IntOp returns decimal text; the directory kind literal is hexadecimal.
grep -Fxq '    ${If} $2 <> ${KIND}' installer.nsi
reject_match -Fq '${If} $2 != ${KIND}' installer.nsi
sed -n '/^Function \.onInit$/,/^FunctionEnd$/p' installer.nsi |
    grep -F 'MessageBox MB_OK|MB_ICONSTOP' | grep -F '«$ProductDisplayName»' | grep -Fq '$FailureReason'
grep -Fq 'StrCpy $ProductDisplayName $R3' installer.nsi
reject_match -Fq 'StrCpy $RemovalName $ProductDisplayName' installer.nsi
grep -Fq 'StrCpy $RemovalName "«$HelperReason»"' installer.nsi
grep -Fq 'приложение $RemovalName' installer.nsi
# Check the generated allow-list before stopping the service, including nested files.
grep -Fq 'StrCmp $1 "WebAssistant.exe" known_' check-dirs.nsh
grep -Fq 'StrCmp $1 "uninstall.exe" known_' check-dirs.nsh
sed -n '/^Section "Uninstall"/,/--stop-nsis/p' installer.nsi | grep -Fq '!include "check-dirs.nsh"'
grep -Fq 'Открыть список установленных программ сейчас?' installer.nsi
grep -Fq 'IfSilent done' installer.nsi
grep -Fxq '  ExecShell "open" "$SYSDIR\control.exe" "/name Microsoft.ProgramsAndFeatures" SW_SHOWNORMAL' installer.nsi
grep -Fq 'user32::GetShellWindow() p .r0' installer.nsi
grep -Fq 'user32::GetWindowThreadProcessId(p r0, *i .r1)' installer.nsi
grep -Fq 'user32::AllowSetForegroundWindow(i r1)' installer.nsi
[[ "$(grep -c 'AllowSetForegroundWindow' installer.nsi)" == 1 ]]
# Foreground handoff occurs only after explicit Yes, never in silent mode.
[[ "$(sed -n '/^Function ShowRemovalRequired$/,/^FunctionEnd$/p' installer.nsi | grep -c 'AllowSetForegroundWindow')" == 1 ]]
grep -Fq '/SD IDNO IDNO done' installer.nsi
grep -Fq '${ElseIf} $0 != 1060' installer.nsi
# The new action is only a Windows UI handoff, never automatic uninstall.
reject_match -Eq '^[[:space:]]*(Exec|ExecWait|ExecShell)[[:space:]].*UninstallString' installer.nsi
[[ "$(grep -c 'Call ShowRemovalRequired' installer.nsi)" == 2 ]]
# Регрессия прежней блокировки сохранённого состояния и scope удаления.
reject_match -Fq '!insertmacro RequireAbsent "$APPDATA\WebAssistant"' installer.nsi
grep -Fq '!insertmacro EnsureStateDirectory "$APPDATA\WebAssistant\config"' installer.nsi
grep -Fq '!insertmacro EnsureStateDirectory "$APPDATA\WebAssistant\logs"' installer.nsi
grep -Fq '!insertmacro EnsureStateDirectory "$APPDATA\WebAssistant\data"' installer.nsi
grep -Fq '!insertmacro RequireHelper --seed-nsis' installer.nsi
reject_match -Fq '!insertmacro RemoveKnownFile "$APPDATA\WebAssistant\config\appsettings.example.json"' installer.nsi
# The same helper must check early and publish only after protected directories.
grep -Fq '!insertmacro RequireHelper --prepare-nsis-install' installer.nsi
grep -Fq 'FileReadUTF16LE $0 $HelperReason' installer.nsi
sed -n '/^Function SetHelperFailure$/,/^FunctionEnd$/p' installer.nsi |
    grep -F '$HelperReason' | grep -Fq '$TEMP\WebAssistant-UpgradePreflight.log'
reject_match -Fq 'CheckFreeInstallation' installer.nsi
# Check boundaries, not the total number of calls.
sed -n '/^Function \.onInit$/,/^FunctionEnd$/p' installer.nsi | grep -Fq '!insertmacro CheckInstallation'
sed -n '/^Section "WebAssistant"$/,/^  \${If} \$InstallMode == 3/p' installer.nsi | grep -Fq '!insertmacro CheckInstallation'
sed -n '/RequireHelper --prepare-nsis-install/,/EnsureStateDirectory/p' installer.nsi | grep -Fq '!insertmacro CheckInstallation'
reject_match -Fq 'CheckStatePaths' installer.nsi
grep -Fq -- '--stop-nsis' installer.nsi
# The final check happens after SCM start, not only before publishing.
sed -n '/net.exe" start WebAssistant/,/^  SetErrorLevel 0/p' installer.nsi | grep -Fq '!insertmacro RequireHelper --verify-nsis'
grep -Fq '!insertmacro RunNsisHelper --inspect-nsis' installer.nsi
grep -Fq '!insertmacro RunNsisHelper --upgrade-nsis' installer.nsi
grep -Fq 'StrCpy $RemovalRequired 1' installer.nsi
[[ "$(grep -c 'StrCpy $RemovalRequired 1' installer.nsi)" == 1 ]]
grep -Fq 'Global\WebAssistant.NSIS.Install' installer.nsi
grep -Fq '!insertmacro CreateProtectedDirectory "$INSTDIR.nsis-update\.nsis-work-v2"' installer.nsi
reject_match -Fq 'File /oname=.nsis-work' installer.nsi
grep -Fq 'WriteUninstaller "$INSTDIR.nsis-update\payload\uninstall.exe"' installer.nsi
grep -Fq 'NsisManagedInventory' installer.nsi
test -s app/.nsis-managed-files
while IFS=' ' read -r hash path; do
    [[ "$(sha256sum "app/$path" | cut -d' ' -f1)" == "$hash" ]]
done < app/.nsis-managed-files
[[ "$(wc -l < app/.nsis-managed-files)" == 4 ]]
test -s upgrade-metadata.txt
sed -n '/^!macro RequireHelper /,/^!macroend/p' installer.nsi | grep -Fq '!insertmacro RunNsisHelper ${ACTION}'
grep -Fq 'GetTempFileName $HelperRoot "$PROGRAMFILES64"' installer.nsi
reject_match -Fq '!insertmacro RequireAbsent "$INSTDIR"' installer.nsi
reject_match -iFq 'msiexec' installer.nsi
reject_match -Eq '^[[:space:]]*RMDir[[:space:]]+/r' installer.nsi
# Заголовок мастера совпадает с именем продукта и при экранировании спецсимволов.
name="$(sed -n 's/^Name //p' metadata.nsh)"
[[ -n "$name" && "$name" == "$(sed -n 's/^Caption //p' metadata.nsh)" ]]
if [[ "${MOCK_MODE:-}" == metadata ]]; then
    grep -Fxq -- 'Name "Тест ${U+24}\"имя${U+24}\" ${U+24}\'\''апостроф${U+24}\'\'' ${U+24}\`метка${U+24}\` ${U+24}${U+24}INSTDIR ${U+24}${U+24}{WA_VERSION} ${U+24}${U+24}%PATH% ${U+24}${U+24}(^Name) ${U+24}${U+24}${U+24}${U+24} ${U+24}${U+24}\n \${U+24}\" конец\"' metadata.nsh
    grep -Fxq -- 'VIAddVersionKey /LANG=1049 "ProductName" "Тест ${U+24}\"имя${U+24}\" ${U+24}\'\''апостроф${U+24}\'\'' ${U+24}\`метка${U+24}\` ${U+24}INSTDIR ${U+24}{WA_VERSION} ${U+24}%PATH% ${U+24}(^Name) ${U+24}${U+24} ${U+24}\n \${U+24}\" конец\"' metadata-version.nsh
    grep -Fxq -- 'VIAddVersionKey /LANG=1049 "LegalCopyright" "Тест ${U+24}\"имя${U+24}\" ${U+24}\'\''апостроф${U+24}\'\'' ${U+24}\`метка${U+24}\` ${U+24}INSTDIR ${U+24}{WA_VERSION} ${U+24}%PATH% ${U+24}(^Name) ${U+24}${U+24} ${U+24}\n \${U+24}\" конец\"' metadata-version.nsh
    grep -Fxq -- '  StrCpy $R1 "${U+24}\"Тест \${U+24}\"имя\${U+24}\" ${U+24}\'\''апостроф${U+24}\'\'' ${U+24}\`метка${U+24}\` ${U+24}${U+24}INSTDIR ${U+24}${U+24}{WA_VERSION} ${U+24}${U+24}%PATH% ${U+24}${U+24}(^Name) ${U+24}${U+24}${U+24}${U+24} ${U+24}${U+24}\n \\\${U+24}\" конец\\${U+24}\""' metadata-runtime.nsh
    grep -Fxq -- '  StrCpy $R3 "Тест ${U+24}\"имя${U+24}\" ${U+24}\'\''апостроф${U+24}\'\'' ${U+24}\`метка${U+24}\` ${U+24}${U+24}INSTDIR ${U+24}${U+24}{WA_VERSION} ${U+24}${U+24}%PATH% ${U+24}${U+24}(^Name) ${U+24}${U+24}${U+24}${U+24} ${U+24}${U+24}\n \${U+24}\" конец\"' metadata-runtime.nsh
fi
[[ "${MOCK_MODE:-}" != compile-fail ]] || exit 17
artifact="$(sed -n 's/^!define WA_ARTIFACT "\(.*\)"$/\1/p' metadata.nsh)"
[[ "$artifact" == WebAssistant-win-x64-nsis-0.3.105.exe ]]
if [[ -n "${REAL_MAKENSIS:-}" ]]; then
    "$REAL_MAKENSIS" "$@"
else
    printf 'MZmock-nsis' > "$artifact"
fi
MAKENSIS
chmod +x "$tmp/bin/"*
export PATH="$tmp/bin:$PATH"
export WEBASSISTANT_DOTNET_EXE="$tmp/bin/fixture-dotnet"
unset WEBASSISTANT_MAKENSIS_EXE
export WEBASSISTANT_SOURCE_SHA=0123456789012345678901234567890123456789
producer="$product/build/windows/nsis/package.sh"
artifact=WebAssistant-win-x64-nsis-0.3.105.exe
bash "$producer" "$tmp/default"
(cd "$tmp/default" && sha256sum -c "$artifact.sha256")
grep -Fq '"rid": "win-x64"' "$tmp/default/$artifact.provenance.json"
grep -Fq '"configMode": "generated-default"' "$tmp/default/$artifact.provenance.json"
grep -Fq '"packageEntrypoint": "build/windows/nsis/package.sh"' "$tmp/default/$artifact.provenance.json"
printf '{"test":"source seed"}\n' > "$product/src/WebAssistant/appsettings.json"
(cd "$tmp" && bash "$producer" custom)
(cd "$tmp/custom" && sha256sum -c "$artifact.sha256")
grep -Fq '"configMode": "source-appsettings"' "$tmp/custom/$artifact.provenance.json"
if bash "$producer" "$tmp/custom"; then
    echo 'Existing output was accepted' >&2
    exit 1
fi
(cd "$tmp/custom" && sha256sum -c "$artifact.sha256")
MOCK_MODE=metadata bash "$producer" "$tmp/metadata"
(cd "$tmp/metadata" && sha256sum -c "$artifact.sha256")
jq -e --arg value "$FIXTURE_METADATA" '.applicationName == $value' "$tmp/metadata/$artifact.provenance.json" >/dev/null
for mode in control collision reserved symlink fifo compile-fail; do
    if MOCK_MODE="$mode" bash "$producer" "$tmp/fail-$mode"; then
        echo "Unexpected success: $mode" >&2
        exit 1
    fi
    [[ -z "$(find "$tmp/fail-$mode" -mindepth 1 -print -quit)" ]]
done
if WEBASSISTANT_MAKENSIS_EXE="$tmp/missing-makensis" bash "$producer" "$tmp/missing-compiler"; then
    echo 'Missing compiler accepted' >&2
    exit 1
fi
if [[ -n "${REAL_MAKENSIS:-}" ]]; then
    echo 'NSIS_PACKAGE_NATIVE=PASS (synthetic payload, not installed)'
else
    echo 'NSIS_PACKAGE_MOCK=PASS'
fi
