@echo off
setlocal
powershell.exe -ExecutionPolicy Bypass -File "%~dp0regression_check.ps1" %*
exit /b %ERRORLEVEL%
