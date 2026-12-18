<#
.SYNOPSIS
  무인 AI vs AI 동기화(desync) 테스트 — 한 PC 에서 호스트+클라 2개를 띄워 여러 판을 돌린다.

.DESCRIPTION
  게임 쪽 SYW_AutoTestRunner (-autotest 인자) 가 로비 구성 → 시작 → 종료를 맡고,
  이 스크립트는 판마다 두 프로세스를 띄우고 결과·DesyncLogs 를 모아 summary.csv 를 만든다.
  이상(DESYNC/ERROR) 판에는 digest.md (Claude 에게 넘길 요약 — 큰 로그를 통째로 읽히지 않으려고) 를 만든다.

  단독 실행도 되고, night_pipeline.ps1 이 부르기도 한다. 토큰을 쓰지 않는다.

  종료 코드: 0 = 전부 통과 / 1 = 이상 판 있음 / 2 = 실행 불가(빌드 없음 등)

  verdict: PASS · DESYNC · ERROR (= 이상 판) · RUNNER_MISMATCH (실행기 오탐 — 발산 없음, 종료 방식만 다름) ·
           ENGINE_CRASH (알려진 엔진 크래시 서명, 상단 $KnownCrashes · 크래시 난 쪽 결과 파일 없음). 뒤 둘은 이상 판으로 세지 않는다(종료 코드 0 · digest 없음).
           summary.csv crash_sig = 크래시 난 쪽 서명 · crash_known = 알려진 서명이면 그 Id (verdict 와 무관 — 리포트 '미분류' 집계용)

  ⚠️ 한 PC 테스트의 한계: 로직 비결정성(순서·초기화·타이밍)은 잡지만 기계 간 부동소수점 차이는 못 잡는다.

.EXAMPLE
  # 짧은 확인 (1판, 게임 시간 5분)
  powershell -ExecutionPolicy Bypass -File BuildTools\NightDesync\run_night_desync.ps1 -MaxMatches 1 -Minutes 5

.EXAMPLE
  # 집중 맵 — m01·m04·m07… 은 개발 맵, 나머지는 정식 맵 무작위 (summary.csv focus 열 = 1)
  powershell -ExecutionPolicy Bypass -File BuildTools\NightDesync\run_night_desync.ps1 -MaxMatches 9 -FocusStage Stage_RainyDayWatercolor -FocusEvery 3
#>
param(
    [string]$ProjectDir = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path,  # Build\Win64 가 있는 프로젝트
    [string]$OutDir = "",                 # 비우면 {ProjectDir}\Build\NightDesync\{시각}
    [datetime]$Until = [datetime]::MaxValue,  # 이 시각 이후로는 새 판을 시작하지 않는다
    [int]$MinRemainingMin = 25,           # Until 까지 이만큼 안 남았으면 새 판을 시작하지 않는다
    [int]$MaxMatches = 3,                 # 판 수 상한 (Seeds 포함)
    [string]$Seeds = "",                  # 먼저 돌릴 시드 목록 "123,456" (재현용). 나머지는 무작위
    [switch]$StopOnAnomaly,               # 이상 판이 나오면 남은 판을 돌리지 않는다
    [int]$Minutes = 60,                   # 판당 게임 시간 상한 (1배속 기준 분)
    [int]$Speed = 4,                      # 로비 배속
    [string]$Shape = "1v1,2v2,3v3,4v4",   # 팀 구성: 쉼표 목록(정원 안에 드는 것 중 시드로) | random(FFA 포함) | 1v1 …. 기본 = 대칭만
    [string]$Difficulty = "2",            # AI 난이도 인덱스 (0 쉬움 · 1 보통 · 2 어려움 · 3 매우쉬움 · 4 매우어려움) | 쉼표 목록 = 시드로 판마다 하나 (중복 = 가중치)
    [string]$Stage = "random",            # stageId | random (시드로 선택)
    [int]$TimeoutSec = 3600,              # 판당 실제 시간 상한 (초)
    [int]$ClientGraceSec = 90,            # 호스트 정상 종료 뒤 클라를 기다리는 시간 (초)
    [switch]$KeepAllLogs,                 # 판 로그를 전부 남긴다 (기본: PASS 판의 큰 로그는 요약만 남기고 지운다 — 판당 ~90MB)
    [switch]$EquipAB,                     # [H3-EQUIP 실험] 판마다 한 팀만 상인 장비 (장비 팀 vs 무장비 팀) — 호스트 인자 -autotest-equip ab
    [switch]$PlayerMoves,                 # [H3-NIGHTMOVE] AI 이동 일부를 플레이어 이동 경로(뭉쳐서 이동 · 속도 맞추기 · 줄 세우기)로 — 호스트 인자 -autotest-playermoves
    [string]$FocusStage = "",             # [집중 맵 2026-11-21] 비우면 끔(기존 동작). stageId 를 주면 1판째부터 FocusEvery 판마다 1판(m01, m01+N, m01+2N …)을
                                          #   -Stage 대신 이 맵으로 돌린다 — 개발 맵(devOnly)도 된다(단일 stageId 지정은 devOnly 를 거르지 않는다).
                                          #   지정 시드(-Seeds) 판은 집중 맵으로 바꾸지 않는다(재현성 — 그 시드는 -Stage 규칙 그대로). summary.csv focus 열 = 1
                                          #   집중 판은 PASS 여도 큰 로그(이동 이상·타겟 추적·player.log)를 지우지 않는다 — 길찾기 사례 추적용 (판당 ~90MB)
    [int]$FocusEvery = 3,                 #   집중 맵 간격 (1 = 전부 집중 맵)
    [ValidateSet("p2p", "server")]
    [string]$Net = "p2p",                 # [H3-DSc L1 2026-11-24] 연결 방식. p2p = 호스트+클라(기존) · server = 로컬 데디 서버 + 방장(master)+클라
                                          #   server: 판마다 Server\SYW.DedicatedServer 를 -devseed -mastername 으로 띄우고 판이 끝나면 스스로 끝난다.
                                          #   방장 쪽 로그·결과는 판이 끝난 뒤 '_host_' 이름으로 바꿔 아래 판정·정리 코드를 그대로 쓴다 (Rename-MasterAsHost)
    [int]$ServerPort = 7790               # server 모드 서버 포트 (P2P 기본 7777 과 겹치지 않게)
)

$ErrorActionPreference = "Stop"

