@echo off
rem Builds Claude Quota on this PC and sets it up for your user account.
rem It needs no administrator rights and downloads nothing.
rem Safe to run again: it replaces the installed copy and keeps your options.
setlocal EnableExtensions
title Claude Quota setup

set "FROM=%~dp0"
set "TO=%LOCALAPPDATA%\Programs\ClaudeQuota"
set "EXE=%TO%\ClaudeQuota.exe"

rem 1. Check that the whole folder is here, not just this file
if not exist "%FROM%ClaudeQuota.cs" (
  echo The other files are missing. Right-click the zip file, choose Extract All,
  echo and run install.cmd from the new folder.
  goto failed
)

rem 2. Find the C# compiler that is part of Windows
set "CSC="
for %%F in (Framework64 FrameworkArm64 Framework) do (
  if not defined CSC if exist "%SystemRoot%\Microsoft.NET\%%F\v4.0.30319\csc.exe" set "CSC=%SystemRoot%\Microsoft.NET\%%F\v4.0.30319\csc.exe"
)
if not defined CSC (
  echo The C# compiler that comes with Windows is not on this PC.
  echo Turn on ".NET Framework 4.8 Advanced Services" in "Turn Windows features on or off", then try again.
  goto failed
)

rem 3. Build
echo Building Claude Quota...
set "ICON="
if exist "%FROM%app.ico" set ICON=/win32icon:"%FROM%app.ico"
"%CSC%" /nologo /target:winexe /optimize+ /out:"%FROM%ClaudeQuota.exe" %ICON% /win32manifest:"%FROM%app.manifest" /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Web.Extensions.dll "%FROM%ClaudeQuota.cs"
if errorlevel 1 goto failed

rem 4. Stop the copy that is running now, if there is one
set "FIRST=1"
if exist "%EXE%" (
  set "FIRST="
  "%EXE%" --quit
  ping -n 3 127.0.0.1 >nul
  taskkill /im ClaudeQuota.exe /f >nul 2>&1
)

rem 5. Install
if not exist "%TO%" mkdir "%TO%"
copy /y "%FROM%ClaudeQuota.exe" "%EXE%" >nul
if errorlevel 1 goto failed
copy /y "%FROM%uninstall.cmd" "%TO%\uninstall.cmd" >nul
del "%FROM%ClaudeQuota.exe" >nul 2>&1

rem 6. Start with Windows, a Start menu entry, and an entry in Settings, Apps
if defined FIRST reg add "HKCU\Software\Microsoft\Windows\CurrentVersion\Run" /v ClaudeQuota /t REG_SZ /d "\"%EXE%\"" /f >nul
powershell -NoProfile -Command "$s = (New-Object -ComObject WScript.Shell).CreateShortcut([Environment]::GetFolderPath('Programs') + '\Claude Quota.lnk'); $s.TargetPath = $env:EXE; $s.Arguments = '--show'; $s.Save()" >nul 2>&1
set "APPS=HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\ClaudeQuota"
reg add "%APPS%" /v DisplayName /t REG_SZ /d "Claude Quota" /f >nul
reg add "%APPS%" /v DisplayVersion /t REG_SZ /d "1.2" /f >nul
reg add "%APPS%" /v DisplayIcon /t REG_SZ /d "%EXE%" /f >nul
reg add "%APPS%" /v UninstallString /t REG_SZ /d "\"%TO%\uninstall.cmd\"" /f >nul
reg add "%APPS%" /v NoModify /t REG_DWORD /d 1 /f >nul
reg add "%APPS%" /v NoRepair /t REG_DWORD /d 1 /f >nul

rem 7. Go. Starting it through Explorer keeps it separate from this window, and without
rem    administrator rights even if this window has them.
explorer.exe "%EXE%"

echo.
echo Done. Look for two small numbers next to the clock: the percent you have left.
echo   Orange bar: 5-hour quota.   Blue bar: weekly quota.
echo Click a number for details, or right-click it for options.
echo If you do not see them, click the ^^ arrow next to the clock and drag them out.
echo.
pause
exit /b 0

:failed
echo.
echo Claude Quota was not installed.
echo.
pause
exit /b 1
