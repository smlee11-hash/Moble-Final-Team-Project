@echo off
rem WPF HMI - field test (real line over MQTT + real MES), uses appsettings.Field.json
rem Put broker / MES addresses in src\WpfHmi.App\appsettings.Local.json or pass them, e.g.
rem   run_hmi_field.bat --Line:BrokerHost=ADDR --Line:BrokerPort=1883 --Mes:BaseUrl=http://ADDR:5000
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
start "" "src\WpfHmi.App\bin\Debug\net8.0-windows\WpfHmi.exe" --environment=Field "--Log:Dir=%~dp0logs" %*
