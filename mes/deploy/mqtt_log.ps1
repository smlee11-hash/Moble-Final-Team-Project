# R1 ↔ MES ↔ AGV 사이에 오가는 MQTT 메시지를 실시간으로 보여 주고 파일로도 남김
[Console]::OutputEncoding = [Text.Encoding]::UTF8
$sub = "C:\Program Files\mosquitto\mosquitto_sub.exe"
if (-not (Test-Path $sub)) { Write-Host "mosquitto_sub.exe 를 못 찾았어요: $sub" -ForegroundColor Red; exit 1 }
$dir = Join-Path $PSScriptRoot "mqtt_logs"
New-Item -ItemType Directory -Force -Path $dir | Out-Null
$file = Join-Path $dir ("mqtt_" + (Get-Date -Format "yyyyMMdd_HHmmss") + ".txt")
Write-Host "MQTT 로그 — R1·MES·AGV 메시지 (1초마다 나오는 화면용 mes/kpi 등은 뺌)" -ForegroundColor Cyan
Write-Host "파일로도 저장: $file" -ForegroundColor DarkGray
Write-Host "끝내려면 Ctrl+C 또는 창 닫기" -ForegroundColor DarkGray
Write-Host ""
$topics = @("line/#", "mes/line/#", "mes/reply", "agv/#", "mes/status")
$args2 = @("-h", "127.0.0.1", "-p", "1883", "-v", "-F", "%I  %t  %p")
foreach ($t in $topics) { $args2 += @("-t", $t) }
& $sub @args2 | ForEach-Object {
    $line = $_
    Add-Content -Path $file -Value $line -Encoding UTF8
    # 방향별 색: R1→MES 노랑, MES→R1 초록, AGV 하늘색, 오류 빨강
    $c = "Gray"
    if ($line -match '\s(line/[^\s]*)\s') { $c = "Yellow" }
    if ($line -match '\s(mes/line/[^\s]*|mes/reply)\s') { $c = "Green" }
    if ($line -match '\s(agv/[^\s]*)\s') { $c = "Cyan" }
    if ($line -match '_ERR|_FAILED|_CONFLICT|REQ_ERR') { $c = "Red" }
    Write-Host $line -ForegroundColor $c
}
Write-Host "브로커에 연결이 안 돼요. Mosquitto가 켜져 있는지 확인하세요 (MOSQUITTO_OPEN.bat)." -ForegroundColor Red
