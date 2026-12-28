@echo off
title Viuda Negra
cd /d "%~dp0" || exit /b 1
if not defined VIUDA_PORT set VIUDA_PORT=7820
netstat -an | findstr /c:":%VIUDA_PORT% " | findstr LISTENING >nul
if not errorlevel 1 (
  echo Viuda Negra is already running, so its page is opening again.
  echo To start a newer version, close the other black window first.
  start "" "http://localhost:%VIUDA_PORT%"
  pause
  exit /b 0
)
rem A new version always gets a fresh build, so old code can't linger.
if not exist "bin\0.6.1.ok" (
  if exist bin rmdir /s /q bin
  if exist obj rmdir /s /q obj
  mkdir bin
  type nul > "bin\0.6.1.ok"
)
where dotnet >nul 2>nul
if errorlevel 1 (
  echo Viuda Negra needs the .NET SDK, version 8 or newer.
  echo Get it from https://dotnet.microsoft.com/download
  pause
  exit /b 1
)
echo Starting Viuda Negra. The first start takes a little longer.
dotnet run --project ViudaNegra.csproj -c Release
if errorlevel 1 pause
