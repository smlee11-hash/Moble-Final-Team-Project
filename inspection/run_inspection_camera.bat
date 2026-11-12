@echo off
rem Die inspection - real camera. Other camera number: run_inspection_camera.bat 1
rem (ASCII only: cmd misreads Korean text in .bat files)
cd /d "%~dp0.."
if not exist "inspection\.venv\Scripts\python.exe" goto novenv
"inspection\.venv\Scripts\python.exe" -m inspection --camera %*
if errorlevel 1 pause
exit /b
:novenv
echo [ERROR] .venv not found. Follow the install steps in inspection\README.md first.
pause
exit /b 1
