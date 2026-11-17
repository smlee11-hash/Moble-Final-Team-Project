# AGV 한 번에 켜기: AGV 찾기 → (처음 한 번) 비밀번호 없이 접속 설정 → 프로그램 보내기 → 실행 → 조종 화면 열기
$ErrorActionPreference = "Continue"
[Console]::OutputEncoding = [Text.Encoding]::UTF8
$Mac  = "dc-a6-32-7a-b4-2e"      # 우리 AGV 라즈베리파이의 고유번호 (2026-11-13 확인)
$Ip   = "192.168.0.22"           # 지난번 주소 (바뀌면 자동으로 다시 찾음)
$User = "pi"
$Dir  = $PSScriptRoot
$Ssh  = @("-o", "StrictHostKeyChecking=accept-new", "-o", "ConnectTimeout=6")

function Find-Agv {
    # 1) 지난번 주소가 살아 있고 고유번호가 맞으면 그대로
    if (Test-Connection $Ip -Count 1 -Quiet) {
        if (arp -a | Select-String -SimpleMatch "$Ip " | Select-String -SimpleMatch $Mac) { return $Ip }
    }
    # 2) 같은 공유기 안 전체를 한꺼번에 확인 → 고유번호로 찾기
    # 인터넷(공유기)에 연결된 실제 랜카드의 주소 (가상 랜카드 제외)
    $cfg = Get-NetIPConfiguration -ErrorAction SilentlyContinue | Where-Object { $_.IPv4DefaultGateway } | Select-Object -First 1
    $mine = if ($cfg) { @($cfg.IPv4Address)[0].IPAddress } else { "192.168.0.1" }
    $prefix = $mine -replace '\.\d+$', '.'
    Write-Host "  주소가 바뀐 것 같아요. $($prefix)1~254 확인 중..."
    # 와이파이가 절전 중이면 대답이 늦어서 3번까지, 기다리는 시간도 늘려가며
    foreach ($wait in 800, 1500, 2500) {
        $tasks = 1..254 | ForEach-Object { (New-Object Net.NetworkInformation.Ping).SendPingAsync("$prefix$_", $wait) }
        try { [Threading.Tasks.Task]::WaitAll($tasks) } catch {}
        $line = arp -a | Select-String -SimpleMatch $Mac | Select-Object -First 1
        if ($line -and ($line.ToString() -match '(\d+\.\d+\.\d+\.\d+)')) { return $Matches[1] }
        Write-Host "  아직 못 찾음... 다시 확인 ($wait ms)"
    }
    # 이름으로도 찾아보기 (AGV 이름: jyj1116)
    foreach ($n in "jyj1116.local", "jyj1116") {
        try { $a = [Net.Dns]::GetHostAddresses($n) | Where-Object { $_.AddressFamily -eq 'InterNetwork' } | Select-Object -First 1
              if ($a) { Write-Host "  이름($n)으로 찾음"; return $a.IPAddressToString } } catch {}
    }
    return $null
}

Write-Host ""
Write-Host "[1/4] AGV 찾는 중..." -ForegroundColor Cyan
$found = Find-Agv
if (-not $found) {
    Write-Host "  AGV를 못 찾았어요. AGV 전원(배터리 스위치)을 켜고 1~2분 뒤 다시 실행하세요." -ForegroundColor Red
    Write-Host "  (AGV와 이 PC가 같은 와이파이인지도 확인)"
    Write-Host ""
    Write-Host "  이 PC 주소: $((Get-NetIPConfiguration | Where-Object { $_.IPv4DefaultGateway } | ForEach-Object { "$($_.InterfaceAlias) $(@($_.IPv4Address)[0].IPAddress)" }) -join ', ')"
    $wifi = (netsh wlan show interfaces | Select-String '^\s+SSID\s+:' | Select-Object -First 1)
    if ($wifi) { Write-Host "  지금 와이파이:$(($wifi.ToString() -split ':',2)[1])" }
    exit 1
}
$Ip = $found
$Target = "$User@$Ip"
Write-Host "  AGV 주소: $Ip" -ForegroundColor Green

Write-Host "[2/4] 접속 확인..." -ForegroundColor Cyan
$key = Join-Path $env:USERPROFILE ".ssh\id_ed25519"
if (-not (Test-Path $key)) {
    New-Item -ItemType Directory -Force -Path (Split-Path $key) | Out-Null
    ssh-keygen -t ed25519 -f $key -N '""' -q
}
ssh @Ssh -o BatchMode=yes $Target "exit" 2>$null
if ($LASTEXITCODE -ne 0) {
    Write-Host "  처음 한 번만: AGV 비밀번호를 물어보면 입력하세요 (화면에 안 보여도 정상)." -ForegroundColor Yellow
    Get-Content "$key.pub" | ssh @Ssh $Target "mkdir -p ~/.ssh && chmod 700 ~/.ssh && cat >> ~/.ssh/authorized_keys && chmod 600 ~/.ssh/authorized_keys"
    if ($LASTEXITCODE -ne 0) { Write-Host "  접속 실패 (비밀번호 확인)" -ForegroundColor Red; exit 1 }
    Write-Host "  다음부터는 비밀번호 없이 접속돼요." -ForegroundColor Green
}

Write-Host "[3/4] 조종 프로그램 보내기..." -ForegroundColor Cyan
scp @Ssh -q "$Dir\agv_remote.py" "$Dir\agv_remote.html" "$Dir\run_agv.sh" "${Target}:/home/pi/agv/"
if ($LASTEXITCODE -ne 0) { Write-Host "  보내기 실패" -ForegroundColor Red; exit 1 }

Write-Host "[4/4] 실행! 몇 초 뒤 조종 화면이 열려요." -ForegroundColor Cyan
Write-Host "  ※ 이 창을 닫으면 조종 프로그램도 꺼져요 (AGV는 멈춤). 끝낼 때는 Ctrl+C 또는 창 닫기." -ForegroundColor Yellow
$url = "http://${Ip}:8000"
Start-Job -ScriptBlock { param($u) Start-Sleep 5; Start-Process $u } -ArgumentList $url | Out-Null
ssh @Ssh -t $Target "bash ~/agv/run_agv.sh"
Write-Host "조종 프로그램이 꺼졌어요."
