# Mosquitto를 다른 PC(R1·AGV·WPF)가 접속할 수 있게 열기 — 관리자 권한으로 실행됨
$ErrorActionPreference = "Continue"
[Console]::OutputEncoding = [Text.Encoding]::UTF8
$conf = "C:\Program Files\mosquitto\mosquitto.conf"
Write-Host ""
Write-Host "[1/4] 설정 파일 확인: $conf" -ForegroundColor Cyan
if (-not (Test-Path $conf)) {
    Write-Host "  Mosquitto가 설치된 폴더를 못 찾았어요. mosquitto.org/download 에서 Windows 64-bit 설치 후 다시 실행하세요." -ForegroundColor Red
    exit 1
}
$lines = @(Get-Content $conf)
$changed = $false
# 이미 다른 주소로 1883을 열어 둔 줄이 있으면 막아 둠 (같은 포트를 두 번 열면 브로커가 안 켜짐)
$lines = $lines | ForEach-Object {
    if ($_ -match '^\s*listener\s+1883(\s|$)' -and $_ -notmatch '0\.0\.0\.0') { $changed = $true; "# (자동으로 막음) $_" } else { $_ }
}
if (-not ($lines -match '^\s*listener\s+1883\s+0\.0\.0\.0')) { $lines += "listener 1883 0.0.0.0"; $changed = $true }
if (-not ($lines -match '^\s*allow_anonymous\s+true')) { $lines += "allow_anonymous true"; $changed = $true }
if ($changed) {
    Copy-Item $conf "$conf.bak" -Force
    Set-Content -Path $conf -Value $lines -Encoding ASCII
    Write-Host "  설정 추가함 (원래 파일은 mosquitto.conf.bak 으로 보관)" -ForegroundColor Green
} else { Write-Host "  이미 설정돼 있음" -ForegroundColor Green }

Write-Host "[2/4] 브로커 다시 켜기" -ForegroundColor Cyan
$svc = Get-Service -Name mosquitto -ErrorAction SilentlyContinue
if (-not $svc) { Write-Host "  'mosquitto' 서비스가 없어요. 설치할 때 서비스로 설치했는지 확인하세요." -ForegroundColor Red; exit 1 }
Restart-Service -Name mosquitto -Force -ErrorAction SilentlyContinue
Start-Sleep -Seconds 2
$svc = Get-Service -Name mosquitto
if ($svc.Status -ne "Running") { Write-Host "  브로커가 안 켜졌어요 (상태: $($svc.Status)). 이 창을 캡처해서 보내 주세요." -ForegroundColor Red }
else { Write-Host "  켜짐" -ForegroundColor Green }

Write-Host "[3/4] 방화벽 열기 (1883 MQTT, 5000 MES 화면)" -ForegroundColor Cyan
foreach ($r in @(@{n="Mosquitto 1883"; p=1883}, @{n="MES 5000"; p=5000})) {
    if (Get-NetFirewallRule -DisplayName $r.n -ErrorAction SilentlyContinue) { Write-Host "  $($r.n): 이미 열려 있음" -ForegroundColor Green }
    else { New-NetFirewallRule -DisplayName $r.n -Direction Inbound -Action Allow -Protocol TCP -LocalPort $r.p | Out-Null; Write-Host "  $($r.n): 열었음" -ForegroundColor Green }
}

Write-Host "[4/4] 확인" -ForegroundColor Cyan
$listen = netstat -an | Select-String ":1883\s" | Select-String "LISTENING"
$listen | ForEach-Object { Write-Host "  $($_.Line.Trim())" }
if ((@($listen) | ForEach-Object { $_.Line }) -match "0\.0\.0\.0:1883") {
    $ip = (Get-NetIPConfiguration | Where-Object { $_.IPv4DefaultGateway } | Select-Object -First 1).IPv4Address.IPAddress
    Write-Host ""
    Write-Host "  성공! 다른 PC에서 접속할 주소: ${ip}:1883  (MES 화면: http://${ip}:5000)" -ForegroundColor Green
} else {
    Write-Host "  아직 이 PC에서만 열려 있어요. 이 창을 캡처해서 보내 주세요." -ForegroundColor Red
}
