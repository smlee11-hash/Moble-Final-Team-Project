#!/bin/bash
# AGV에서 실행: 와이파이 절전 끄기 → 예전 조종 프로그램 끄기 → 새로 실행
cd "$(dirname "$0")"
sudo -n iw wlan0 set power_save off 2>/dev/null
pkill -f "python3 agv_remote.py" 2>/dev/null
sleep 0.5
exec python3 agv_remote.py
