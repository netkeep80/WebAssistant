#!/usr/bin/env bash
# The public Windows producer switched at 0.3.127. Never reinterpret old bytes.
windows_name="WebAssistant-win-x64-nsis-${version}.exe"
windows_producer="build/windows/nsis/package.sh"
IFS=. read -r major minor patch <<< "$version"
if (( major == 0 && (minor < 3 || (minor == 3 && patch < 127)) )); then
  windows_name="WebAssistant-win-x64-${version}.exe"
  windows_producer="build/windows/package.bat"
fi
