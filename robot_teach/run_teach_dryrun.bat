@echo off
rem Robot teaching / jog - virtual robot (no hardware)
rem (ASCII only: cmd misreads Korean text in .bat files)
cd /d "%~dp0.."
if not exist "robot_teach\.venv\Scripts\python.exe" goto novenv
"robot_teach\.venv\Scripts\python.exe" -m robot_teach --dry-run %*
if errorlevel 1 pause
exit /b
:novenv
echo [ERROR] .venv not found. Follow the install steps in robot_teach\README.md first.
pause
exit /b 1
