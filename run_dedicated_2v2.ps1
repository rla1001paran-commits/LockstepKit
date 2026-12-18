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
$logDir = Join-Path $root "Logs\match2v2_$stamp"
New-Item -ItemType Directory -Force -Path $logDir | Out-Null
$serverLog = Join-Path $logDir 'server.log'

Write-Host "[1/5] LockstepKit.DedicatedServer 기동 (2:2 4인 방, UDP port=$Port)..." -ForegroundColor Cyan
$srv = Start-Process -FilePath $serverExe -ArgumentList "-port $Port -mastername Player1 -emptyexit 15 -logfile `"$serverLog`"" -PassThru -WindowStyle Hidden
Start-Sleep -Milliseconds 700

$extra = if ($Headless) { "--headless-net" } else { "" }

Write-Host "[2/5] Client 1 (Player1 · Team 0 파랑 · 좌상단) 기동..." -ForegroundColor Blue
$c1 = Start-Process -FilePath $clientExe -ArgumentList "--net 127.0.0.1:$Port --name Player1 --players 4 --aivsai --pos tl --speed $Speed --logdir `"$logDir`" $extra" -PassThru
Start-Sleep -Milliseconds 250

Write-Host "[3/5] Client 2 (Player2 · Team 1 빨강 · 우상단) 기동..." -ForegroundColor Red
$c2 = Start-Process -FilePath $clientExe -ArgumentList "--net 127.0.0.1:$Port --name Player2 --players 4 --aivsai --pos tr --speed $Speed --logdir `"$logDir`" $extra" -PassThru
Start-Sleep -Milliseconds 250

Write-Host "[4/5] Client 3 (Player3 · Team 0 시안 · 좌하단) 기동..." -ForegroundColor Cyan
$c3 = Start-Process -FilePath $clientExe -ArgumentList "--net 127.0.0.1:$Port --name Player3 --players 4 --aivsai --pos bl --speed $Speed --logdir `"$logDir`" $extra" -PassThru
Start-Sleep -Milliseconds 250

Write-Host "[5/5] Client 4 (Player4 · Team 1 주황 · 우하단) 기동..." -ForegroundColor Yellow
$c4 = Start-Process -FilePath $clientExe -ArgumentList "--net 127.0.0.1:$Port --name Player4 --players 4 --aivsai --pos br --speed $Speed --logdir `"$logDir`" $extra" -PassThru

Write-Host "2:2 데디 서버 + 4클라 실행 완료! 로그 폴더: $logDir" -ForegroundColor Green

try {
    Wait-Process -Id $c1.Id, $c2.Id, $c3.Id, $c4.Id -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 400
}
finally {
    if ($srv -and -not $srv.HasExited) {
        Stop-Process -Id $srv.Id -Force -ErrorAction SilentlyContinue
    }
}

Write-Host "=== 2:2 로그 파일 생성 결과 ($logDir) ===" -ForegroundColor Yellow
Get-ChildItem $logDir | Select-Object Name, Length | Format-Table -AutoSize
