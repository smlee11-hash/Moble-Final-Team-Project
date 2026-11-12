@echo off
rem WPF HMI - fake line mode (no MQTT, no devices)
cd /d "%~dp0"
echo Building WpfHmi ...
dotnet build src\WpfHmi.App\WpfHmi.App.csproj -c Debug -v q --nologo
if errorlevel 1 (
  echo.
  echo BUILD FAILED. See messages above.
  pause
  exit /b 1
)
rem Logs: wpf_hmi\logs\YYYY-MM-DD.log
start "" "src\WpfHmi.App\bin\Debug\net8.0-windows\WpfHmi.exe" --Line:Mode=fake "--Log:Dir=%~dp0logs" %*
