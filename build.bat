@echo off
setlocal
cd /d "%~dp0"
title Building G14 Guardian

rem Uses the C# compiler that ships inside Windows (.NET Framework 4.x). Nothing to download.
set "FW=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319"
if not exist "%FW%\csc.exe" (
  echo Could not find "%FW%\csc.exe".
  echo The .NET Framework 4.8 compiler is missing. Send this message to Claude.
  pause
  exit /b 1
)

tasklist /FI "IMAGENAME eq G14Guardian.exe" 2>nul | find /I "G14Guardian.exe" >nul && (
  echo G14 Guardian is running. Right-click its tray icon ^> Exit, then run this again.
  pause
  exit /b 1
)

echo Building G14Guardian.exe ...
"%FW%\csc.exe" /nologo /codepage:65001 /target:winexe /optimize+ /platform:anycpu /out:G14Guardian.exe /win32manifest:app.manifest ^
  /r:"%FW%\System.dll" /r:"%FW%\System.Core.dll" /r:"%FW%\System.Drawing.dll" /r:"%FW%\System.Windows.Forms.dll" ^
  /r:"%FW%\System.Management.dll" /r:"%FW%\System.Security.dll" /r:"%FW%\System.Web.Extensions.dll" ^
  src\*.cs
if errorlevel 1 (
  echo.
  echo Build failed. Copy the errors above and send them to Claude.
  pause
  exit /b 1
)

echo.
echo Done: %CD%\G14Guardian.exe
echo Starting it now. Look for the temperature number near the clock (click ^^ if it is hidden).
start "" "%CD%\G14Guardian.exe"
timeout /t 5 >nul
