@echo off
rem WPF HMI - real line mode (MQTT to R1 line controller)
rem Broker: Line:BrokerHost / Line:BrokerPort in appsettings.json (or appsettings.Local.json on this PC)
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
start "" "src\WpfHmi.App\bin\Debug\net8.0-windows\WpfHmi.exe" --Line:Mode=mqtt "--Log:Dir=%~dp0logs" %*
