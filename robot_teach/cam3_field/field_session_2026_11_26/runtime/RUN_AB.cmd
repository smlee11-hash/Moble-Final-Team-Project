@echo off
cd /d "%~dp0"
py -3.11 r4_auto_cycle_pallet.py --pallets AB --live --host r4-pi --camera 1 --backend DSHOW --brightness 85
pause
