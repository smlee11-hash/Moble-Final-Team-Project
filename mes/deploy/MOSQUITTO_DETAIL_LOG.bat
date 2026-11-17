@echo off
chcp 65001 >nul
net session >nul 2>&1
if errorlevel 1 (
  powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
  exit /b
)
title MOSQUITTO DETAIL LOG
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0mosquitto_detail.ps1"
pause
