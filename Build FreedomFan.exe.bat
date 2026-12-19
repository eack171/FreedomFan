@echo off
title Build FreedomFan.exe
cd /d "%~dp0"
where dotnet >nul 2>&1
if errorlevel 1 (
  echo The .NET 8 SDK is needed once to build Freedom Fan. Opening the download page...
  echo Install the "SDK x64" for Windows, then run this file again.
  start https://dotnet.microsoft.com/download/dotnet/8.0
  pause
  exit /b 1
)
echo Building FreedomFan.exe (first build downloads packages, about a minute)...
dotnet publish src\FanPilot.csproj -c Release -o dist
if errorlevel 1 (
  echo.
  echo Build failed. Copy the first red error lines above and send them over.
  pause
  exit /b 1
)
echo.
echo Done: dist\FreedomFan.exe
explorer dist
pause
