@echo off
rem Removes Claude Quota from your user account.
rem It does not touch Claude Code or your sign-in.
setlocal EnableExtensions
title Remove Claude Quota
set "TO=%LOCALAPPDATA%\Programs\ClaudeQuota"
cd /d "%TEMP%"

if exist "%TO%\ClaudeQuota.exe" "%TO%\ClaudeQuota.exe" --quit
ping -n 3 127.0.0.1 >nul
taskkill /im ClaudeQuota.exe /f >nul 2>&1

reg delete "HKCU\Software\Microsoft\Windows\CurrentVersion\Run" /v ClaudeQuota /f >nul 2>&1
reg delete "HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\ClaudeQuota" /f >nul 2>&1
reg delete "HKCU\Software\ClaudeQuota" /f >nul 2>&1
del "%APPDATA%\Microsoft\Windows\Start Menu\Programs\Claude Quota.lnk" >nul 2>&1

rem This file may be inside the folder it deletes, so the rest is one block:
rem Windows reads a block completely before it runs it.
(
  rd /s /q "%TO%" >nul 2>&1
  echo Claude Quota is removed. Claude Code and your sign-in are unchanged.
  pause
  exit /b 0
)
