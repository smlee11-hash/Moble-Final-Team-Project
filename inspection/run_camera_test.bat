@echo off
rem Camera test program - live inspection, detection records, pixel size and threshold sliders
rem (ASCII only: cmd misreads Korean text in .bat files)
cd /d "%~dp0.."
if not exist "inspection\.venv\Scripts\python.exe" goto novenv
"inspection\.venv\Scripts\python.exe" -m inspection.ui.test_app %*
if errorlevel 1 pause
exit /b
:novenv
echo [ERROR] .venv not found. Follow the install steps in inspection\README.md first.
pause
exit /b 1
