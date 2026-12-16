@echo off
setlocal EnableExtensions DisableDelayedExpansion
for %%I in ("%~dp0..\..\..") do set "PRODUCT_ROOT=%%~fI"

rem Explicit overrides must be valid; do not silently substitute another tool.
if defined WEBASSISTANT_DOTNET_EXE (
    call :try_dotnet "%WEBASSISTANT_DOTNET_EXE%"
    if errorlevel 1 (
        echo WEBASSISTANT_DOTNET_EXE must select an active .NET SDK 10. 1>&2
        exit /b 1
    )
) else (
    call :find_dotnet
    if not defined WEBASSISTANT_DOTNET_EXE (
        call :require_winget
        if errorlevel 1 exit /b 1
        echo .NET SDK 10 not found. Installing Microsoft.DotNet.SDK.10...
        winget install --id Microsoft.DotNet.SDK.10 --exact --source winget --silent --disable-interactivity --accept-package-agreements --accept-source-agreements
        if errorlevel 1 exit /b 1
        call :find_dotnet
    )
)
if not defined WEBASSISTANT_DOTNET_EXE (
    echo Active .NET SDK 10 is unavailable after setup. Check SDK selection and installation. 1>&2
    exit /b 1
)

if defined WEBASSISTANT_MAKENSIS_EXE (
    call :try_nsis "%WEBASSISTANT_MAKENSIS_EXE%"
    if errorlevel 1 (
        echo WEBASSISTANT_MAKENSIS_EXE must select NSIS 3.09. 1>&2
        exit /b 1
    )
) else (
    call :find_nsis
    if not defined WEBASSISTANT_MAKENSIS_EXE (
        call :require_winget
        if errorlevel 1 exit /b 1
        echo NSIS 3.09 not found. Installing NSIS.NSIS 3.09...
        winget install --id NSIS.NSIS --exact --version 3.09 --source winget --silent --disable-interactivity --accept-package-agreements --accept-source-agreements
        if errorlevel 1 exit /b 1
        call :find_nsis
    )
)
if not defined WEBASSISTANT_MAKENSIS_EXE (
    echo NSIS 3.09 is unavailable after setup. Check installation and version. 1>&2
    exit /b 1
)

echo Using .NET SDK 10 from "%WEBASSISTANT_DOTNET_EXE%"
echo Using NSIS 3.09 from "%WEBASSISTANT_MAKENSIS_EXE%"
"%WEBASSISTANT_DOTNET_EXE%" run --project "%~dp0NsisPackager.csproj" --configuration Release -- "%PRODUCT_ROOT%" %*
exit /b %errorlevel%

:require_winget
where winget.exe >nul 2>&1
if errorlevel 1 (
    echo WinGet is required to install missing build tools automatically. 1>&2
    exit /b 1
)
exit /b 0

:find_dotnet
rem Check standard installation paths again after WinGet, not refreshed PATH.
call :try_dotnet "%ProgramFiles%\dotnet\dotnet.exe"
if defined WEBASSISTANT_DOTNET_EXE exit /b 0
for /f "delims=" %%D in ('where dotnet.exe 2^>nul') do (
    if not defined WEBASSISTANT_DOTNET_EXE call :try_dotnet "%%~fD"
)
exit /b 0

:try_dotnet
if not exist "%~1" exit /b 1
"%~1" --version 2>nul | findstr /r /b /c:"10\." >nul
if errorlevel 1 exit /b 1
set "WEBASSISTANT_DOTNET_EXE=%~f1"
exit /b 0

:find_nsis
rem NSIS installs to Program Files (x86) by default; PATH may not change.
call :try_nsis "%ProgramFiles(x86)%\NSIS\makensis.exe"
if defined WEBASSISTANT_MAKENSIS_EXE exit /b 0
call :try_nsis "%ProgramFiles%\NSIS\makensis.exe"
if defined WEBASSISTANT_MAKENSIS_EXE exit /b 0
for /f "delims=" %%N in ('where makensis.exe 2^>nul') do (
    if not defined WEBASSISTANT_MAKENSIS_EXE call :try_nsis "%%~fN"
)
exit /b 0

:try_nsis
if not exist "%~1" exit /b 1
"%~1" /VERSION 2>nul | findstr /r /x /c:"v3\.09" /c:"3\.09" /c:"v3\.09-[0-9][0-9]*" /c:"3\.09-[0-9][0-9]*" >nul
if errorlevel 1 exit /b 1
set "WEBASSISTANT_MAKENSIS_EXE=%~f1"
exit /b 0
