@echo off
setlocal
powershell.exe -ExecutionPolicy Bypass -File "%~dp0autonomous_smoke.ps1" %*
