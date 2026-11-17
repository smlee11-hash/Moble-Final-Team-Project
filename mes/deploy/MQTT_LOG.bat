@echo off
chcp 65001 >nul
title MQTT LOG (R1 - MES - AGV)
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0mqtt_log.ps1"
pause
