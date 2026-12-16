@echo off
setlocal EnableExtensions DisableDelayedExpansion
for %%I in ("%~dp0..\..\..") do set "PRODUCT_ROOT=%%~fI"
if defined WEBASSISTANT_DOTNET_EXE goto run
if exist "%ProgramFiles%\dotnet\dotnet.exe" (
    set "WEBASSISTANT_DOTNET_EXE=%ProgramFiles%\dotnet\dotnet.exe"
    goto run
)
for /f "delims=" %%D in ('where dotnet.exe 2^>nul') do (
    if not defined WEBASSISTANT_DOTNET_EXE set "WEBASSISTANT_DOTNET_EXE=%%~fD"
)
if not defined WEBASSISTANT_DOTNET_EXE (
    echo .NET SDK 10 not found. Install Microsoft .NET SDK 10. 1>&2
    exit /b 1
)
:run
"%WEBASSISTANT_DOTNET_EXE%" run --project "%~dp0NsisPackager.csproj" --configuration Release -- "%PRODUCT_ROOT%" %*
exit /b %errorlevel%
