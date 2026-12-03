@echo off
rem ============================================================================
rem  Tiefsee filter - one-click DEPLOY / UPDATE.
rem  First run : compiles the source with the .NET Framework 4.x compiler that ships
rem              with Windows, puts the exe next to this file, creates Desktop and
rem              Start menu shortcuts, then starts the program.
rem  Later runs: exactly the same steps = update to the newest source code.
rem  Data files (cache, config, stars, source archive...) are never touched.
rem  This file is pure ASCII on purpose; all logic is in build.ps1.
rem  Extra arguments are forwarded, e.g.:  -NoLaunch
rem ============================================================================
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0build.ps1" -Shortcuts %*
exit /b %errorlevel%
