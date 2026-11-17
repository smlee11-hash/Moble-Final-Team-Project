@echo off
chcp 65001 >nul
cd /d "%~dp0"
if exist "%~dp0.venv\Scripts\python.exe" (
  "%~dp0.venv\Scripts\python.exe" "%~dp0app.py" menu --log "%~dp0logs\demo.jsonl"
) else (
  py -3 "%~dp0app.py" menu --log "%~dp0logs\demo.jsonl"
)
pause
