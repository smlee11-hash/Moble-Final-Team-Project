@echo off
chcp 65001 >nul
title AGV
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0agv_start.ps1"
echo.
pause
