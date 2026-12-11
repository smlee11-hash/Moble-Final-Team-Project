param(
    [Parameter(Mandatory=$true)][string]$MqttHost,
    [Parameter(Mandatory=$true)][string]$PiHost,
    [Parameter(Mandatory=$true)][string]$PiFolder,
    [int]$MqttPort = 1883,
    [ValidateRange(1,65535)][int]$StreamPort = 8083,
    [string]$SerialDevice,
    [switch]$CheckOnly
)

$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$trialArgs = @('-3.11','-X','utf8','-u','-B','-m','robot_teach.cam3_field.r1_trial',
    '--field-session','--mqtt-host',$MqttHost,'--mqtt-port',"$MqttPort",
    '--host',$PiHost,'--pi-folder',$PiFolder)
if ($SerialDevice) { $trialArgs += @('--serial-device',$SerialDevice) }
if ($CheckOnly) { $trialArgs += '--network' }
else { $trialArgs += @('--live','--stream-port',"$StreamPort") }
$logs = Join-Path $repoRoot 'local_data/r4_console_logs'
New-Item -ItemType Directory -Path $logs -Force | Out-Null
$logPath = Join-Path $logs ((Get-Date -Format 'yyyyMMdd_HHmmss_fff') + '.log')
Push-Location $repoRoot
try {
    Write-Host "R4_LOG: $logPath"
    & py @trialArgs 2>&1 | Tee-Object -FilePath $logPath
    if ($LASTEXITCODE -ne 0) { throw "R4 exited: $LASTEXITCODE. Log: $logPath" }
}
finally { Pop-Location }