# ── 알려진 엔진 크래시 서명 (H3-REFAC S0-4 · G25) ───────────────────────────
#   서명 = Player.log 네이티브 스택 상위 3프레임 '모듈+오프셋'(오프셋 = 프레임 주소 − 모듈 기준 주소, 16진 소문자) '<' 로 연결
#          + '@' + 맨 위 프레임 모듈의 fileVersion. 오프셋은 엔진 빌드마다 달라서 Ver 가 있으면 그 버전에서만 맞춘다.
#   여기 있는 서명의 판은 verdict ENGINE_CRASH(엔진 크래시·알려짐) → 이상 판에서 빠진다(진단 안 함·StopOnAnomaly 안 걸림).
#   근거: UUM-150584 — 11-11 덤프 심볼 분석으로 +0x10a652f = vector<LocalKeywordInfo>::assign ← ShaderVariantMonitor::FrameFinished
#         (Unity 6000.6.4f1 에서 수정 "random crash during shader variant uploads in Player builds"). 10-28~11-16 야간 크래시 전부 이 스택.
#         메모리 project_night_desync_pipeline.md (11-11) · 리포트 Docs/05_기술_분석/리포트/무인테스트/2026-11-11·11-16
#         11-18 r83404 엔진 6000.6.9f1 업그레이드 후로는 나오지 않아야 한다 — 나오면 서명이 달라져 '미분류 크래시' 로 잡힌다.
$KnownCrashes = @(
    @{ Id = "UUM-150584"; Frames = "UnityPlayer+10a652f<UnityPlayer+146926e<UnityPlayer+146955e"; Ver = "6000.6.0"
       Note = "셰이더 변형 업로드 크래시 (ShaderVariantMonitor::FrameFinished) — 6000.6.4f1 에서 수정" }
)

