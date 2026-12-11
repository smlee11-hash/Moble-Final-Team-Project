@echo off
chcp 65001 >nul
cd /d "%~dp0"
if not exist ".venv\Scripts\python.exe" (
  py -3.12 -m venv .venv
  if errorlevel 1 goto fail
)
".venv\Scripts\python.exe" -c "import PySide6, cv2, serial, numpy, paho.mqtt.client" >nul 2>&1
if errorlevel 1 (
  ".venv\Scripts\python.exe" -m pip install -r requirements.txt
  if errorlevel 1 goto fail
)
".venv\Scripts\python.exe" -X utf8 -B cam2\align_test.py --mark-x-offset-mm=-1.25 --r1-disc-entry-inset-px=28 %*
if errorlevel 1 goto fail
exit /b 0
:fail
echo 실행 실패. 위 오류를 확인하세요. Windows 64비트 Python 3.12가 필요합니다.
pause
