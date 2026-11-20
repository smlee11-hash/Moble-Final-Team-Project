@echo off
rem CAM3 three-zone viewer. No robot or MQTT connection.
cd /d "%~dp0.."
if not exist "robot_teach\cam3_view\.venv\Scripts\python.exe" goto missing
"robot_teach\cam3_view\.venv\Scripts\python.exe" -m robot_teach.cam3_view.app %*
if errorlevel 1 pause
exit /b
:missing
echo [ERROR] Camera viewer environment is not installed.
echo Follow robot_teach\cam3_view\README.md setup instructions.
pause
exit /b 1
