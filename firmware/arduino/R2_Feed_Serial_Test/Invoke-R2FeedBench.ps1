[CmdletBinding(DefaultParameterSetName = 'Feed')]
param(
    [Parameter(Mandatory, ParameterSetName = 'Feed')]
    [ValidatePattern('^COM[1-9][0-9]*$')]
    [string]$Port,

    [Parameter(Mandatory, ParameterSetName = 'Build')]
    [switch]$BuildOnly
)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../../..')).ProviderPath
$tempRoot = (Resolve-Path -LiteralPath ([IO.Path]::GetTempPath())).ProviderPath.TrimEnd([char[]]"\/")
$benchName = 'r2-feed-bench-' + [guid]::NewGuid().ToString('N')
$benchRoot = Join-Path $tempRoot $benchName

try {
    $null = New-Item -ItemType Directory -Path $benchRoot
    $sources = @(git -C $repo -c core.quotepath=false ls-files -- line_controller/ contracts/dotnet/)
    if ($LASTEXITCODE -ne 0 -or $sources.Count -eq 0) {
        throw 'R1 시험기 빌드에 필요한 저장소 소스를 찾지 못했습니다.'
    }
    foreach ($source in $sources) {
        $destination = Join-Path $benchRoot $source
        $null = New-Item -ItemType Directory -Force -Path (Split-Path -Parent $destination)
        Copy-Item -LiteralPath (Join-Path $repo $source) -Destination $destination
    }

    # Keep the operator's arm request and the stock R1 FEED test in one USB session.
    $benchFile = Join-Path $benchRoot 'line_controller/Demos/R2SerialBench.cs'
    $code = [IO.File]::ReadAllText($benchFile)
    $anchor = '            R2Reply initial = session.Query(null, stop.Token);'
    if ($code.IndexOf($anchor) -lt 0 -or $code.IndexOf($anchor) -ne $code.LastIndexOf($anchor)) {
        throw 'R1 시험기의 상태 조회 위치가 바뀌었습니다. FEED 실행 전에 연동을 점검하세요.'
    }
    $arm = '            if (mode == Mode.Feed)' + [Environment]::NewLine +
        '                session.Execute(R2SerialSession.NewCommandId(), "BENCH_ARM", stop.Token);' +
        [Environment]::NewLine
    [IO.File]::WriteAllText($benchFile, $code.Replace($anchor, $arm + $anchor))

    $project = Join-Path $benchRoot 'line_controller/LineController.csproj'
    $output = Join-Path $benchRoot 'bin'
    dotnet build $project --output $output --nologo
    if ($LASTEXITCODE -ne 0) { throw 'R1 FEED 시험기 빌드 실패.' }

    if (!$BuildOnly) {
        dotnet (Join-Path $output 'LineController.dll') --r2-feed $Port
        if ($LASTEXITCODE -ne 0) { throw 'R1 FEED 시험 실패. 위 로그에서 응답을 확인하세요.' }
    }
} finally {
    if (Test-Path -LiteralPath $benchRoot) {
        $resolved = (Resolve-Path -LiteralPath $benchRoot).ProviderPath
        if ((Split-Path -Parent $resolved) -ne $tempRoot -or (Split-Path -Leaf $resolved) -ne $benchName) {
            throw '시험 임시 폴더 경로를 확인할 수 없습니다.'
        }
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