$exe       = Join-Path $ProjectDir "Build\Win64\SevenYearsWar_Remake.exe"
$serverDll = Join-Path $ProjectDir "Server\SYW.DedicatedServer\bin\Release\net8.0\SYW.DedicatedServer.dll"   # [H3-DSc] -Net server
$dataDir   = Join-Path $env:USERPROFILE "AppData\LocalLow\RedginkgoGames\SevenYearsWar_Remake"
if ([string]::IsNullOrEmpty($OutDir)) { $OutDir = Join-Path $ProjectDir ("Build\NightDesync\" + (Get-Date -Format "yyyyMMdd_HHmm")) }
New-Item -ItemType Directory -Force $OutDir | Out-Null
$runLog = Join-Path $OutDir "run.log"

function Say([string]$msg) {
    $line = "{0} {1}" -f (Get-Date -Format "HH:mm:ss"), $msg
    Write-Host $line
    Add-Content -Path $runLog -Value $line -Encoding UTF8
}

# ── 이상 판 요약 (Claude 입력용 — 수십 MB 로그 대신 핵심 구간만) ─────────────
function Write-Digest([string]$mdir, [string]$tag, $seed, [string]$verdict, [string]$detail, $h, $c, [int]$fdt) {
    $d = New-Object System.Collections.Generic.List[string]
    $d.Add("# $tag 이상 요약 — $verdict")
    $d.Add("- seed: $seed / stage: $($h.stage) / 난이도: $($h.difficulty) / 첫 발산 틱: $fdt")
    $d.Add("- 판정: $detail")
    $d.Add("- host: $($h.result) @tick $($h.tick) — $($h.detail)")
    $d.Add("- client: $($c.result) @tick $($c.tick) — $($c.detail)")
    $d.Add("- 원본 폴더: $mdir")

    # desync 리포트 — 첫 'DESYNC' 부근 150줄
    foreach ($rf in (Get-ChildItem $mdir -Filter "report_*.log" -ErrorAction SilentlyContinue | Select-Object -First 2)) {
        $lines = Get-Content $rf.FullName -Encoding UTF8
        $idx = 0
        for ($k = 0; $k -lt $lines.Count; $k++) { if ($lines[$k] -match "DESYNC") { $idx = [math]::Max(0, $k - 10); break } }
        $d.Add(""); $d.Add("## $($rf.Name) (줄 $idx 부터 150줄)"); $d.Add('```')
        $lines | Select-Object -Skip $idx -First 150 | ForEach-Object { $d.Add($_) }
        $d.Add('```')
    }

    # 해시 CSV — 첫 발산 틱 앞 3틱 ~ 뒤 1틱
    if ($fdt -ge 0) {
        foreach ($hf in (Get-ChildItem $mdir -Filter "hash_*.csv" -ErrorAction SilentlyContinue)) {
            $all = Get-Content $hf.FullName -Encoding UTF8
            $d.Add(""); $d.Add("## $($hf.Name) (틱 $($fdt-3)~$($fdt+1))"); $d.Add('```')
            if ($all.Count -gt 0) { $d.Add($all[0]) }
            foreach ($row in $all) {
                $t = 0
                if ([int]::TryParse(($row -split ',')[0], [ref]$t) -and $t -ge ($fdt - 3) -and $t -le ($fdt + 1)) { $d.Add($row) }
            }
            $d.Add('```')
        }
    }

    # player.log — 예외·에러 줄 (중복 제거 40줄) + 비정상 종료면 마지막 30줄
    foreach ($role in @("host", "client")) {
        $pl = Join-Path $mdir "${role}_player.log"
        if (-not (Test-Path $pl)) { continue }
        $lines = Get-Content $pl -Encoding UTF8
        $err = $lines | Where-Object { $_ -match "Exception|Error|DESYNC|\[AutoTest\]" } | Select-Object -Unique -First 40
        $d.Add(""); $d.Add("## ${role}_player.log — 예외/에러 (최대 40줄)"); $d.Add('```')
        $err | ForEach-Object { $d.Add($_) }
        $d.Add('```')
        if ($verdict -eq "ERROR") {
            $d.Add(""); $d.Add("## ${role}_player.log — 마지막 30줄"); $d.Add('```')
            $lines | Select-Object -Last 30 | ForEach-Object { $d.Add($_) }
            $d.Add('```')
        }
    }
    $d | Set-Content -Path (Join-Path $mdir "digest.md") -Encoding UTF8
}

function Read-MoveAnomaly([string]$mdir) {
    # [야간 이동 점검 2026-10-30] 호스트 이동 이상 로그(moveanomaly)의 끝 요약에서 판 지표를 뽑는다. 요약 줄은 따로 저장한다.
    #   stuck   = 이동 명령인데 60틱+ 제자리 · teleport = 설명 안 되는 순간이동(JUMP 원인 TELEPORT)
    #   zigzag  = 시뮬 걸음 방향이 계속 뒤집힘(SIMZIGZAG) · nopath = 적에게 막혀 우회 경로 없이 정지
    #   hitch   = 500ms+ 프레임 끊김 (유닛 문제가 아니라 그 사이 전 유닛이 제자리로 보이는 원인)
    #   hitchTags = 0.5초+ 프레임 원인 칸 (H3-DSe 2026-11-26, 'gc=1 snap=0 sim=0 env=0 start=0 end=1 none=0') — 옛 빌드면 빈 값
    $r = @{ stuck = -1; teleport = -1; zigzag = -1; nopath = -1; hitch = -1; hitchTags = "" }
    $f = Get-ChildItem $mdir -Filter "moveanomaly_p*_host_*.log" -ErrorAction SilentlyContinue | Select-Object -First 1   # P2P 호스트 = p0 · 서버 모드 방장 = p{id} (Rename-MasterAsHost)
    if (-not $f) { return $r }
    # 요약은 파일 끝에 있다 — 18MB 를 통째로 읽지 않게 끝 200줄만
    $tail = @(Get-Content $f.FullName -Tail 200 -Encoding UTF8 | Where-Object { $_.StartsWith("# ") })
    $tail | Set-Content -Path (Join-Path $mdir "moveanomaly_summary.txt") -Encoding UTF8
    $all = $tail -join "`n"
    if ($all -match 'STUCK\([^)]*\): 기록=(\d+)') { $r.stuck = [int]$Matches[1] }
    if ($all -match 'TELEPORT=(\d+)') { $r.teleport = [int]$Matches[1] }
    if ($all -match 'SIMZIGZAG=(\d+)') { $r.zigzag = [int]$Matches[1] }
    if ($all -match 'stop-nopath=(\d+)') { $r.nopath = [int]$Matches[1] }
    if ($all -match '≥500ms=(\d+)') { $r.hitch = [int]$Matches[1] }
    if ($all -match '끊김 칸\(≥500ms[^)]*\): ([^\r\n]+)') { $r.hitchTags = $Matches[1].Trim() }
    return $r
}

function Read-PathLoad([string]$mdir) {
    # [H3-PATHAUDIT 2026-11-25] 호스트 길찾기 부하 로그(pathload)의 끝 '# PF' 요약 → 판 지표. -1 = 옛 빌드라 값 없음
    #   형식 권위 = SYW_PathLoadTrace.Shutdown — 그쪽 키를 바꾸면 여기도 같이
    #   sys/kind = "이름=분당:실패%" 공백 구분 (호출 많은 순) · top = 판 전체에서 1분 최다 (유닛 시스템 분당 호출 @분)
    #   amstall = 공격이동 무진척 유예(2026-11-26 r84520) "정체수|유예수|1분+정체수|최장틱|유닛|x|y|목표x|목표y|시작틱" — 없으면 "" (옛 빌드)
    #   amstall_ship = 같은 형식 · 배만(2026-12-11) — 이 줄이 있으면 amstall 은 지상만. 없으면 "" (옛 빌드 = amstall 에 배 섞임)
    $r = @{ perMin = -1; per100 = -1; failPct = -1; nodesPerMin = -1; peak = -1; peakAt = ""; avgUnits = -1; sys = ""; kind = ""; top = ""; amstall = ""; amstallShip = "" }
    $f = Get-ChildItem $mdir -Filter "pathload_p*_host_*.log" -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $f) { return $r }
    $pf = @(Get-Content $f.FullName -Tail 120 -Encoding UTF8 | Where-Object { $_.StartsWith("# PF ") })
    $sys = New-Object System.Collections.Generic.List[object]; $kind = New-Object System.Collections.Generic.List[object]
    foreach ($l in $pf) {
        if ($l -match '^# PF total .*avg_units=(\d+) .* per_min=(\d+) per_min_per100u=([\d.]+) fail_pct=([\d.]+) nodes_per_min=(\d+) peak_tick=(\d+) peak_at=(T-?\d+)') {
            $r.avgUnits = [int]$Matches[1]; $r.perMin = [int]$Matches[2]; $r.per100 = [double]$Matches[3]
            $r.failPct = [double]$Matches[4]; $r.nodesPerMin = [int]$Matches[5]; $r.peak = [int]$Matches[6]; $r.peakAt = $Matches[7]
        } elseif ($l -match '^# PF (sys|kind) (\w+) calls=(\d+) fails=(\d+) nodes=(\d+) per_min=([\d.]+)') {
            $calls = [int]$Matches[3]
            $fp = if ($calls -gt 0) { [int]$Matches[4] * 100.0 / $calls } else { 0 }
            $o = [pscustomobject]@{ Name = $Matches[2]; Calls = $calls; Text = ("{0}={1}:{2:0}" -f $Matches[2], $Matches[6], $fp) }
            if ($Matches[1] -eq "sys") { $sys.Add($o) } else { $kind.Add($o) }
        } elseif (-not $r.top -and $l -match '^# PF top (u\d+) (\w+) calls_per_min=(\d+) at=(M\d+)') {
            $r.top = "{0} {1} {2}/min @{3}" -f $Matches[1], $Matches[2], $Matches[3], $Matches[4]
        } elseif ($l -match '^# PF amstall_ship streaks=(\d+) events=(\d+) over1min=(\d+) max_ticks=(\d+) max_unit=u(-?\d+) at=\((-?\d+),(-?\d+)\) goal=\((-?\d+),(-?\d+)\) start=T(-?\d+)') {
            $r.amstallShip = (@(1..10 | ForEach-Object { $Matches[$_] })) -join '|'
        } elseif ($l -match '^# PF amstall streaks=(\d+) events=(\d+) over1min=(\d+) max_ticks=(\d+) max_unit=u(-?\d+) at=\((-?\d+),(-?\d+)\) goal=\((-?\d+),(-?\d+)\) start=T(-?\d+)') {
            $r.amstall = (@(1..10 | ForEach-Object { $Matches[$_] })) -join '|'
        }
    }
    $r.sys = (@($sys | Sort-Object Calls -Descending | ForEach-Object { $_.Text })) -join ' '
    $r.kind = (@($kind | Sort-Object Calls -Descending | ForEach-Object { $_.Text })) -join ' '
    return $r
}

function Rename-MasterAsHost([string]$mdir, [string]$tag) {
    # [H3-DSc L1] 서버 모드 — 데디 서버 방에는 '호스트' 기계가 없다. 방을 꾸린 방장(master)이 호스트 자리를 맡으므로
    #   방장 쪽 파일을 P2P 호스트와 같은 이름으로 바꿔 아래 판정 · 해시 대조 · 이동 지표 · 로그 정리 코드를 그대로 쓴다.
    #   ① autotest_{tag}_master.json → _host.json  ② *_p{방장id}_{시각}.* → *_p{방장id}_host_{시각}.* (게임은 IsHost 일 때만 _host 를 붙인다)
    $mj = Join-Path $mdir "autotest_${tag}_master.json"
    if (-not (Test-Path $mj)) { return }
    $pid0 = -1
    try { $pid0 = [int]((Get-Content $mj -Raw -Encoding UTF8 | ConvertFrom-Json).playerId) } catch { }
    Move-Item $mj (Join-Path $mdir "autotest_${tag}_host.json") -Force
    if ($pid0 -lt 0) { Say "[$tag] ⚠️ 방장 결과에 playerId 없음 — 방장 로그 이름을 바꾸지 못했다"; return }
    Get-ChildItem $mdir -File | Where-Object { $_.Name -match "^(.+)_p${pid0}_(\d{8}_\d{6}.*)$" -and $_.Name -notlike "*_host_*" } | ForEach-Object {
        $null = $_.Name -match "^(.+)_p${pid0}_(\d{8}_\d{6}.*)$"
        Rename-Item $_.FullName -NewName ("{0}_p{1}_host_{2}" -f $Matches[1], $pid0, $Matches[2]) -Force
    }
}

function Remove-HeavyLogs([string]$mdir, [bool]$keepUnitLogs) {
    # [야간 이동 점검 2026-10-30] PASS 판의 큰 로그 정리 — 판당 ~90MB(타겟 추적 2×20MB · 이동 이상 2×18MB · player.log 2×5MB).
    #   항상 지움: 타겟 추적(양쪽) · 클라 이동 이상 · 클라 player.log (호스트와 같은 시뮬이다)
    #   이상 동작(A·C·D)이 있으면 호스트 이동 이상 로그·player.log 는 남긴다 — 첫 사례를 따라가야 한다
    #   리플레이·매치 로그·해시·결과 JSON·이동 이상 요약은 항상 남는다 (합쳐 1MB 미만)
    #   ⚠️ 클라 플레이어 번호는 판마다 다르다(p3·p5 …) — 번호로 고르지 말고 '_host_' 가 없는 것을 클라로 본다
    $files = @(Get-ChildItem $mdir -File -ErrorAction SilentlyContinue | Where-Object {
        $n = $_.Name
        ($n -like "targettrace_*.log") -or ($n -eq "client_player.log") -or
        ($n -like "moveanomaly_p*.log" -and $n -notlike "*_host_*") -or
        (-not $keepUnitLogs -and (($n -like "moveanomaly_p*_host_*.log") -or ($n -eq "host_player.log")))
    })
    $freed = 0L
    foreach ($f in $files) {
        $freed += $f.Length
        try { Remove-Item $f.FullName -Force -ErrorAction Stop } catch { }
    }
    return [math]::Round($freed / 1MB)
}

function Get-CrashSignature([string]$logPath) {
    # [S0-4] Player.log 끝부분의 네이티브 크래시 스택 → 짧은 서명. 크래시가 없으면 "".
    #   Unity 크래시 핸들러가 'Crash!!!' → 모듈 목록 'path:Name.dll (기준주소), size…, fileVersion: x' →
    #   '=== OUTPUTTING STACK TRACE ===' → '0x주소 (모듈) 함수' 순으로 남긴다.
    if (-not (Test-Path $logPath)) { return "" }
    try {
        $lines = @(Get-Content $logPath -Tail 1500 -Encoding UTF8 -ErrorAction Stop)
        $crashAt = -1
        for ($k = $lines.Count - 1; $k -ge 0; $k--) { if ($lines[$k] -match 'Crash!!!') { $crashAt = $k; break } }
        if ($crashAt -lt 0) { return "" }
        $bases = @{}; $vers = @{}; $topKey = ""; $frames = New-Object System.Collections.Generic.List[string]; $inStack = $false
        for ($k = $crashAt; $k -lt $lines.Count; $k++) {
            $ln = $lines[$k]
            if ($ln -match ':([^:\\/]+?)\.(dll|exe) \(([0-9A-Fa-f]{8,16})\)') {
                $key = $Matches[1].ToLowerInvariant()
                if (-not $bases.ContainsKey($key)) { $bases[$key] = [Convert]::ToUInt64($Matches[3], 16) }
                if ($ln -match 'fileVersion: ([0-9.]+)') { $vers[$key] = $Matches[1] }
                continue
            }
            if ($ln -match 'OUTPUTTING STACK TRACE') { $inStack = $true; continue }
            if ($ln -match 'END OF STACKTRACE') { break }
            if ($inStack -and $ln -match '^0x([0-9A-Fa-f]+) \(([^)]+)\)') {
                $addr = [Convert]::ToUInt64($Matches[1], 16); $mod = $Matches[2]; $key = $mod.ToLowerInvariant()
                if ($bases.ContainsKey($key) -and $addr -ge $bases[$key]) { $frames.Add(("{0}+{1:x}" -f $mod, ($addr - $bases[$key]))) }
                else { $frames.Add(("{0}?{1:x}" -f $mod, $addr)) }
                if ($frames.Count -eq 1) { $topKey = $key }
                if ($frames.Count -ge 3) { break }
            }
        }
        if ($frames.Count -eq 0) { return "native-crash(no-stack)" }
        $sig = $frames -join '<'
        if ($vers.ContainsKey($topKey)) { $sig += "@" + $vers[$topKey] }
        return $sig
    } catch { return "" }
}

function Find-KnownCrash([string]$sig) {
    # 알려진 서명이면 그 항목, 아니면 $null. Ver 가 있으면 서명의 '@버전' 이 그 값으로 시작해야 한다.
    if (-not $sig) { return $null }
    $frames = ($sig -split '@')[0]; $ver = if ($sig -match '@(.+)$') { $Matches[1] } else { "" }
    foreach ($kc in $KnownCrashes) {
        if ($frames -ne $kc.Frames) { continue }
        if ($kc.Ver -and -not $ver.StartsWith($kc.Ver)) { continue }
        return $kc
    }
    return $null
}

function Test-HashSharedAgree([string]$mdir) {
    # [S0-4 RUNNER_MISMATCH] 호스트·클라 해시 CSV 의 '둘 다 있는 틱' 이 전부 같은가.
    #   반환: @{ Ok = $true|$false|$null(판단 불가); Shared = 공통 틱 수; FirstBad = 첫 불일치 틱 }
    #   클라 파일 = 이름에 '_host_' 가 없는 것(클라 플레이어 번호는 판마다 다르다). 여럿이면 가장 큰 것.
    $r = @{ Ok = $null; Shared = 0; FirstBad = -1 }
    $hf = Get-ChildItem $mdir -Filter "hash_*_host_*.csv" -ErrorAction SilentlyContinue | Sort-Object Length -Descending | Select-Object -First 1
    $cf = Get-ChildItem $mdir -Filter "hash_*.csv" -ErrorAction SilentlyContinue | Where-Object { $_.Name -notlike "*_host_*" } |
          Sort-Object Length -Descending | Select-Object -First 1
    if (-not $hf -or -not $cf) { return $r }
    $hostRows = @{}
    foreach ($row in (Get-Content $hf.FullName -Encoding UTF8)) {
        $t = 0; if ([int]::TryParse(($row -split ',')[0], [ref]$t)) { $hostRows[$t] = $row }
    }
    $ok = $true
    foreach ($row in (Get-Content $cf.FullName -Encoding UTF8)) {
        $t = 0
        if (-not [int]::TryParse(($row -split ',')[0], [ref]$t)) { continue }
        if (-not $hostRows.ContainsKey($t)) { continue }
        $r.Shared++
        if ($hostRows[$t] -ne $row) { $ok = $false; if ($r.FirstBad -lt 0) { $r.FirstBad = $t } }
    }
    if ($r.Shared -gt 0) { $r.Ok = $ok }
    return $r
}

if (-not (Test-Path $exe)) { Say "❌ 빌드가 없다: $exe"; exit 2 }
Say "빌드: $exe ($((Get-Item $exe).LastWriteTime))"

# 판 길이에 맞춰 두 상한을 늘린다 — 긴 판(-Minutes 120 등)이 정상인데 끊기거나 마감을 넘기지 않게.
#   예상 실제 시간 = 게임 분 ÷ 배속. AI 8명 후반처럼 무거우면 배속이 다 안 나오므로 실제 상한은 그 2배 + 로딩 10분.
$expectMin = [math]::Ceiling($Minutes / [double]$Speed)
$TimeoutSec = [math]::Max($TimeoutSec, ($expectMin * 2 + 10) * 60)
$MinRemainingMin = [math]::Max($MinRemainingMin, $expectMin + 5)
Say "판당 예상 ${expectMin}분 · 실제 상한 $([int]($TimeoutSec / 60))분 · 마감 ${MinRemainingMin}분 전부터 새 판 시작 안 함"
Say "설정: 최대 $MaxMatches 판 · 마감 $Until · 상한 ${Minutes}분 · 배속 $Speed · 구성 $Shape (난이도 $Difficulty) · 스테이지 $Stage · 연결 $(if ($Net -eq 'server') { "로컬 데디 서버(포트 $ServerPort)" } else { 'P2P' })"
if ($Net -eq "server" -and -not (Test-Path $serverDll)) { Say "❌ 데디 서버 빌드가 없다: $serverDll (dotnet build -c Release)"; exit 2 }
if ($FocusEvery -lt 1) { $FocusEvery = 1 }
if ($FocusStage) { Say "집중 맵: $FocusStage — 1판째부터 ${FocusEvery}판마다 1판 (지정 시드 판 제외) · 집중 판은 PASS 여도 큰 로그를 남긴다" }

$summary = Join-Path $OutDir "summary.csv"
if (-not (Test-Path $summary)) {
    "match,seed,verdict,host_result,client_result,host_tick,client_tick,first_desync_tick,stage,shape,detail,build_unreachable,build_unreachable_first,stuck_a,stuck_b,stuck_c,stuck_first,stuck_cases,stuck_d,move_unreach,move_noprog,ma_stuck,ma_teleport,ma_zigzag,ma_nopath,ma_hitch,pocket_detail,freed_mb,difficulty,refac_mismatch,refac_mismatch_keys,refac_mismatch_first,refac_observed,refac_observed_keys,exceptions,errors,exception_first,crash_sig,crash_known,focus,net,pf_per_min,pf_per100u,pf_fail_pct,pf_nodes_per_min,pf_peak_tick,pf_peak_at,pf_avg_units,pf_sys,pf_kind,pf_top,pf_amstall,ma_hitch_tags,refac_check_keys,pf_amstall_ship" |
        Set-Content -Path $summary -Encoding UTF8
}
$seedQueue = New-Object System.Collections.Generic.Queue[uint32]
foreach ($s in ($Seeds -split ',' | Where-Object { $_.Trim() -ne "" })) { $seedQueue.Enqueue([uint32]$s.Trim()) }
$rng = New-Object System.Random
$pass = 0; $anomaly = 0; $benign = 0   # benign = RUNNER_MISMATCH(실행기 오탐) · ENGINE_CRASH(알려진 엔진 크래시) — 이상 판으로 세지 않는다

for ($i = 1; $i -le $MaxMatches; $i++) {
    if ((Get-Date).AddMinutes($MinRemainingMin) -gt $Until) { Say "마감($Until)이 가까워 새 판을 시작하지 않는다"; break }

    $tag = "m{0:D2}" -f $i
    $seeded = ($seedQueue.Count -gt 0)
    $seed = if ($seeded) { $seedQueue.Dequeue() } else { [uint32]$rng.Next(1, [int]::MaxValue) }
    # [집중 맵] 판 번호 1, 1+N, 1+2N … (첫 판 포함 — 짧은 실행에서도 한 판은 돈다). 지정 시드 판은 제외(그 판 번호는 건너뛴다)
    $isFocus = ($FocusStage -ne "" -and -not $seeded -and (($i - 1) % $FocusEvery) -eq 0)
    $matchStage = if ($isFocus) { $FocusStage } else { $Stage }
    $mdir = Join-Path $OutDir $tag
    New-Item -ItemType Directory -Force $mdir | Out-Null
    $started = Get-Date
    Say "[$tag] 시작 seed=$seed$(if ($isFocus) { " · 집중 맵 $FocusStage" })"

    $common = @("-litenet", "-nosteam", "-screen-fullscreen", "0", "-screen-width", "960", "-screen-height", "540",
                "-autotest-out", "`"$mdir`"", "-autotest-tag", $tag,
                "-autotest-minutes", "$Minutes", "-autotest-timeout", "$TimeoutSec")
    # [H3-DSc L1] 서버 모드 — 호스트 대신 방장(master)이 서버에 접속해 같은 순서로 방을 꾸린다. 로그 이름은 호스트와 같게(host_player.log).
    $leadRole = if ($Net -eq "server") { "master" } else { "host" }
    if ($Net -eq "server") { $common += @("-autotest-addr", "127.0.0.1", "-autotest-port", "$ServerPort") }
    $hostArgs = @("-autotest", $leadRole, "-autotest-seed", "$seed", "-autotest-stage", $matchStage,
                  "-autotest-shape", $Shape, "-autotest-diff", "$Difficulty", "-autotest-speed", "$Speed",
                  "-logFile", "`"$(Join-Path $mdir 'host_player.log')`"") + $common
    if ($EquipAB) { $hostArgs += @("-autotest-equip", "ab") }
    if ($PlayerMoves) { $hostArgs += "-autotest-playermoves" }
    $clientArgs = @("-autotest", "client",
                    "-logFile", "`"$(Join-Path $mdir 'client_player.log')`"") + $common

    $sp = $null
    if ($Net -eq "server") {
        # -devseed = 방장 시드 그대로(재현) · -mastername = 접속 순서와 무관하게 방장 지정(같은 순간 접속 경합, 11-24 실측). 판이 끝나 전원이 나가면 서버가 스스로 끝난다
        $sp = Start-Process -FilePath "dotnet" -ArgumentList @("`"$serverDll`"", "-port", "$ServerPort", "-devseed", "-mastername", "AutoTestMaster") `
              -PassThru -WindowStyle Hidden -RedirectStandardOutput (Join-Path $mdir "server.log") -RedirectStandardError (Join-Path $mdir "server_err.log")
        Start-Sleep -Seconds 2
        if ($sp.HasExited) { Say "[$tag] ❌ 데디 서버가 바로 끝났다 (exit $($sp.ExitCode)) — server_err.log 확인" }
    }

    $hp = Start-Process -FilePath $exe -ArgumentList $hostArgs -PassThru
    Start-Sleep -Seconds 8
    $cp = Start-Process -FilePath $exe -ArgumentList $clientArgs -PassThru

    # 게임 쪽 상한 + 여유 2분. 넘기면 강제 종료.
    $deadline = $started.AddSeconds($TimeoutSec + 120)
    # 호스트가 먼저 끝내고 나가면 클라가 승패를 못 받은 채 남는다 (짧은 1v1 판, 2026-10-22 m05 실측 — 실제 상한 60분까지 대기).
    # 락스텝이라 클라는 호스트보다 몇 틱 이상 뒤처질 수 없다 → 호스트 정상 종료 뒤 유예가 지나면 클라를 정리한다.
    $hostExitAt = $null; $clientLeftBehind = $false
    while ((-not $hp.HasExited -or -not $cp.HasExited) -and (Get-Date) -lt $deadline) {
        Start-Sleep -Seconds 10
        if ($hp.HasExited -and -not $cp.HasExited) {
            if ($null -eq $hostExitAt) { $hostExitAt = Get-Date }
            elseif (((Get-Date) - $hostExitAt).TotalSeconds -ge $ClientGraceSec) { $clientLeftBehind = $true; break }
        }
    }
    foreach ($p in @($hp, $cp)) { if (-not $p.HasExited) { Say "[$tag] ⚠️ 강제 종료 pid=$($p.Id)"; Stop-Process -Id $p.Id -Force } }
    Start-Sleep -Seconds 2
    if ($sp) {
        Start-Sleep -Seconds 3
        if (-not $sp.HasExited) { Say "[$tag] ⚠️ 데디 서버가 판 뒤에도 남아 종료 pid=$($sp.Id)"; Stop-Process -Id $sp.Id -Force }
    }

    # 이 판에 생긴 DesyncLogs · 매치 로그 · 리플레이를 판 폴더로 **옮긴다** (두 프로세스가 같은 persistentDataPath 를 쓴다).
    #   옮기는 이유: ① 남겨 두면 다음 스팀 실행의 '고아 트레이스 회수'가 _crashed/ 로 올린다(강제 종료 판은 기준선도 못 당긴다)
    #               ② 사람 플레이 기록 폴더에 하룻밤 수십 판이 섞여 매치 분석 창 표본을 흐린다 ③ 디스크가 쌓인다
    foreach ($sub in @("DesyncLogs", "MatchLogs", "Replays")) {
        $src = Join-Path $dataDir $sub
        if (-not (Test-Path $src)) { continue }
        # ⚠️ 같은 PC 에서 에디터·다른 게임이 돌면 그쪽 로그도 이 폴더에 생기고, 열린 파일은 옮길 수 없다.
        #   예외 하나로 실행기가 죽어 판 결과가 기록되지 않았다(10-24 m14·m09: 에디터 플레이의 hash_p0_host 가 잠김) → 건너뛴다.
        Get-ChildItem $src -File | Where-Object { $_.LastWriteTime -ge $started } |
            ForEach-Object {
                try { Move-Item $_.FullName -Destination $mdir -Force -ErrorAction Stop }
                catch { Say "[$tag] ⚠️ 옮기지 못함(다른 프로세스가 사용 중?): $($_.Exception.Message)" }
            }
    }

    if ($Net -eq "server") { Rename-MasterAsHost $mdir $tag }

    # 판정 — 둘 다 결과 파일이 있고, 같은 결과·같은 틱(±2, 서버 모드 ±5)이어야 PASS
    #   서버 모드 허용 폭: 클라는 방장 입력을 서버 경유로 받아 입력 지연(3틱)만큼 방장보다 앞설 수 있다 (11-24 4:4 시험 18005 대 18009, 해시 전부 일치)
    $endTickTol = if ($Net -eq "server") { 5 } else { 2 }
    $h = $null; $c = $null
    $hf = Join-Path $mdir "autotest_${tag}_host.json"; $cf = Join-Path $mdir "autotest_${tag}_client.json"
    if (Test-Path $hf) { $h = Get-Content $hf -Raw -Encoding UTF8 | ConvertFrom-Json }
    if (Test-Path $cf) { $c = Get-Content $cf -Raw -Encoding UTF8 | ConvertFrom-Json }

    $verdict = "ERROR"; $detail = ""
    if (($h -and $h.desync) -or ($c -and $c.desync)) {
        $verdict = "DESYNC"
        $detail = if ($h -and $h.desync) { $h.detail } else { $c.detail }
    } elseif ($h -and -not $c -and $clientLeftBehind -and $h.exitCode -eq 0) {
        # 호스트는 정상 종료(승패·시간 상한), 클라는 그 직전까지 발산 없이 따라왔다 → 동기화 문제 아님
        $verdict = "PASS"; $detail = "$($h.detail) · 클라 미종료(호스트 종료 후 ${ClientGraceSec}초 정리)"
    } elseif (-not $h -or -not $c) {
        $detail = "결과 파일 없음 (host=$([bool]$h) client=$([bool]$c)) — player.log 확인"
    } elseif ($h.exitCode -ne 0 -or $c.exitCode -ne 0) {
        $detail = "host=$($h.result): $($h.detail) / client=$($c.result): $($c.detail)"
    } elseif ($h.result -ne $c.result -or [math]::Abs($h.tick - $c.tick) -gt $endTickTol) {
        $detail = "호스트·클라 종료가 다르다: host=$($h.result)@$($h.tick) client=$($c.result)@$($c.tick)"
    } else {
        $verdict = "PASS"; $detail = $h.detail
    }

    # [S0-4 G25] 크래시 서명 — 정상 판이 아니면 양쪽 player.log 끝의 네이티브 스택을 서명으로 (아래 실행기 오탐 판단보다 먼저 본다).
    $sigs = @{}
    if ($verdict -eq "ERROR" -or $verdict -eq "DESYNC") {
        foreach ($role in @("host", "client")) {
            $sg = Get-CrashSignature (Join-Path $mdir "${role}_player.log")
            if ($sg) { $sigs[$role] = $sg }
        }
    }

    # [S0-4 G16] 실행기 오탐 RUNNER_MISMATCH — 시뮬은 발산하지 않았는데 '종료 방식' 만 달라 ERROR 가 된 판.
    #   조건: 양쪽 결과 파일 있음 · 양쪽 desync 아님 · 양쪽 firstDesyncTick < 0 · 해시 CSV 공통 틱 전부 일치, 그리고 둘 중 하나
    #     ① 양쪽 exit 0 · 양쪽 time_limit · 틱 차이 ≤ max(8, 2×배속) (time_limit 종료 틱을 프레임에서 읽어 72000 대 72003 — 20261120 R1 m51)
    #        ⚠️ game_end 끼리 틱 차이 > 2 · game_end 대 time_limit 은 ERROR 그대로 — game_end 틱은 sim 의 승리 틱이라 차이 자체가 승패 발산이다
    #     ② 한쪽 정상 종료(game_end/time_limit), 다른 쪽은 'aborted'(연결 해제) 이고 간격(정상 쪽 틱 − 끊긴 쪽 틱)이 −2 ~ 600
    #        (호스트가 승리 후 나가 뒤처진 클라가 스스로 끝냄 — 20261113 R18 m36 · 20261120 R2 m46·R3 m14, 실측 간격 106~325)
    #        'stopped'(승패 없이 세션 이탈 — 예외로 멈췄을 수 있다)와 간격 600 초과는 ERROR(진단 대상) 그대로.
    #        끊긴 쪽 결과에 exceptions 가 있으면 0 이어야 한다(예외로 멈춘 것을 덮지 않으려고 · 필드 없는 옛 빌드는 이 조건 건너뜀)
    #   PASS 도 FAIL 도 아닌 별도 분류 → 이상 판으로 세지 않고 리포트에 따로 센다. 해시가 없거나 어긋나면 ERROR 그대로.
    #   ⚠️ 어느 쪽이든 player.log 에 크래시 서명이 있으면 ERROR 그대로 — 결과 JSON 의 exitCode·result 는 게임이 써 둔 값이라
    #      'aborted 를 쓴 뒤 정리 중 네이티브 크래시' 를 못 거른다. 아래 크래시 블록이 분류한다.
    if ($verdict -eq "ERROR" -and $h -and $c -and -not $h.desync -and -not $c.desync -and
        [int]$h.firstDesyncTick -lt 0 -and [int]$c.firstDesyncTick -lt 0) {
        $endOk = @("game_end", "time_limit")
        $tickTol = [math]::Max(8, 2 * $Speed)
        $caseA = ($h.exitCode -eq 0 -and $c.exitCode -eq 0 -and $h.result -eq "time_limit" -and $c.result -eq "time_limit" -and
                  [math]::Abs([int]$h.tick - [int]$c.tick) -le $tickTol)
        # 끊긴 쪽($cut)이 'aborted' · 예외 0(필드 있을 때) · 정상 쪽($ok)과의 간격 −2~600
        $cutOk = {
            param($ok, $cut)
            if (-not ($ok.exitCode -eq 0 -and $endOk -contains $ok.result -and $cut.result -eq "aborted")) { return $false }
            if ($cut.PSObject.Properties['exceptions'] -and $null -ne $cut.exceptions -and [int]$cut.exceptions -ne 0) { return $false }
            $gap = [int]$ok.tick - [int]$cut.tick
            return ($gap -ge -2 -and $gap -le 600)
        }
        $caseB = ((& $cutOk $h $c) -or (& $cutOk $c $h))
        if (($caseA -or $caseB) -and $sigs.Count -gt 0) {
            $detail += " · 네이티브 크래시 흔적 — 실행기 오탐으로 보지 않음"
        } elseif ($caseA -or $caseB) {
            $ha = Test-HashSharedAgree $mdir
            if ($ha.Ok -eq $true) {
                $verdict = "RUNNER_MISMATCH"
                $detail = "실행기 오탐(발산 없음 · 공통 해시 $($ha.Shared)틱 일치): host=$($h.result)@$($h.tick) client=$($c.result)@$($c.tick)"
            } elseif ($ha.Ok -eq $false) {
                $detail += " · ⚠️ 해시 CSV 불일치 T$($ha.FirstBad) (firstDesyncTick 은 -1)"
            } else {
                $detail += " · 해시 CSV 없음 — 실행기 오탐인지 판단 불가"
            }
        }
    }

    # [S0-4 G25] 크래시 분류 — 서명은 위에서 양쪽 다 읽었다($sigs · 실행기 오탐 판은 서명이 없을 때만 나므로 crash_sig 빈칸).
    #   '크래시 난 쪽' = 결과 파일이 없는 쪽을 먼저(크래시로 죽으면 결과를 못 쓴다). 둘 다 있으면 호스트 먼저.
    #   crash_sig = 서명 있는 쪽 전부를 '|' 로 (크래시 난 쪽 먼저 · 같은 서명은 한 번). crash_known = 전부 알려진 서명일 때만 그 Id.
    #   ENGINE_CRASH 는 서명 있는 모든 쪽이 알려진 서명 + verdict ERROR + 크래시 난 쪽의 결과 파일이 없을 때만
    #     — 결과 파일이 있으면 판정 원인이 따로 있고, 다른 쪽에 미분류 서명이 있으면 그 크래시를 덮게 된다
    $crashSig = ""; $crashRole = ""; $crashKnown = ""
    if ($sigs.Count -gt 0) {
        $noResult = @{ host = (-not $h); client = (-not $c) }
        foreach ($role in @("host", "client")) { if ($sigs.ContainsKey($role) -and $noResult[$role]) { $crashRole = $role; break } }
        if (-not $crashRole) { foreach ($role in @("host", "client")) { if ($sigs.ContainsKey($role)) { $crashRole = $role; break } } }
        $sigRoles = @($crashRole) + @(@("host", "client") | Where-Object { $_ -ne $crashRole -and $sigs.ContainsKey($_) })
        $kcByRole = @{}
        foreach ($role in $sigRoles) { $kcOne = Find-KnownCrash $sigs[$role]; if ($kcOne) { $kcByRole[$role] = $kcOne } }
        $allKnown = ($kcByRole.Count -eq $sigRoles.Count)
        $crashSig = (@($sigRoles | ForEach-Object { $sigs[$_] } | Select-Object -Unique)) -join '|'
        if ($allKnown) { $crashKnown = (@($sigRoles | ForEach-Object { $kcByRole[$_].Id } | Select-Object -Unique)) -join '|' }
        if ($verdict -eq "ERROR" -and $allKnown -and $noResult[$crashRole]) {
            $verdict = "ENGINE_CRASH"
            $detail = "엔진 크래시(알려짐: $crashKnown) $crashRole · $detail"
        } else {
            $parts = @($sigRoles | ForEach-Object { "$_ 네이티브 크래시$(if ($kcByRole.ContainsKey($_)) { "(알려짐: $($kcByRole[$_].Id))" } else { '(미분류)' })" })
            $why = if ($kcByRole.Count -gt 0 -and -not $allKnown) { " — 미분류 서명 있음 → 이상 판 유지" }
                   elseif ($allKnown -and -not $noResult[$crashRole]) { " — 결과 파일 있음 → 이상 판 유지" } else { "" }
            $detail = "$($parts -join ' · ')$why · $detail"
        }
    }

    $fdt = -1
    if ($h -and $h.firstDesyncTick -ge 0) { $fdt = [int]$h.firstDesyncTick } elseif ($c -and $c.firstDesyncTick -ge 0) { $fdt = [int]$c.firstDesyncTick }
    # [H3-STUCKBUILDER] 건설 도달 실패(호스트 기준 — 시뮬은 양쪽 같다). 판정에는 넣지 않고 리포트가 집계한다.
    $bu = if ($h -and $null -ne $h.buildUnreachableCancels) { [int]$h.buildUnreachableCancels } else { -1 }
    $buFirst = if ($h -and $h.buildUnreachableFirst) { ($h.buildUnreachableFirst -replace '[,\r\n]', ' ') } else { "" }
    # [H3-STUCKUNIT] 유닛 끼임 A 막힌 칸 위 / B 주머니 갇힘 / C 장시간 제자리 (호스트 기준). -1 = 옛 빌드라 값 없음
    $sa = if ($h -and $null -ne $h.stuckOnBlocked) { [int]$h.stuckOnBlocked } else { -1 }
    $sb = if ($h -and $null -ne $h.stuckPocket) { [int]$h.stuckPocket } else { -1 }
    $sc = if ($h -and $null -ne $h.stuckIdle) { [int]$h.stuckIdle } else { -1 }
    $sFirst = if ($h -and $h.stuckFirst) { ($h.stuckFirst -replace '[,\r\n]', ' ') } else { "" }
    $sCases = if ($h -and $h.stuckCases) { ($h.stuckCases -replace '[,\r\n]', ' ') } else { "" }
    # [야간 이동 점검 2026-10-30] D 좁은 범위 맴돎 · 길 없음 이동 명령 · 이동 이상 로그 요약. -1 = 옛 빌드라 값 없음
    $sd = if ($h -and $null -ne $h.stuckWander) { [int]$h.stuckWander } else { -1 }
    $mu = if ($h -and $null -ne $h.moveUnreachable) { [int]$h.moveUnreachable } else { -1 }
    $mn = if ($h -and $null -ne $h.moveNoProgress) { [int]$h.moveNoProgress } else { -1 }
    $pd = if ($h -and $h.stuckPocketDetail) { ($h.stuckPocketDetail -replace '[,\r\n]', ' ') } else { "" }
    $ma = Read-MoveAnomaly $mdir
    $pl = Read-PathLoad $mdir   # [H3-PATHAUDIT] 길찾기 부하 (판정에는 넣지 않는다 — 리포트 '길찾기 부하' 절)
    # [H3-REFAC] 리팩토링 검증 가드 · 예외 — 호스트+클라 합계(그림자 비교는 양쪽에서 돈다). -1 = 옛 빌드라 값 없음. 판정에는 넣지 않는다.
    $sumOf = { param($a, $b) if ($null -eq $a -and $null -eq $b) { -1 } else { [int]$(if ($null -ne $a) { $a } else { 0 }) + [int]$(if ($null -ne $b) { $b } else { 0 }) } }
    $rfM = & $sumOf $h.refacMismatch $c.refacMismatch
    $rfO = & $sumOf $h.refacObserved $c.refacObserved
    $exN = & $sumOf $h.exceptions $c.exceptions
    $erN = & $sumOf $h.errors $c.errors
    $pick = { param($a, $b) $v = if ($a) { $a } elseif ($b) { $b } else { "" }; ($v -replace '[,\r\n]', ' ') }
    $rfMKeys = & $pick $h.refacMismatchKeys $c.refacMismatchKeys
    $rfMFirst = & $pick $h.refacMismatchFirst $c.refacMismatchFirst
    $rfOKeys = & $pick $h.refacObservedKeys $c.refacObservedKeys
    # [H3-REFAC 졸업 규칙] 키별 그림자 비교 횟수 "키:횟수" — 호스트 값(없으면 클라). 리포트가 '비교가 일어난 판 수'를 센다
    $rfCKeys = & $pick $h.refacCheckKeys $c.refacCheckKeys
    $exFirst = & $pick $h.exceptionFirst $c.exceptionFirst
    $freed = 0
    # [집중 맵] 집중 판은 PASS 여도 지우지 않는다 — 길찾기 사례를 이동 이상·타겟 추적 로그로 따라가야 한다
    if ($verdict -eq "PASS" -and -not $KeepAllLogs -and -not $isFocus) {
        $unitIssue = ($sa -gt 0) -or ($sc -gt 0) -or ($sd -gt 0)
        $freed = Remove-HeavyLogs $mdir $unitIssue
    }
    $row = @($tag, $seed, $verdict, $h.result, $c.result, $h.tick, $c.tick, $fdt, $h.stage, $h.shape, ($detail -replace '[,\r\n]', ' '), $bu, $buFirst, $sa, $sb, $sc, $sFirst, $sCases,
             $sd, $mu, $mn, $ma.stuck, $ma.teleport, $ma.zigzag, $ma.nopath, $ma.hitch, $pd, $freed, $h.difficulty,
             $rfM, $rfMKeys, $rfMFirst, $rfO, $rfOKeys, $exN, $erN, $exFirst, ($crashSig -replace '[,\r\n]', ' '), $crashKnown, $(if ($isFocus) { 1 } else { 0 }), $Net,
             $pl.perMin, $pl.per100, $pl.failPct, $pl.nodesPerMin, $pl.peak, $pl.peakAt, $pl.avgUnits,
             ($pl.sys -replace '[,\r\n]', ' '), ($pl.kind -replace '[,\r\n]', ' '), ($pl.top -replace '[,\r\n]', ' '), $pl.amstall, ($ma.hitchTags -replace '[,\r\n]', ' '), $rfCKeys, $pl.amstallShip)
    ($row -join ",") | Add-Content -Path $summary -Encoding UTF8
    $mins = [int]((Get-Date) - $started).TotalMinutes
    Say "[$tag] $verdict ($mins 분) $detail · 끼임 A$sa B$sb C$sc D$sd · 길없음 $mu(정지 $mn) · A* 분당 $($pl.perMin)(실패 $($pl.failPct)%) · 로그 정리 ${freed}MB$(if ($isFocus) { ' · 집중 맵(로그 보존)' })"

    if ($verdict -eq "PASS") { $pass++ }
    elseif ($verdict -eq "RUNNER_MISMATCH" -or $verdict -eq "ENGINE_CRASH") {
        # 이상 판이 아니다 — digest(진단 입력)를 만들지 않고, StopOnAnomaly 도 걸지 않는다. 판 로그는 남긴다.
        $benign++
    } else {
        $anomaly++
        Write-Digest $mdir $tag $seed $verdict $detail $h $c $fdt
        if ($StopOnAnomaly) { Say "이상 발생 — 남은 판 중단"; break }
    }
}

Say "끝: PASS $pass · 이상 $anomaly · 오탐/알려진 크래시 $benign → $summary"
if ($anomaly -gt 0) { exit 1 } else { exit 0 }
