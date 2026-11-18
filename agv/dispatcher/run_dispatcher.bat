@echo off
REM AGV dispatcher (runs separately from MES web). Keep this window open.
cd /d %~dp0
dotnet run --project WaferAgv.Dispatcher.csproj -c Release
pause
