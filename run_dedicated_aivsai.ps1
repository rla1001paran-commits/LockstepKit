param(
    [int]$Port = 7777,
    [int]$Speed = 2,
    [switch]$Headless
)

$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$serverExe = Join-Path $root 'Server\LockstepKit.DedicatedServer\bin\Debug\net10.0\LockstepKit.DedicatedServer.exe'
$clientExe = Join-Path $root 'samples\LockstepKit.Playtest\bin\Debug\net10.0-windows\LockstepKit.Playtest.exe'

if (-not (Test-Path $serverExe) -or -not (Test-Path $clientExe)) {
    Write-Host "빌드 산출물이 없습니다. 먼저 'dotnet build LockstepKit.sln'을 실행해 주세요." -ForegroundColor Red
    exit 1
}

$stamp = Get-Date -Format 'yyyyMMdd_HHmmss'
$logDir = Join-Path $root "Logs\match_$stamp"
New-Item -ItemType Directory -Force -Path $logDir | Out-Null
$serverLog = Join-Path $logDir 'server.log'

Write-Host "[1/3] LockstepKit.DedicatedServer 기동 (UDP port=$Port, log=$serverLog)..." -ForegroundColor Cyan
$srv = Start-Process -FilePath $serverExe -ArgumentList "-port $Port -mastername Player1 -emptyexit 10 -logfile `"$serverLog`"" -PassThru -WindowStyle Hidden
Start-Sleep -Milliseconds 700

$extra = if ($Headless) { "--headless-net" } else { "" }

Write-Host "[2/3] Client 1 (Player1) 기동..." -ForegroundColor Blue
$c1 = Start-Process -FilePath $clientExe -ArgumentList "--net 127.0.0.1:$Port --name Player1 --aivsai --pos left --speed $Speed --logdir `"$logDir`" $extra" -PassThru
Start-Sleep -Milliseconds 300

Write-Host "[3/3] Client 2 (Player2) 기동..." -ForegroundColor Red
$c2 = Start-Process -FilePath $clientExe -ArgumentList "--net 127.0.0.1:$Port --name Player2 --aivsai --pos right --speed $Speed --logdir `"$logDir`" $extra" -PassThru

Write-Host "실행 완료! 로그 폴더: $logDir" -ForegroundColor Green

try {
    Wait-Process -Id $c1.Id, $c2.Id -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 400
}
finally {
    if ($srv -and -not $srv.HasExited) {
        Stop-Process -Id $srv.Id -Force -ErrorAction SilentlyContinue
    }
}

Write-Host "=== 로그 파일 생성 결과 ($logDir) ===" -ForegroundColor Yellow
Get-ChildItem $logDir | Select-Object Name, Length | Format-Table -AutoSize
