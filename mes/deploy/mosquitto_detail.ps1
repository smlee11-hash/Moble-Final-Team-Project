# Mosquitto 상세 로그: 누가 접속·구독·끊겼는지 브로커 기준으로 보여 줌
# (로그 파일은 Mosquitto가 잠가서 못 읽음 → 브로커가 로그를 $SYS/broker/log 토픽으로 보내게 하고 그걸 받아 봄)
$ErrorActionPreference = "Continue"
[Console]::OutputEncoding = [Text.Encoding]::UTF8
$conf = "C:\Program Files\mosquitto\mosquitto.conf"
$sub  = "C:\Program Files\mosquitto\mosquitto_sub.exe"
if (-not (Test-Path $conf)) { Write-Host "Mosquitto 설정 파일을 못 찾았어요: $conf" -ForegroundColor Red; exit 1 }
$lines = @(Get-Content $conf)
$orig = $lines -join "`n"
# 지난번에 넣은 파일 로그·전체 로그 줄은 뺌 (파일은 못 읽고, all은 너무 많음)
$lines = @($lines | Where-Object { $_ -notmatch '^\s*log_dest\s+file\s+C:\\mqtt_logs' -and $_ -notmatch '^\s*log_type\s+all\s*$' })
$want = @("log_dest topic", "log_type error", "log_type warning", "log_type notice", "log_type information", "log_type subscribe", "log_type unsubscribe")
foreach ($w in $want) { if (-not ($lines -contains $w)) { $lines += $w } }
if (($lines -join "`n") -ne $orig) {
    Copy-Item $conf "$conf.bak" -Force
    Set-Content -Path $conf -Value $lines -Encoding ASCII
    Write-Host "상세 로그 설정을 바꾸고 브로커를 다시 켰어요" -ForegroundColor Green
    Restart-Service -Name mosquitto -Force -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 2
}
$svc = Get-Service -Name mosquitto -ErrorAction SilentlyContinue
if (-not $svc -or $svc.Status -ne "Running") { Write-Host "브로커가 안 켜졌어요. 이 창을 캡처해서 보내 주세요." -ForegroundColor Red; exit 1 }
Write-Host ""
Write-Host "Mosquitto 상세 로그" -ForegroundColor Cyan
Write-Host "  초록  New client connected from 192.168.0.xx → 누가 접속했는지 (R1 PC 주소 확인)" -ForegroundColor DarkGray
Write-Host "  하늘  ... subscribe ... → 누가 어느 토픽을 듣고 있는지" -ForegroundColor DarkGray
Write-Host "  빨강  disconnected / error → 연결 끊김·오류" -ForegroundColor DarkGray
Write-Host "  (메시지 내용은 MQTT_LOG.bat 에서)  끝내려면 창 닫기 — 브로커는 계속 켜져 있음" -ForegroundColor DarkGray
Write-Host ""
$dir = Join-Path $PSScriptRoot "mqtt_logs"
New-Item -ItemType Directory -Force -Path $dir | Out-Null
$file = Join-Path $dir ("broker_" + (Get-Date -Format "yyyyMMdd_HHmmss") + ".txt")
& $sub -h 127.0.0.1 -p 1883 -t '$SYS/broker/log/#' -F "%I  %p" | ForEach-Object {
    Add-Content -Path $file -Value $_ -Encoding UTF8
    $c = "Gray"
    if ($_ -match 'New client connected|New connection') { $c = "Green" }
    elseif ($_ -match 'disconnect|closing|timeout|rror|denied|refused') { $c = "Red" }
    elseif ($_ -match 'subscribe|SUBSCRIBE') { $c = "Cyan" }
    Write-Host $_ -ForegroundColor $c
}
Write-Host "브로커에 연결이 안 돼요. Mosquitto가 켜져 있는지 확인하세요." -ForegroundColor Red
