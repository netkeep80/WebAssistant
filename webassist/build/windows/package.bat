@echo off
if /i "%~1"=="-OutputDirectory" goto output
"%~dp0nsis\package.bat" %*
:output
"%~dp0nsis\package.bat" "%~2"
