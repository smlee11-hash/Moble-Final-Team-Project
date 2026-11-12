@echo off
rem Measure camera pixel size (mm/px) from the sticker marks and save it to inspection.yaml
rem Usage: run_measure_scale.bat        (camera from settings)
rem        run_measure_scale.bat --camera 1
rem (ASCII only: cmd misreads Korean text in .bat files)
cd /d "%~dp0.."
if not exist "inspection\.venv\Scripts\python.exe" goto novenv
"inspection\.venv\Scripts\python.exe" -m inspection.tools.measure_scale --save %*
pause
exit /b
:novenv
echo [ERROR] .venv not found. Follow the install steps in inspection\README.md first.
pause
exit /b 1
