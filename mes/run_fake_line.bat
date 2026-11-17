@echo off
REM Fake line + fake AGV (MES must be running)
cd /d %~dp0
dotnet run --project tools\WaferMes.FakeLine -c Release -- --discs 30 --speed 2 --faults --spc-demo
pause
