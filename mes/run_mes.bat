@echo off
REM Wafer Line MES (C#) - run server. Keep this window open.
cd /d %~dp0
dotnet run --project src\WaferMes -c Release
pause
