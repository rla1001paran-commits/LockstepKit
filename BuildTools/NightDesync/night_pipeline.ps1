<#
.SYNOPSIS
  야간 무인 동기화 파이프라인 — 동기화 → 빌드 → 테스트(마감까지) → 이상 시 Claude 진단·수정(사건당 5회) → 새 시드로 계속 … 마감 → 아침 리포트.

.DESCRIPTION
  규칙 (2026-10-20 확정):
    1. 작업 폴더(E:\P.SYW)를 야간 작업 사본(D:\P.SYW_Night)으로 미러링한다. 미커밋 변경 포함.
       → 켜 둔 에디터와 무관하게 배치 빌드되고, 사용자 작업물에 손대지 않는다.
    2. 빌드 후 마감(기본 06:00)까지 시드를 바꿔 AI vs AI 테스트를 계속 돌린다. 이상 없으면 그대로 끝 (토큰 0).
    3. 이상(DESYNC/ERROR)이 나면 테스트를 멈추고 Claude 무인 세션으로 진단·수정 반복 (사건당 기본 5회, 마감 넘기지 않음).
       사건이 끝나면(수정·포기·회차 소진) 새 시드로 테스트를 이어 간다 — 빌드·실행 오류도 복구 후 계속, 마감까지 멈추지 않는다.
       회차 = Claude(진단 로그 추가 or 수정) → 재빌드 → 같은 시드 재실행 → 요약.
    4. 수정 확인 기준: 같은 시드 + 새 시드 3판 통과. 수정은 fix.patch 로만 남긴다 (E:\P.SYW 불변).
    5. 출근 후 NightReport\{날짜}\report.md 확인 → 사용자가 svn patch 로 적용 · 직접 커밋.

  Claude 권한: 작업 사본 안 Read/Glob/Grep/Edit/Write 만 (acceptEdits). Bash 없음 → 빌드·실행·SVN 불가.

  판정 모드 (-Judge, 2026-11-21 S0-4): 리팩토링 검증 밤용. Claude 회차 없음 · 이상 판(DESYNC/ERROR) = FAIL 그대로 ·
    실행기 오탐(RUNNER_MISMATCH)·알려진 엔진 크래시(ENGINE_CRASH)는 따로 센다 · 유효 판 하한(-MinValidMatches) 미만이면 '무효한 밤'.
    A안 시간 분할: -JudgeUntil(기본 06:00)까지 판정만 → 그 뒤 판정 사건이 있으면 남은 시간에 기존 무인 진단·수정 흐름으로 사건을 본다
    ('판정 후 진단' 절 · 판정 결과 불변 · 그 수정 빌드로 판정 테스트를 다시 돌리지 않음). 사건이 없으면 마감까지 판정 계속.

.EXAMPLE
  # 퇴근할 때
  powershell -ExecutionPolicy Bypass -File E:\P.SYW\BuildTools\NightDesync\night_pipeline.ps1

.EXAMPLE
  # 동작 확인용 (마감 1시간 뒤, 판당 5분, 진단 2회)
  powershell -ExecutionPolicy Bypass -File E:\P.SYW\BuildTools\NightDesync\night_pipeline.ps1 -Until (Get-Date).AddHours(1).ToString("HH:mm") -Minutes 5 -MaxIterations 2

.EXAMPLE
  # 판정 밤 (무인 수정 없음 · 유효 판 50 이상이어야 유효)
  powershell -ExecutionPolicy Bypass -File E:\P.SYW\BuildTools\NightDesync\night_pipeline.ps1 -Speed 8 -Until "2026-11-24 09:00" -Judge

.EXAMPLE
  # 집중 맵 — 3판마다 1판을 개발 맵으로 (길찾기 이슈 맵 · 별도 리포트 report_focus_Stage_RainyDayWatercolor.md)
  powershell -ExecutionPolicy Bypass -File E:\P.SYW\BuildTools\NightDesync\night_pipeline.ps1 -Speed 8 -Until "2026-11-23 09:00" -Judge -JudgeUntil "2026-11-23 06:00" -FocusStage Stage_RainyDayWatercolor -FocusEvery 3
#>
param(
    [string]$Source = "E:\P.SYW",
    [string]$Night = "D:\P.SYW_Night",
    [string]$Until = "06:00",             # 마감 시각 (HH:mm, 지났으면 다음 날) 또는 "yyyy-MM-dd HH:mm"
    [int]$MaxIterations = 5,              # 사건당 진단·수정 회차 상한 (0 = 무제한). 넘으면 복원 후 새 시드로 테스트 계속
    [int]$RetryWaitMin = 10,              # 빌드·실행 실패 때 재시도 전 대기
    [int]$VerifyMatches = 3,              # 수정 검증 시 같은 시드 1판 + 새 시드 이 수만큼
    [int]$AgentTimeoutMin = 60,           # Claude 1회 실행 상한
    [int]$BuildTimeoutMin = 90,
    [int]$Minutes = 60,                   # 판당 게임 시간 상한 (run_night_desync.ps1 로 전달). 밸런싱 표본이 후반까지 가도록 60
    [int]$Speed = 4,
    [string]$Difficulty = "2,2,4,4,1,0,4:5,5:4",  # AI 난이도 (run_night_desync.ps1 로 전달). 0 쉬움 · 1 보통 · 2 어려움 · 4 매우어려움 · 5 강화(지휘관 AI) — 중복 = 가중치.
                                          #   2026-11-10 동기화가 안정돼 난이도 경로(매우어려움 본영 2채 등)도 돌린다. 밸런싱 리포트는 어려움 판만 표본
                                          #   'a:b' = 팀별(0팀 a · 1팀 b). 2026-12-08 매우어려움 대 강화를 양쪽 진형으로 섞는다(약 1/4 판) — 지휘관 AI 의 desync 검증 겸 승패 표본
    [string]$Model = "",                  # 비우면 claude 기본 모델
    [switch]$SkipSync,                    # 작업 사본 동기화 생략 (재시도용)
    [switch]$SkipBuild,                   # 첫 빌드 생략 (재시도용)
    [switch]$NoResync,                    # 사건 처리 뒤 원본(E:) 변경 감지·재동기화를 끈다
    [string[]]$CarryPatches = @(),        # 동기화 직후 다시 얹을 검증된 수정(fix.patch) — 실행을 갈아탈 때 앞 실행의 수정을 이어 받는다
    [string]$FirstSeeds = "",             # 라운드 1 에서 먼저 돌릴 시드 "123,123,456" (수정 검증용). 이 시드 판은 밸런싱 표본에서 뺀다
    [switch]$EquipAB,                     # [H3-EQUIP 실험] 판마다 한 팀만 상인 장비 (장비 팀 vs 무장비 팀). {Night}\BalanceData\equip_ab.txt 가 있어도 켜진다.
                                          #   이 판들은 밸런싱 리포트 표본에서 빠지고 '장비 실험' 절로만 나온다
    [switch]$NoPlayerMoves,               # [H3-NIGHTMOVE 2026-11-26] 기본 = AI 이동 일부를 플레이어 이동 경로로 섞는다(JU7-24 이동 방식 야간 검증). 이 스위치로 끈다
    [switch]$Balance,                     # [H3-NIGHTMOVE 2026-11-26] 누적 밸런싱 표본 · 리포트 — 기본 꺼짐(사용자 결정: 이동 섞기 테스트가 안정될 때까지 중단).
                                          #   섞기 판은 AI 행동이 평소와 달라 표본으로 쓰지 않는다. 다시 켜려면 -Balance -NoPlayerMoves
    [string]$Stage = "random",            # random = 정식 맵 중 시드로 · "a,b,c" = 그 맵들 중 시드로 (개발 맵 지정 가능, 2026-11-20 주간 테스트)
    [switch]$Judge,                       # [S0-4 판정 모드] 무인 진단·수정(Claude 회차)을 하지 않는다. 이상 판은 사건으로 기록만 하고 FAIL 로 센다.
                                          #   테스트가 이상 판에서 멈추지 않고 마감까지 이어 가며, 사건 뒤 재동기화도 없다(한 빌드를 판정).
                                          #   ⚠️ -MaxIterations 0 은 '끄기'가 아니라 '무제한' 이다 — 판정 밤은 이 스위치를 쓴다.
                                          #   night_autostart.ps1 은 같은 폴더 night_mode.json {"judge": true} 일 때 이걸 넘긴다
    [string]$JudgeUntil = "06:00",        # [S0-4 A안] 판정 모드에서 판정 테스트를 이 시각까지만 — 그 뒤 마감까지 남은 시간에 판정 사건(JUDGE_FAIL)이 있으면
                                          #   기존 무인 진단·수정 흐름으로 본다(리포트 '판정 후 진단' 절만 · 판정 결과 불변). 사건이 없으면 마감까지 판정 계속.
                                          #   "HH:mm" = 마감과 같은 날짜(마감 다음 날 09:00 → 다음 날 06:00) · "yyyy-MM-dd HH:mm" 도 된다. 마감 이후면 분할 없음
    [int]$MinValidMatches = 50,           # [S0-4] 유효 판 하한 — 테스트 판(지정 시드 반복·진단 재실행·검증 제외) PASS 가 이보다 적으면 '무효한 밤'(판정 모드) / 경고 줄(기본)
    [string]$FocusStage = "",             # [집중 맵 2026-11-21] 비우면 끔. stageId(개발 맵 가능 — 예 Stage_RainyDayWatercolor) → 판 실행기가 라운드마다 1판째부터
                                          #   FocusEvery 판마다 1판을 이 맵으로 돌린다. 집중 판은 판정 판으로 세고(유효 판 포함) · 밸런싱 표본에서 빠지고 ·
                                          #   PASS 여도 판 로그를 남기며 · report_focus_<맵>.md 로 따로 리포트한다(길찾기 관점). 사건 재실행·검증은 그 판의 맵으로
    [int]$FocusEvery = 3,                 #   집중 맵 간격 (1 = 전부 집중 맵)
    [ValidateSet("p2p", "server")]
    [string]$Net = "p2p",                 # [H3-DSc L1 2026-11-24] 연결 방식 — server = 로컬 데디 서버 + 방장 + 클라 (Unity 빌드 뒤 서버도 dotnet 빌드).
                                          #   night_autostart.ps1 은 night_mode.json "net" 을 넘긴다. 패치 전날은 p2p(스팀 배포와 같은 경로)로 돌린다
    [string]$UnityExe = ""              # 비우면 원본의 ProjectSettings\ProjectVersion.txt 버전을 Hub 경로에서 찾는다
)                                         #   (2026-11-20: 6000.6.0f1 고정값이 11-18 엔진 업그레이드 뒤 '파일 없음'으로 밤새 빌드 실패)

$ErrorActionPreference = "Stop"
# 실행 표식 — night_autostart.ps1 이 '돌고 있는 실행' 과 '끝나고 창(-NoExit)만 남은 실행' 을 가른다 (2026-11-21 주말 낮 자동 실행).
#   시작 = running · 끝(리포트 뒤 finally 또는 처리 안 된 오류) = done. NightReport 는 미러 대상 밖이다.
$runMarker = Join-Path $Night "NightReport\pipeline_pid_$PID.txt"
function Set-RunMarker([string]$state) {
    try {
        New-Item -ItemType Directory -Force (Split-Path $runMarker) | Out-Null
        Set-Content -Path $runMarker -Value "$state $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')" -Encoding UTF8
    } catch {}
}
Set-RunMarker "running"
trap { Set-RunMarker "done (오류)"; break }
# Claude Code 세션 안에서 띄우면 이 표식을 물려받아 무인 claude 가 "중첩 세션" 오류로 바로 죽는다
#   (2026-10-22 실측: 사건 3건이 진단 0회로 끝남). 이 프로세스와 자식에게서만 지운다.
Remove-Item Env:CLAUDECODE -ErrorAction SilentlyContinue
Remove-Item Env:CLAUDE_CODE_ENTRYPOINT -ErrorAction SilentlyContinue
$runner = Join-Path $PSScriptRoot "run_night_desync.ps1"
$promptTemplate = Join-Path $PSScriptRoot "night_agent_prompt.md"

# ── Unity 실행 파일 = 프로젝트 버전 따라감 ─────────────────────────────────
if (-not $UnityExe) {
    $verLine = Get-Content (Join-Path $Source "ProjectSettings\ProjectVersion.txt") | Where-Object { $_ -match '^m_EditorVersion:\s*(\S+)' } | Select-Object -First 1
    if ($verLine -match '^m_EditorVersion:\s*(\S+)') {
        $UnityExe = "C:\Program Files\Unity\Hub\Editor\$($Matches[1])\Editor\Unity.exe"
    }
}
if (-not $UnityExe -or -not (Test-Path $UnityExe)) {
    throw "Unity 실행 파일 없음: '$UnityExe' — 프로젝트 버전 에디터를 설치하거나 -UnityExe 로 지정"
}

# ── 마감 시각 ──────────────────────────────────────────────────────────────
# "HH:mm" = 오늘/내일 그 시각 · "yyyy-MM-dd HH:mm" = 날짜 지정 (여러 밤 연속 실행용)
$deadline = [datetime]::ParseExact($Until, [string[]]@("HH:mm", "yyyy-MM-dd HH:mm"), [System.Globalization.CultureInfo]::InvariantCulture, [System.Globalization.DateTimeStyles]::None)
if ($Until.Length -le 5 -and $deadline -le (Get-Date)) { $deadline = $deadline.AddDays(1) }
if ($deadline -le (Get-Date)) { throw "마감 $deadline 이 이미 지났다" }

# [S0-4 A안] 판정 기준 시각 — 판정 모드에서 이 시각까지만 판정 테스트, 그 뒤는 사건이 있으면 진단 단계.
#   "HH:mm" 은 마감과 같은 날짜로 본다. 마감 이후(또는 판정 모드 아님)면 분할 없음 = 마감까지 판정.
$judgeUntilAt = $deadline
if ($Judge) {
    $ju = [datetime]::ParseExact($JudgeUntil, [string[]]@("HH:mm", "yyyy-MM-dd HH:mm"), [System.Globalization.CultureInfo]::InvariantCulture, [System.Globalization.DateTimeStyles]::None)
    $judgeUntilAt = if ($JudgeUntil.Length -le 5) { $deadline.Date.Add($ju.TimeOfDay) } else { $ju }
    if ($judgeUntilAt -gt $deadline) { $judgeUntilAt = $deadline }
}
$judgeDecided = (-not $Judge) -or ($judgeUntilAt -ge $deadline)   # 판정 기준 시각 판단을 이미 했나 (분할 없음 = 처음부터 '했음')
$judgeDiagNote = ""                                              # 판정 기준 시각에 내린 판단 (리포트 '판정 후 진단' 절)
$judgeDiagAt = $null                                             # 그 판단을 실제로 내린 시각 — 판 실행기 여유만큼 기준 시각보다 이르다 (절 제목)
$judgeResynced = $false                                          # 판정 모드에서 라운드 복구가 원본을 다시 동기화했나 (한 빌드 판정이 깨짐 → 결과 줄 경고)
$DiagMinMin = 45                                                 # 진단 1회차 최소 시간(분) — 이보다 마감이 가까우면 회차를 시작하지 않는다
# 판 실행기가 마감 전 새 판을 시작하지 않는 여유(분) — run_night_desync.ps1 의 MinRemainingMin 계산과 같다
$runnerMinRemain = [math]::Max(25, [math]::Ceiling($Minutes / [double]$Speed) + 5)

# 실행마다 새 폴더 — 같은 날 다시 돌리면 판 폴더(m01…)가 겹쳐 앞 실행 파일과 섞인다 (2026-10-20 실측)
$dateTag = Get-Date -Format "yyyyMMdd_HHmm"
$reportDir = Join-Path $Night "NightReport\$dateTag"
New-Item -ItemType Directory -Force $reportDir | Out-Null
$log = Join-Path $reportDir "pipeline.log"
$notes = Join-Path $reportDir "notes.md"
$balanceDir = Join-Path $Night "BalanceData"   # 누적 밸런싱 표본 — 미러 대상 밖이라 밤을 넘어 쌓인다
# [H3-EQUIP 실험] 스위치 또는 파일 — 예약 실행(인자 고정)에서도 파일 하나로 켜고 끌 수 있게
if (-not $EquipAB -and (Test-Path (Join-Path $balanceDir "equip_ab.txt"))) { $EquipAB = [switch]::Present }
# [H3-STUCKUNIT] 유닛 끼임 누적 — 맵이 계속 추가되므로 밤을 넘어 맵별로 쌓는다(상시 점검). 지우면 처음부터 다시 센다
$stuckHistory = Join-Path $Night "StuckData\stuck_history.csv"
$pathHistory = Join-Path $Night "PathLoadData\pathload_history.csv"   # [H3-PATHAUDIT 2026-11-25] 길찾기 부하 판별 누적 (밤끼리 비교 기준)
$timeline = New-Object System.Collections.Generic.List[string]

function Say([string]$msg) {
    $line = "{0} {1}" -f (Get-Date -Format "HH:mm:ss"), $msg
    Write-Host $line
    Add-Content -Path $log -Value $line -Encoding UTF8
}

# [H3-EQUIP 실험] 실험 파일을 지우는 걸 잊었는가 (2026-11-11 사용자 요청 — "잊을 수 있으니 실행 때 알려 줘").
#   실험은 하룻밤용이다. 파일을 만든 날보다 '실행 밤'이 늦으면 알린다 — 실행 밤 = 낮 12시 전에 시작했으면 전날 밤.
#   알림만 하고 실험은 그대로 돈다(파일을 지워야 꺼진다). 팝업은 별도 프로세스라 무인 실행을 막지 않는다.
$equipAbStale = $null
$equipAbFile = Join-Path $balanceDir "equip_ab.txt"
if (Test-Path $equipAbFile) {
    $madeNight = (Get-Item $equipAbFile).LastWriteTime
    if ($madeNight.Hour -lt 12) { $madeNight = $madeNight.AddDays(-1) }
    $runNight = Get-Date
    if ($runNight.Hour -lt 12) { $runNight = $runNight.AddDays(-1) }
    if ($runNight.Date -gt $madeNight.Date) {
        $equipAbStale = "⚠️ 장비 실험 파일이 남아 있습니다 ($($madeNight.ToString('MM-dd')) 밤용) — 오늘 밤도 '한 팀만 장비' 실험으로 돌고, 이 판들은 밸런싱 표본에 쌓이지 않습니다. 끝내려면 $equipAbFile 를 지우세요."
        Write-Host $equipAbStale -ForegroundColor Yellow
        Add-Content -Path $log -Value $equipAbStale -Encoding UTF8
        $popup = "(New-Object -ComObject WScript.Shell).Popup('$($equipAbStale -replace "'", "''")', 0, '야간 테스트 — 장비 실험 파일', 48) | Out-Null"
        Start-Process powershell.exe -WindowStyle Hidden -ArgumentList @("-NoProfile", "-Command", $popup) | Out-Null
    }
}

# ── 절전 방지 (이 프로세스가 살아 있는 동안만) ─────────────────────────────
Add-Type -Namespace SYW -Name Power -MemberDefinition @'
[System.Runtime.InteropServices.DllImport("kernel32.dll")]
public static extern uint SetThreadExecutionState(uint esFlags);
'@
[void][SYW.Power]::SetThreadExecutionState([uint32]2147483651)   # CONTINUOUS | SYSTEM | DISPLAY

# ── 콘솔 '빠른 편집' 끄기 ─────────────────────────────────────────────────
# 창을 클릭하면 선택 모드가 되어 콘솔 출력이 막히고, 출력하던 자식(git 등)이 그대로 멈춘다 →
# 파이프라인 전체가 무증상 정지 (2026-10-23 실측: 창 제목 '선택 Windows PowerShell', git diff 에서 정지)
Add-Type -Namespace SYW -Name ConsoleMode -MemberDefinition @'
[System.Runtime.InteropServices.DllImport("kernel32.dll")]
public static extern System.IntPtr GetStdHandle(int nStdHandle);
[System.Runtime.InteropServices.DllImport("kernel32.dll")]
public static extern bool GetConsoleMode(System.IntPtr h, out uint mode);
[System.Runtime.InteropServices.DllImport("kernel32.dll")]
public static extern bool SetConsoleMode(System.IntPtr h, uint mode);
'@
$stdin = [SYW.ConsoleMode]::GetStdHandle(-10); $mode = [uint32]0
if ([SYW.ConsoleMode]::GetConsoleMode($stdin, [ref]$mode)) {
    [void][SYW.ConsoleMode]::SetConsoleMode($stdin, (($mode -band (-bnot [uint32]0x40)) -bor [uint32]0x80))   # -QUICK_EDIT | EXTENDED_FLAGS
}

# ── 단계 함수 ──────────────────────────────────────────────────────────────

function Sync-NightCopy {
    # 최상위 폴더만 제외한다 — /XD 에 이름만 주면 Assets 안의 같은 이름 폴더까지 빠진다.
    # 원본·사본 경로를 둘 다 줘야 /MIR 가 사본 쪽 전용 폴더(.git, NightReport, Library)를 지우지 않는다.
    $top = @("Library", "Temp", "Logs", "Build", "Build_il2cpp", "Builds", "obj", ".vs", ".idea", ".svn",
             ".git", "NightReport", "BalanceData", "StuckData", "PathLoadData", "MemoryCaptures", "ProfilerCaptures", "UserSettings")
    # [2026-12-06] PathLoadData 누락 → 실행마다 /MIR 가 길찾기 부하 누적을 지워 '최근 7밤 비교'가 늘 '기준 없음'이었다
    $xd = @(); foreach ($t in $top) { $xd += (Join-Path $Source $t); $xd += (Join-Path $Night $t) }
    # 개인 Claude 설정은 복사하지 않는다 — settings.local.json 의 autoMemoryDirectory 가 E: 공유 메모리를 가리켜
    # 무인 Claude 가 E:\P.SYW 에 쓰게 되고, CLAUDE.local.md 는 개인 규칙(커밋 위임 등)을 무인 세션에 싣는다.
    $xf = @((Join-Path $Source ".claude\settings.local.json"), (Join-Path $Source "CLAUDE.local.md"))

    Say "작업 사본 동기화: $Source → $Night"
    & robocopy $Source $Night /MIR /R:1 /W:1 /MT:16 /NFL /NDL /NP /NJH /XD @xd /XF @xf | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "robocopy 실패 (exit $LASTEXITCODE)" }

    # Library 는 처음 한 번만 복사한다 (재임포트 수십 분을 피하려고). 이후엔 사본의 Unity 가 스스로 갱신한다.
    $nightLib = Join-Path $Night "Library"
    if (-not (Test-Path $nightLib)) {
        Say "Library 최초 복사 (13GB 내외, 수 분)"
        & robocopy (Join-Path $Source "Library") $nightLib /E /R:0 /W:0 /MT:16 /NFL /NDL /NP /NJH | Out-Null
        if ($LASTEXITCODE -ge 8) { Say "⚠️ Library 일부 복사 실패 (exit $LASTEXITCODE) — 빌드 때 재임포트된다" }
    }
}

function Set-GitBaseline {
    # 작업 사본 안 로컬 git — Claude 수정분을 가르기 위한 기준점일 뿐, SVN 과 무관하고 어디에도 올라가지 않는다.
    Push-Location $Night
    try {
        if (-not (Test-Path ".git")) {
            git init -q
            git config core.autocrlf false
            git config core.safecrlf false
            git config user.name "night-pipeline"
            git config user.email "night@localhost"
            "/*`n!/Assets/`n/Assets/*`n!/Assets/Scripts/`n" | Set-Content -Path ".git\info\exclude" -Encoding ASCII -NoNewline
        }
        git add -A | Out-Null
        git commit -q --allow-empty -m "baseline $dateTag" | Out-Null
        return (git rev-parse HEAD).Trim()
    } finally { Pop-Location }
}

function Get-SourceRev {
    $rev = "0"
    try {
        $prev = $ErrorActionPreference; $ErrorActionPreference = "Continue"
        $out = & svnversion -n $Source 2>$null
        if ($LASTEXITCODE -eq 0 -and $out -match '^\d') { $rev = "$out".Trim() }
    } catch {} finally { $ErrorActionPreference = $prev }
    return $rev
}

function Get-SourceState([string]$savePatch = "") {
    # [S0-4 G17] 원본(E:) 작업 사본의 리비전 + 미커밋 변경 요약 — 리포트 머리에 '무엇을 빌드했나' 를 남긴다.
    #   svnversion · svn status 첫 열 집계 · svn diff 바이트의 SHA256 앞 12자리. 무엇이 실패해도 예외를 밖으로 내지 않는다.
    #   diff 는 cmd 리다이렉트로 바이트 그대로 받는다 — PowerShell 파이프를 거치면 CP949/UTF-8 디코딩으로 해시가 흔들린다.
    #   $savePatch 를 주면 그 diff 를 거기에 남긴다(동기화 시점 = 빌드에 들어간 미커밋 변경 원문).
    $s = [pscustomobject]@{ Rev = "?"; M = 0; A = 0; D = 0; Other = 0; Unver = 0; DiffHash = "?"; DiffKB = -1; At = (Get-Date -Format "MM-dd HH:mm"); Error = "" }
    $prev = $ErrorActionPreference; $ErrorActionPreference = "Continue"
    try {
        $out = & svnversion -n $Source 2>$null
        if ($LASTEXITCODE -eq 0 -and $out) { $s.Rev = "$out".Trim() }
    } catch { $s.Error += "svnversion: $_ " }
    try {
        foreach ($line in @(& svn status $Source 2>$null)) {
            if (-not $line -or $line.Length -lt 2) { continue }
            $c1 = $line.Substring(0, 1); $c2 = $line.Substring(1, 1)
            if ($c1 -eq 'M' -or ($c1 -eq ' ' -and $c2 -eq 'M')) { $s.M++ }
            elseif ($c1 -eq 'A') { $s.A++ }
            elseif ($c1 -eq 'D') { $s.D++ }
            elseif ($c1 -eq '?') { $s.Unver++ }
            elseif (@('R', 'C', '!', '~') -contains $c1) { $s.Other++ }
        }
    } catch { $s.Error += "svn status: $_ " }
    $tmp = Join-Path $env:TEMP ("night_srcdiff_{0}.patch" -f $PID)
    try {
        & cmd.exe /c "svn diff `"$Source`" > `"$tmp`" 2>nul"
        if (Test-Path $tmp) {
            $s.DiffKB = [math]::Round((Get-Item $tmp).Length / 1KB)
            $s.DiffHash = (Get-FileHash $tmp -Algorithm SHA256).Hash.Substring(0, 12).ToLowerInvariant()
            if ($savePatch) { Copy-Item $tmp $savePatch -Force }
        }
    } catch { $s.Error += "svn diff: $_ " }
    finally {
        Remove-Item $tmp -Force -ErrorAction SilentlyContinue
        $ErrorActionPreference = $prev
    }
    return $s
}

function Format-SourceState($s) {
    if (-not $s) { return "(기록 없음)" }
    $diff = if ($s.DiffKB -lt 0) { "diff 실패" } elseif ($s.DiffKB -eq 0 -and $s.M + $s.A + $s.D -eq 0) { "diff 없음" } else { "diff sha256 ``$($s.DiffHash)`` ($($s.DiffKB) KB)" }
    $t = "r``$($s.Rev)`` · 미커밋 M $($s.M) · A $($s.A) · D $($s.D)"
    if ($s.Other -gt 0) { $t += " · 기타(R/C/!/~) $($s.Other)" }
    $t += " · 미등록(?) $($s.Unver) · $diff"
    if ($s.Error) { $t += " · ⚠️ $($s.Error.Trim())" }
    return $t
}

# 이 실행에서 검증을 통과한 수정(+ -CarryPatches). 재동기화가 사본을 원본으로 덮으므로 그 뒤에 다시 얹는다.
$carried = New-Object System.Collections.Generic.List[string]
foreach ($p in $CarryPatches) { if ($p -and (Test-Path $p)) { $carried.Add((Resolve-Path $p).Path) } }

function Add-CarriedPatches {
    if ($carried.Count -eq 0) { return }
    Push-Location $Night
    try {
        foreach ($p in @($carried)) {
            $prev = $ErrorActionPreference; $ErrorActionPreference = "Continue"
            $out = & git apply -p0 --whitespace=nowarn $p 2>&1
            $ok = ($LASTEXITCODE -eq 0); $ErrorActionPreference = $prev
            if ($ok) { Say "검증된 수정 다시 얹음: $p" }
            else {
                # 원본이 같은 곳을 고쳤으면 충돌한다 — 그 수정은 원본 쪽이 대신한 것으로 보고 내려놓는다
                Say "⚠️ 수정 얹기 실패, 이후 빌드에서 제외: $p — $out"
                $timeline.Add("| 준비 | 수정 얹기 | $p | ⚠️ 충돌로 제외 |")
                [void]$carried.Remove($p)
            }
        }
    } finally { Pop-Location }
}

function Invoke-NightBuild([string]$buildLog) {
    # 작업 사본엔 .svn 이 없어 빌드 스크립트가 리비전을 못 읽는다 → 원본에서 읽어 넘긴다.
    $rev = Get-SourceRev
    Say "빌드 시작 (rev $rev)"
    $p = Start-Process -FilePath $UnityExe -PassThru -ArgumentList @(
        "-batchmode", "-quit", "-projectPath", "`"$Night`"", "-buildTarget", "Win64",
        "-executeMethod", "SevenYearsWar.EditorTools.SYW_BuildPipeline.BuildWindows64",
        "-syw-revision", $rev, "-syw-internal", "-logFile", "`"$buildLog`"")   # 사내 빌드 = 개발 스테이지 포함
    $null = $p.Handle   # ExitCode 를 읽으려면 핸들을 잡아 둬야 한다 (PS 5.1)
    if (-not $p.WaitForExit($BuildTimeoutMin * 60000)) { Stop-Process -Id $p.Id -Force; Say "❌ 빌드 시간 초과"; return $false }
    $ok = ($p.ExitCode -eq 0)
    Say ("빌드 " + $(if ($ok) { "완료" } else { "실패 (exit $($p.ExitCode))" }))
    if ($ok -and $Net -eq "server") { $ok = Invoke-ServerBuild ($buildLog -replace '\.log$', '_server.log') }
    return $ok
}

function Invoke-ServerBuild([string]$serverLog) {
    # [H3-DSc L1] 데디 서버(.NET 콘솔) — 같은 작업 사본의 공용 어셈블리 소스를 링크 컴파일한다 (Unity 빌드와 같은 소스 시점)
    $proj = Join-Path $Night "Server\SYW.DedicatedServer\SYW.DedicatedServer.csproj"
    if (-not (Test-Path $proj)) { Say "❌ 데디 서버 프로젝트가 없다: $proj"; return $false }
    $prev = $ErrorActionPreference; $ErrorActionPreference = "Continue"
    & dotnet build $proj -c Release -nologo -v q *> $serverLog
    $code = $LASTEXITCODE; $ErrorActionPreference = $prev
    Say ("데디 서버 빌드 " + $(if ($code -eq 0) { "완료" } else { "실패 (exit $code) — $serverLog" }))
    return ($code -eq 0)
}

function Write-BuildDigest([string]$buildLog, [string]$path) {
    $d = @("# 빌드 실패 요약", "- 원본: $buildLog", "", '```')
    if (Test-Path $buildLog) {
        $d += (Get-Content $buildLog -Encoding UTF8 | Where-Object { $_ -match "error CS|Exception|BuildPipeline\]" } | Select-Object -Unique -First 40)
    }
    $d += '```'
    $d | Set-Content -Path $path -Encoding UTF8
}

function Invoke-Tests([string]$outDir, [int]$maxMatches, [string]$seeds, [bool]$stopOnAnomaly, [datetime]$until = [datetime]::MinValue, [string]$stageOverride = "") {
    # $until 를 주지 않으면 마감($deadline). 판정 모드의 판정 단계만 판정 기준 시각을 준다
    # $stageOverride = 사건 재실행·검증용 맵(그 판이 돈 맵 규칙 — 집중 판이면 집중 맵). 주면 집중 맵 섞기를 하지 않는다
    if ($until -eq [datetime]::MinValue) { $until = $deadline }
    $runStage = if ($stageOverride) { $stageOverride } else { $Stage }
    $a = @("-NoProfile", "-ExecutionPolicy", "Bypass", "-File", $runner,
           "-ProjectDir", $Night, "-OutDir", $outDir, "-Until", $until.ToString("yyyy-MM-ddTHH:mm:ss"),
           "-MaxMatches", "$maxMatches", "-Minutes", "$Minutes", "-Speed", "$Speed", "-Difficulty", $Difficulty, "-Stage", $runStage,
           "-Net", $Net)
    if ($FocusStage -and -not $stageOverride) { $a += @("-FocusStage", $FocusStage, "-FocusEvery", "$FocusEvery") }
    if ($seeds) { $a += @("-Seeds", $seeds) }
    if ($stopOnAnomaly) { $a += "-StopOnAnomaly" }
    if ($EquipAB) { $a += "-EquipAB" }
    if (-not $NoPlayerMoves) { $a += "-PlayerMoves" }   # [H3-NIGHTMOVE]
    & powershell.exe @a | Out-Null
    return $LASTEXITCODE
}

function Save-BalanceLogs([string]$testDir, [string]$tag) {
    # 테스트 단계 PASS 판의 매치 로그만 누적한다 — 진단 재실행·검증 판(같은 시드 반복)은 섞지 않는다.
    # 라운드마다 판 폴더 이름(m01…)이 다시 시작되므로 라운드 태그로 폴더를 나눈다.
    $dest = Join-Path $balanceDir "logs\${dateTag}_$tag"
    $n = 0; $focusSkip = 0
    foreach ($row in (Read-Summary $testDir)) {
        if ($row.verdict -ne "PASS") { continue }
        if ($FirstSeeds -and (",$FirstSeeds," -like "*,$($row.seed),*")) { continue }   # 지정 시드 반복 판 = 표본 편중
        if (Test-FocusRow $row) { $focusSkip++; continue }                              # [집중 맵] 개발 맵 판 = 정식 맵 누적 표본 밖
        $src = Join-Path $testDir $row.match
        $files = @(Get-ChildItem $src -Filter "*.json" -ErrorAction SilentlyContinue | Where-Object { $_.Name -notlike "autotest_*" })
        if ($files.Count -eq 0) { continue }
        New-Item -ItemType Directory -Force $dest | Out-Null
        foreach ($f in $files) { Copy-Item $f.FullName -Destination (Join-Path $dest "$($row.match)_$($f.Name)") -Force }
        $n++
    }
    Say "밸런싱 표본 누적: $n 판 → $dest$(if ($focusSkip -gt 0) { " (집중 맵 판 $focusSkip 제외)" })"
}

function Invoke-BalanceReport {
    # 에디터 집계기(SYW_MatchAggregator)를 배치로 돌린다 — 승패 판정 로직을 두 벌 두지 않으려고.
    $out = Join-Path $balanceDir "balance_report.md"
    $blog = Join-Path $reportDir "balance_build.log"
    Say "누적 밸런싱 리포트 생성"
    $p = Start-Process -FilePath $UnityExe -PassThru -ArgumentList @(
        "-batchmode", "-quit", "-projectPath", "`"$Night`"",
        "-executeMethod", "SevenYearsWar.EditorTools.MatchAnalysis.SYW_NightBalanceReport.Run",
        "-syw-matchlogs", "`"$(Join-Path $balanceDir 'logs')`"", "-syw-out", "`"$out`"",
        "-syw-reset", "`"$(Join-Path $balanceDir 'reset.txt')`"", "-logFile", "`"$blog`"")
    $null = $p.Handle
    if (-not $p.WaitForExit(30 * 60000)) { Stop-Process -Id $p.Id -Force; Say "⚠️ 밸런싱 리포트 시간 초과"; return }
    if ($p.ExitCode -eq 0 -and (Test-Path $out)) { Copy-Item $out (Join-Path $reportDir "balance_report.md") -Force; Say "밸런싱 리포트 완료" }
    else { Say "⚠️ 밸런싱 리포트 실패 (exit $($p.ExitCode)) — $blog" }
}

function Read-Summary([string]$outDir) {
    $csv = Join-Path $outDir "summary.csv"
    if (-not (Test-Path $csv)) { return @() }
    return @(Import-Csv $csv -Encoding UTF8)
}

# [S0-4] 이상 판 = 진단·사건 대상. 실행기 오탐(RUNNER_MISMATCH)·알려진 엔진 크래시(ENGINE_CRASH)는 PASS 도 이상도 아닌 별도 분류.
$BenignVerdicts = @("RUNNER_MISMATCH", "ENGINE_CRASH")
function Test-Anomaly($row) { return ($row.verdict -ne "PASS" -and $BenignVerdicts -notcontains $row.verdict) }
function Test-FirstSeedRow($row, [int]$round) { return ($round -eq 1 -and $FirstSeeds -and (",$FirstSeeds," -like "*,$($row.seed),*")) }
# [집중 맵] 집중 판인가 — focus 열(1)이 기준. 열이 없거나 0 이어도 stage 가 집중 맵이면 그 맵 판으로 본다 (-Stage 목록에 같은 맵을 넣은 경우).
#   결과 파일이 없는 판(크래시)은 stage 가 빈칸이라 focus 열로만 잡힌다
function Test-FocusRow($row) {
    if (-not $FocusStage) { return $false }
    # focus 열이 있으면 그 값만 본다 — 정식 맵을 집중 맵으로 줬을 때 random 이 우연히 고른 정식 판을 집중 판으로 세지 않기 위해
    if ($row.PSObject.Properties['focus']) { return ("$($row.focus)" -eq "1") }
    return ("$($row.stage)" -eq $FocusStage)   # focus 열이 없는 옛 요약만 stage 로 대신
}
# 사건 재실행·검증에 넘길 맵 — 같은 시드라도 맵 규칙이 다르면 다른 판이 된다 (집중 판 = 집중 맵 · 그 밖 = -Stage)
function Get-RunStage($row) { if (Test-FocusRow $row) { return $FocusStage } else { return $Stage } }
# 크래시 서명이 알려진 목록에 맞는 판인가 — crash_known 열(서명 매칭 결과, verdict 와 무관). 열이 없는 옛 요약은 verdict 로 대신한다
function Test-KnownCrashRow($row) {
    if ($row.PSObject.Properties['crash_known']) { return [bool]$row.crash_known }
    return ($row.verdict -eq "ENGINE_CRASH")
}

function Add-StuckHistory($rows, [int]$round) {
    # [H3-STUCKUNIT] 이번 라운드 테스트 판의 끼임 값을 누적 파일에 붙인다. 옛 빌드 판(-1)·지정 시드 반복 판은 뺀다.
    $add = New-Object System.Collections.Generic.List[string]
    foreach ($row in $rows) {
        if ($null -eq $row.stuck_a -or $row.stuck_a -eq "" -or [int]$row.stuck_a -lt 0) { continue }
        if ($round -eq 1 -and $FirstSeeds -and (",$FirstSeeds," -like "*,$($row.seed),*")) { continue }
        $stuckRows.Add([pscustomobject]@{ Round = $round; Match = $row.match; Seed = $row.seed; Stage = $row.stage; Shape = (("{0} {1}" -f $row.shape, $row.difficulty).Trim())
            A = [int]$row.stuck_a; B = [int]$row.stuck_b; C = [int]$row.stuck_c; First = $row.stuck_first; Cases = $row.stuck_cases })
        $add.Add((@($dateTag, $round, $row.match, $row.seed, $row.stage, $row.shape, $row.host_tick,
                    $row.stuck_a, $row.stuck_b, $row.stuck_c, $row.stuck_first, $row.stuck_cases) -join ","))
    }
    if ($add.Count -eq 0) { return }
    if (-not (Test-Path $stuckHistory)) {
        New-Item -ItemType Directory -Force (Split-Path $stuckHistory) | Out-Null
        "run,round,match,seed,stage,shape,host_tick,stuck_a,stuck_b,stuck_c,stuck_first,stuck_cases" | Set-Content -Path $stuckHistory -Encoding UTF8
    }
    $add | Add-Content -Path $stuckHistory -Encoding UTF8
}

function Get-StuckReport {
    # [H3-STUCKUNIT] 리포트 절 — 이번 실행 요약 + 맵별 누적 + 맵별 몰리는 구역(8×8 칸 단위). 0 이 정상.
    $o = New-Object System.Collections.Generic.List[string]
    $o.Add(""); $o.Add("## 유닛 끼임 (H3-STUCKUNIT)"); $o.Add("")
    $o.Add("- A 막힌 칸 위(건물·나무·그림자 칸에 올라섬) · B 주머니 갇힘(걸어 나갈 길 없음, 15초+) · C 이동 중 30초+ 제자리 — 판당 같은 유닛은 한 번")
    if ($stuckRows.Count -eq 0) { $o.Add("- 이번 실행: 값이 있는 판 없음 (옛 빌드?)") }
    else {
        $hit = @($stuckRows | Where-Object { $_.A + $_.B + $_.C -gt 0 })
        $sa = ($stuckRows | Measure-Object A -Sum).Sum; $sb = ($stuckRows | Measure-Object B -Sum).Sum; $sc = ($stuckRows | Measure-Object C -Sum).Sum
        if ($hit.Count -eq 0) { $o.Add("- 이번 실행: ✅ $($stuckRows.Count)판 모두 0건") }
        else {
            $o.Add("- 이번 실행: ⚠️ $($hit.Count)/$($stuckRows.Count)판 — A $sa · B $sb · C $sc")
            $o.Add(""); $o.Add("| 라운드 | 판 | 시드 | 스테이지 | 구성 | A | B | C | 첫 사례 |"); $o.Add("|---|---|---|---|---|---|---|---|---|")
            foreach ($s in $hit) { $o.Add("| R$($s.Round) | $($s.Match) | $($s.Seed) | $($s.Stage) | $($s.Shape) | $($s.A) | $($s.B) | $($s.C) | $($s.First) |") }
        }
    }
    if (-not (Test-Path $stuckHistory)) { return $o }
    $hist = @(Import-Csv $stuckHistory -Encoding UTF8)
    if ($hist.Count -eq 0) { return $o }
    $o.Add(""); $o.Add("### 맵별 누적 (``StuckData\stuck_history.csv``, 첫 기록 $($hist[0].run))"); $o.Add("")
    $o.Add("| 스테이지 | 판 | 끼임 난 판 | A | B | C | 판당 | 몰리는 구역 (칸 x/y 8칸 단위 · 건수) |"); $o.Add("|---|---|---|---|---|---|---|---|")
    $maps = @($hist | Group-Object stage | ForEach-Object {
        $g = $_.Group
        $a = ($g | Measure-Object stuck_a -Sum).Sum; $b = ($g | Measure-Object stuck_b -Sum).Sum; $c = ($g | Measure-Object stuck_c -Sum).Sum
        $bins = @{}
        foreach ($r in $g) {
            if (-not $r.stuck_cases) { continue }
            foreach ($case in ($r.stuck_cases -split ';')) {
                if ($case -notmatch '^([ABC])@(-?\d+)/(-?\d+)$') { continue }
                $key = "{0}/{1}" -f ([math]::Floor([int]$Matches[2] / 8) * 8), ([math]::Floor([int]$Matches[3] / 8) * 8)
                if (-not $bins.ContainsKey($key)) { $bins[$key] = @{ A = 0; B = 0; C = 0 } }
                $bins[$key][$Matches[1]]++
            }
        }
        $top = @($bins.GetEnumerator() | Sort-Object { -($_.Value.A + $_.Value.B + $_.Value.C) } | Select-Object -First 3 | ForEach-Object {
            $v = $_.Value; $parts = @(); foreach ($k in "A", "B", "C") { if ($v[$k] -gt 0) { $parts += "$k$($v[$k])" } }
            "($($_.Key)) $($parts -join '·')" })
        [pscustomobject]@{ Stage = $_.Name; N = $g.Count; Hit = @($g | Where-Object { [int]$_.stuck_a + [int]$_.stuck_b + [int]$_.stuck_c -gt 0 }).Count
            A = $a; B = $b; C = $c; Rate = ($a + $b + $c) / [double]$g.Count; Top = ($top -join ' · ') }
    })
    foreach ($m in ($maps | Sort-Object Rate -Descending)) {
        $few = if ($m.N -lt 10) { " (표본 적음)" } else { "" }
        $o.Add("| $($m.Stage)$few | $($m.N) | $($m.Hit) | $($m.A) | $($m.B) | $($m.C) | $('{0:0.00}' -f $m.Rate) | $(if ($m.Top) { $m.Top } else { '—' }) |")
    }
    $o.Add(""); $o.Add("- 맵을 고친 뒤 그 맵을 새로 재려면 누적 파일에서 해당 스테이지 행만 지운다 · 첫 사례는 리플레이로 확인")
    return $o
}

# ── [H3-PATHAUDIT 2026-11-25] 길찾기 부하 ─────────────────────────────────────────
#   판 실행기가 호스트 pathload 로그의 '# PF' 요약을 summary.csv pf_* 열로 뽑는다(Read-PathLoad).
#   여기서는 ① PASS 판을 누적 파일에 붙이고 ② 시스템·A* 종류별 '유닛 100기당 분당 A*' 를 최근 밤들의 중앙값과 비교해
#   크게 늘어난 호출처를 경고한다. 판정(PASS/FAIL)에는 넣지 않는다.
$PathRiseRatio = 2.0        # 최근 밤 중앙값 대비 이 배율 이상이면 경고
$PathRiseFloor = 3.0        # 단, 유닛 100기당 분당 이 값 미만은 무시 (작은 값의 배율 노이즈)
$PathUnitLoopPerMin = 120   # 유닛 하나·시스템 하나가 1분에 이만큼 A* 를 부르면 루프 의심 (= 초당 2회)
$PathCompareRuns = 7        # 비교 기준 = 최근 이만큼의 밤
$AmStallAlertTicks = 3600   # [2026-11-26 r84520] 공격이동 유닛이 막혀 이만큼(3분) 넘게 같은 칸에서 기다리면 경고 — '명령하고 잊은 유닛이 제자리'

function ConvertFrom-PfList([string]$text) {
    # "Gathering=12.3:5 Movement=4.0:0" → @{ Gathering = @{ PerMin = 12.3; FailPct = 5 } … }
    $h = @{}
    if (-not $text) { return $h }
    foreach ($m in ([regex]::Matches($text, '(\w+)=([\d.]+):([\d.]+)'))) {
        $h[$m.Groups[1].Value] = @{ PerMin = [double]$m.Groups[2].Value; FailPct = [double]$m.Groups[3].Value }
    }
    return $h
}

function Add-PathLoadHistory($rows, [int]$round) {
    foreach ($row in $rows) {
        if (-not $row.PSObject.Properties['pf_per_min']) { continue }
        if ($row.pf_per_min -eq "" -or [int]$row.pf_per_min -lt 0) { continue }
        if ($row.verdict -ne "PASS") { continue }
        if ($round -eq 1 -and $FirstSeeds -and (",$FirstSeeds," -like "*,$($row.seed),*")) { continue }
        $pathRows.Add([pscustomobject]@{ Round = $round; Match = $row.match; Seed = $row.seed; Stage = $row.stage
            Shape = (("{0} {1}" -f $row.shape, $row.difficulty).Trim()); AvgUnits = [double]$row.pf_avg_units
            PerMin = [double]$row.pf_per_min; Per100 = [double]$row.pf_per100u; FailPct = [double]$row.pf_fail_pct
            Peak = [int]$row.pf_peak_tick; PeakAt = $row.pf_peak_at; Sys = $row.pf_sys; Kind = $row.pf_kind; Top = $row.pf_top
            AmStall = $(if ($row.PSObject.Properties['pf_amstall']) { $row.pf_amstall } else { "" })
            AmStallShip = $(if ($row.PSObject.Properties['pf_amstall_ship']) { $row.pf_amstall_ship } else { "" }) })
        if (-not (Test-Path $pathHistory)) {
            New-Item -ItemType Directory -Force (Split-Path $pathHistory) | Out-Null
            "run,round,match,seed,stage,shape,host_tick,avg_units,per_min,per100u,fail_pct,nodes_per_min,peak_tick,sys,kind,top" | Set-Content -Path $pathHistory -Encoding UTF8
        }
        (@($dateTag, $round, $row.match, $row.seed, $row.stage, $row.shape, $row.host_tick, $row.pf_avg_units, $row.pf_per_min, $row.pf_per100u,
           $row.pf_fail_pct, $row.pf_nodes_per_min, $row.pf_peak_tick, $row.pf_sys, $row.pf_kind, $row.pf_top) -join ",") |
            Add-Content -Path $pathHistory -Encoding UTF8
    }
}

function Get-PfNightMeans($items, [string]$field) {
    # 판 목록 → 호출처별 '유닛 100기당 분당 A*' 평균. 판에 없는 호출처는 0 으로 센다(평균 분모 = 판 수).
    $sum = @{}; $fail = @{}; $n = 0
    foreach ($it in $items) {
        $units = [double]$it.Units
        if ($units -le 0) { continue }
        $n++
        $h = ConvertFrom-PfList $it.$field
        foreach ($k in $h.Keys) {
            if (-not $sum.ContainsKey($k)) { $sum[$k] = 0.0; $fail[$k] = 0.0 }
            $sum[$k] += $h[$k].PerMin * 100.0 / $units
            $fail[$k] += $h[$k].FailPct
        }
    }
    $out = @{}
    foreach ($k in $sum.Keys) { $out[$k] = @{ Per100 = $sum[$k] / [math]::Max(1, $n); FailPct = $fail[$k] / [math]::Max(1, $n) } }
    return @{ N = $n; Map = $out }
}

function Get-PfCompareTable([string]$title, [string]$field, $tonightItems, $histByRun, [ref]$alerts) {
    $o = New-Object System.Collections.Generic.List[string]
    $now = Get-PfNightMeans $tonightItems $field
    # 최근 밤마다 평균 → 호출처별 중앙값
    $runMaps = @(); foreach ($g in $histByRun) { $runMaps += ,(Get-PfNightMeans $g.Group $field).Map }
    $keys = New-Object System.Collections.Generic.HashSet[string]
    foreach ($k in $now.Map.Keys) { [void]$keys.Add($k) }
    foreach ($m in $runMaps) { foreach ($k in $m.Keys) { [void]$keys.Add($k) } }
    $o.Add(""); $o.Add("### $title (유닛 100기당 분당 A* · 이번 밤 vs 최근 $($runMaps.Count)밤 중앙값)"); $o.Add("")
    $o.Add("| 호출처 | 이번 밤 | 기준(중앙값) | 배율 | 실패율 | |"); $o.Add("|---|---|---|---|---|---|")
    $rowsOut = foreach ($k in $keys) {
        $cur = if ($now.Map.ContainsKey($k)) { $now.Map[$k].Per100 } else { 0.0 }
        $fp = if ($now.Map.ContainsKey($k)) { $now.Map[$k].FailPct } else { 0.0 }
        $vals = @($runMaps | ForEach-Object { if ($_.ContainsKey($k)) { $_[$k].Per100 } else { 0.0 } } | Sort-Object)
        $base = if ($vals.Count -gt 0) { $vals[[int][math]::Floor(($vals.Count - 1) / 2)] } else { -1 }
        [pscustomobject]@{ Key = $k; Cur = $cur; Base = $base; Fail = $fp }
    }
    foreach ($r in ($rowsOut | Sort-Object Cur -Descending)) {
        $ratio = if ($r.Base -gt 0) { $r.Cur / $r.Base } else { -1 }
        $flag = ""
        if ($r.Base -lt 0) { $flag = "기준 없음" }
        elseif ($r.Base -eq 0 -and $r.Cur -ge $PathRiseFloor) { $flag = "⚠️ 새 호출처"; $alerts.Value.Add("$title $($r.Key): 새로 생김 ($('{0:0.0}' -f $r.Cur))") }
        elseif ($ratio -ge $PathRiseRatio -and $r.Cur -ge $PathRiseFloor) { $flag = "⚠️ 늘어남"; $alerts.Value.Add("$title $($r.Key): $('{0:0.0}' -f $r.Base) → $('{0:0.0}' -f $r.Cur) (×$('{0:0.0}' -f $ratio))") }
        $o.Add("| $($r.Key) | $('{0:0.0}' -f $r.Cur) | $(if ($r.Base -ge 0) { '{0:0.0}' -f $r.Base } else { '—' }) | $(if ($ratio -ge 0) { '×{0:0.0}' -f $ratio } else { '—' }) | $('{0:0}' -f $r.Fail)% | $flag |")
    }
    return $o
}

function Get-PathLoadReport {
    $o = New-Object System.Collections.Generic.List[string]
    $o.Add(""); $o.Add("## 길찾기 부하 (H3-PATHAUDIT)"); $o.Add("")
    if ($pathRows.Count -eq 0) { $o.Add("- 값이 있는 판 없음 (옛 빌드? — 길찾기 부하 계측은 2026-11-25 빌드부터)"); return $o }
    $n = $pathRows.Count
    $o.Add("- 호스트 기준 A* 호출을 **어느 시스템이 일으켰나**(시스템)와 **어떤 종류의 A* 인가**(종류)로 나눠 센다. 후반에 유닛이 늘어 커지는 효과를 빼려고 **유닛 100기당**으로 본다")
    $o.Add("- 경고 = 최근 $PathCompareRuns 밤 중앙값의 ×$PathRiseRatio 이상(유닛 100기당 분당 $PathRiseFloor 미만은 무시) · 유닛 하나가 1분에 $PathUnitLoopPerMin 회+ = 루프 의심. Other/Direct = 스코프 밖 호출처(새로 생긴 코드 경로)")
    $avg = { param($p) ($pathRows | Measure-Object $p -Average).Average }
    $o.Add("- 이번 실행 PASS ${n}판: 유닛 100기당 분당 A* $('{0:0.0}' -f (& $avg 'Per100')) · 분당 $('{0:0}' -f (& $avg 'PerMin')) · 실패율 $('{0:0.0}' -f (& $avg 'FailPct'))% · 틱당 최대 $(($pathRows | Measure-Object Peak -Maximum).Maximum)")

    # 비교 기준 — 누적 파일의 지난 밤들 (이번 실행 제외)
    $histByRun = @()
    if (Test-Path $pathHistory) {
        $hist = @(Import-Csv $pathHistory -Encoding UTF8 | Where-Object { $_.run -ne $dateTag })
        $histByRun = @($hist | ForEach-Object { [pscustomobject]@{ Run = $_.run; Units = $_.avg_units; Sys = $_.sys; Kind = $_.kind } } |
            Group-Object Run | Sort-Object Name -Descending | Select-Object -First $PathCompareRuns)
    }
    $tonight = @($pathRows | ForEach-Object { [pscustomobject]@{ Units = $_.AvgUnits; Sys = $_.Sys; Kind = $_.Kind } })
    $alerts = New-Object System.Collections.Generic.List[string]
    $sysT = Get-PfCompareTable "시스템별" "Sys" $tonight $histByRun ([ref]$alerts)
    $kindT = Get-PfCompareTable "A* 종류별" "Kind" $tonight $histByRun ([ref]$alerts)

    # 루프 의심 유닛 — 판마다 1분 최다 (유닛, 시스템)
    $loops = @($pathRows | Where-Object { $_.Top -match '/min @' } | ForEach-Object {
        $null = $_.Top -match '^(u\d+) (\w+) (\d+)/min @(M\d+)'
        [pscustomobject]@{ Row = $_; Unit = $Matches[1]; Sys = $Matches[2]; PerMin = [int]$Matches[3]; At = $Matches[4] } } |
        Where-Object { $_.PerMin -ge $PathUnitLoopPerMin } | Sort-Object PerMin -Descending)
    foreach ($l in ($loops | Select-Object -First 3)) { $alerts.Add("루프 의심 $($l.Row.Match) $($l.Unit) $($l.Sys) $($l.PerMin)/분 @$($l.At)") }

    # [2026-11-26 r84520] 공격이동 무진척 유예 — 막혀 '정지 상태로' 기다리는 유닛. STUCK(이동 점검)은 isMoving 틱만 세서 이걸 못 본다
    #   [2026-12-11] 배는 따로 센다 — 상위 정체가 전부 AI 함대(3×3 배)의 조선소 앞 귀환 혼잡이라 지상군 길막힘이 묻혔다.
    #   pf_amstall_ship 열이 있는 판 = amstall 은 지상만. 없는 판(옛 빌드) = 배가 섞여 있다 → '배 섞임' 으로 표시
    $toStall = {
        param($row, [string]$text, [string]$kind)
        $p = $text -split '\|'
        [pscustomobject]@{ Row = $row; Kind = $kind; Streaks = [int]$p[0]; Events = [int]$p[1]; Long = [int]$p[2]; MaxTicks = [int]$p[3]
            Unit = "u$($p[4])"; At = "($($p[5]),$($p[6]))"; Goal = "($($p[7]),$($p[8]))"; Start = "T$($p[9])" }
    }
    $stalls = @($pathRows | Where-Object { $_.AmStall -match '^\d+\|' } | ForEach-Object {
        & $toStall $_ $_.AmStall $(if ($_.AmStallShip -match '^\d+\|') { "지상" } else { "지상+배 섞임" }) })
    $shipStalls = @($pathRows | Where-Object { $_.AmStallShip -match '^\d+\|' } | ForEach-Object { & $toStall $_ $_.AmStallShip "배" })
    foreach ($s in @($stalls | Where-Object { $_.MaxTicks -ge $AmStallAlertTicks } | Sort-Object MaxTicks -Descending | Select-Object -First 3)) {
        $alerts.Add("공격이동 장기 정체 $($s.Row.Match) $($s.Unit) $('{0:0.0}' -f ($s.MaxTicks / 1200.0))분 @$($s.At) → $($s.Goal) ($($s.Start)부터)$(if ($s.Kind -ne '지상') { " · $($s.Kind)" })")
    }

    if ($histByRun.Count -eq 0) { $o.Add("- 비교 기준 없음 — 오늘이 첫 기록이다. 내일 밤부터 늘어난 호출처를 경고한다") }
    if ($alerts.Count -eq 0) { $o.Add("- ✅ 경고 없음") }
    else { $o.Add("- ⚠️ **경고 $($alerts.Count)건**"); foreach ($a in $alerts) { $o.Add("  - $a") } }

    foreach ($l in $sysT) { $o.Add($l) }
    foreach ($l in $kindT) { $o.Add($l) }

    if ($loops.Count -gt 0) {
        $o.Add(""); $o.Add("### 루프 의심 유닛 (1분에 $PathUnitLoopPerMin 회+ · 판 폴더 pathload_*_host_*.log 의 M 줄로 시점 확인)"); $o.Add("")
        $o.Add("| 라운드 | 판 | 시드 | 스테이지 | 유닛 | 시스템 | 분당 | 시점 |"); $o.Add("|---|---|---|---|---|---|---|---|")
        foreach ($l in ($loops | Select-Object -First 10)) { $o.Add("| R$($l.Row.Round) | $($l.Row.Match) | $($l.Row.Seed) | $($l.Row.Stage) | $($l.Unit) | $($l.Sys) | $($l.PerMin) | $($l.At) |") }
    }

    if ($stalls.Count -gt 0) {
        $sumStreaks = ($stalls | Measure-Object Streaks -Sum).Sum
        $sumLong = ($stalls | Measure-Object Long -Sum).Sum
        $gamesWith = @($stalls | Where-Object { $_.Streaks -gt 0 }).Count
        $mixed = @($stalls | Where-Object { $_.Kind -ne '지상' }).Count
        $o.Add(""); $o.Add("### 공격이동 무진척 — 지상 (아군에 막혀 기다리는 유닛 · r84520)"); $o.Add("")
        $o.Add("- 막힌 공격이동 유닛은 포기하지 않고 2초마다 다시 시도한다. 그동안 **정지 상태**라 '유닛 이상 동작'의 제자리(STUCK)에는 안 잡힌다 → 여기서 센다")
        $o.Add("- $($stalls.Count)판 중 $gamesWith 판 · 정체 $sumStreaks 건 · 1분 넘게 같은 칸 $sumLong 건 · 경고 = 한 정체가 $([int]($AmStallAlertTicks / 1200))분 이상")
        $o.Add("- 배는 아래 '배' 표로 따로 센다(2026-12-11).$(if ($mixed -gt 0) { " ⚠️ 옛 빌드 $mixed 판은 배가 섞여 있다(구분 칸 '지상+배 섞임')" })")
        $longest = @($stalls | Where-Object { $_.MaxTicks -gt 0 } | Sort-Object MaxTicks -Descending | Select-Object -First 5)
        if ($longest.Count -gt 0) {
            $o.Add(""); $o.Add("| 라운드 | 판 | 스테이지 | 구성 | 구분 | 정체 | 1분+ | 최장 | 유닛 | 칸 → 목표 | 시작 |"); $o.Add("|---|---|---|---|---|---|---|---|---|---|---|")
            foreach ($s in $longest) {
                $o.Add("| R$($s.Row.Round) | $($s.Row.Match) | $($s.Row.Stage) | $($s.Row.Shape) | $($s.Kind) | $($s.Streaks) | $($s.Long) | $('{0:0.0}' -f ($s.MaxTicks / 1200.0))분 | $($s.Unit) | $($s.At) → $($s.Goal) | $($s.Start) |")
            }
        }
    }

    if ($shipStalls.Count -gt 0) {
        # 배 — 경고에는 넣지 않는다. 대부분 AI 함대가 조선소 앞 귀환 지점(SYW_AIPlayer.NavalAir)에 못 들어간 것 (12-11 리플레이 확인 · AI 쪽 수정은 따로)
        $sumShip = ($shipStalls | Measure-Object Streaks -Sum).Sum
        $sumShipLong = ($shipStalls | Measure-Object Long -Sum).Sum
        $shipGames = @($shipStalls | Where-Object { $_.Streaks -gt 0 }).Count
        $o.Add(""); $o.Add("### 공격이동 무진척 — 배 (경고 제외)"); $o.Add("")
        $o.Add("- 대부분 AI 함대가 조선소 앞 귀환 지점에 못 들어가 서 있는 것(12-11 리플레이 확인). AI 가 귀환 명령을 반복해 보낸다")
        $o.Add("- $($shipStalls.Count)판 중 $shipGames 판 · 정체 $sumShip 건 · 1분 넘게 같은 칸 $sumShipLong 건")
        $longShip = @($shipStalls | Where-Object { $_.MaxTicks -gt 0 } | Sort-Object MaxTicks -Descending | Select-Object -First 3)
        if ($longShip.Count -gt 0) {
            $o.Add(""); $o.Add("| 라운드 | 판 | 스테이지 | 구성 | 정체 | 1분+ | 최장 | 유닛 | 칸 → 목표 | 시작 |"); $o.Add("|---|---|---|---|---|---|---|---|---|---|")
            foreach ($s in $longShip) {
                $o.Add("| R$($s.Row.Round) | $($s.Row.Match) | $($s.Row.Stage) | $($s.Row.Shape) | $($s.Streaks) | $($s.Long) | $('{0:0.0}' -f ($s.MaxTicks / 1200.0))분 | $($s.Unit) | $($s.At) → $($s.Goal) | $($s.Start) |")
            }
        }
    }

    $heavy = @($pathRows | Sort-Object Per100 -Descending | Select-Object -First 5)
    $o.Add(""); $o.Add("### 부하 큰 판 (유닛 100기당 상위 5)"); $o.Add("")
    $o.Add("| 라운드 | 판 | 시드 | 스테이지 | 구성 | 평균 유닛 | 100기당 분당 | 실패율 | 틱당 최대 | 많은 시스템 | 1분 최다 유닛 |"); $o.Add("|---|---|---|---|---|---|---|---|---|---|---|")
    foreach ($h in $heavy) {
        $topSys = (($h.Sys -split ' ') | Select-Object -First 2) -join ' '
        $o.Add("| R$($h.Round) | $($h.Match) | $($h.Seed) | $($h.Stage) | $($h.Shape) | $('{0:0}' -f $h.AvgUnits) | $('{0:0.0}' -f $h.Per100) | $('{0:0.0}' -f $h.FailPct)% | $($h.Peak) ($($h.PeakAt)) | $topSys | $($h.Top) |")
    }
    $o.Add(""); $o.Add("- 시스템·종류 칸 = ``이름=분당:실패%`` (판 폴더 ``pathload_*_host_*.log`` 끝 ``# PF`` 줄) · 누적 = ``PathLoadData\pathload_history.csv``")
    return $o
}

function Get-MoveCheckReport {
    # [야간 이동 점검 2026-10-30] 유닛 이상 동작 — 길 못 찾음 · 맴돎 · 제자리 · 순간이동 · 지그재그. 판정에는 넣지 않는다(동기화와 별개).
    $o = New-Object System.Collections.Generic.List[string]
    $o.Add(""); $o.Add("## 유닛 이상 동작 (야간 이동 점검)"); $o.Add("")
    if ($moveRows.Count -eq 0) { $o.Add("- 값이 있는 판 없음 (옛 빌드?)"); return $o }
    $n = $moveRows.Count
    function S($p) { return [int](($moveRows | Measure-Object $p -Sum).Sum) }
    $o.Add("- **D 맴돎** = 이동 중인데 40초 동안 4×4 칸 안을 못 벗어남(목표는 5칸+ 밖, 교전 중 제외) · **길 없음** = 목표까지 완전한 경로가 없던 이동 명령 · **못 감** = 그중 한 칸도 못 움직임")
    $o.Add("- **제자리** = 이동 명령인데 60틱+ 제자리(moveanomaly STUCK) · **순간이동** = 설명 안 되는 위치 점프(TELEPORT) · **지그재그** = 시뮬 걸음 방향이 계속 뒤집힘 · **막혀 정지** = 적에게 막혀 우회 경로 없이 정지")
    $o.Add("- 이번 실행 ${n}판 합계: D $(S 'D') · 길 없음 $(S 'Unreach') (못 감 $(S 'NoProg')) · 제자리 $(S 'MStuck') · 순간이동 $(S 'Tele') · 지그재그 $(S 'Zig') · 막혀 정지 $(S 'NoPath') · 500ms+ 끊김 $(S 'Hitch')")
    # [H3-DSe 2026-11-26] 500ms+ 끊김 원인 칸 — 판마다 'gc=1 snap=0 sim=0 …' (moveanomaly 요약 '# 끊김 칸' 줄). 옛 빌드 판은 빈 값이라 빠진다
    $hitchKeys = @('gc', 'snap', 'sim', 'env', 'start', 'end', 'none')
    $hitchSum = @{}; foreach ($k in $hitchKeys) { $hitchSum[$k] = 0 }
    $hitchGames = 0; $hitchTagged = 0; $hitchMulti = @()
    foreach ($mr in $moveRows) {
        if ($mr.Hitch -le 0) { continue }
        $hitchGames++
        if (-not $mr.HitchTags) { continue }
        $hitchTagged++
        foreach ($k in $hitchKeys) { if ($mr.HitchTags -match "(?:^|\s)$k=(\d+)") { $hitchSum[$k] += [int]$Matches[1] } }
        if ($mr.Hitch -ge 3) { $hitchMulti += "R$($mr.Round) $($mr.Match) $($mr.Stage) $($mr.Hitch)건 [$($mr.HitchTags)]" }
    }
    if ($hitchGames -gt 0) {
        $o.Add("- 500ms+ 끊김 원인 칸 (끊김 있는 $hitchGames 판 중 $hitchTagged 판, 한 끊김이 여러 칸에 들 수 있음): " +
               (($hitchKeys | ForEach-Object { "$_ $($hitchSum[$_])" }) -join ' · ') +
               " — gc=GC 수거 · snap=구간 정보 찍기 · sim=락스텝 처리 300ms+ · env=낮밤·침수·결빙·날씨 전환 · start/end=판 시작·끝 · 판별 상세는 판 폴더 ``moveanomaly_summary.txt`` 의 ``# HITCH`` 줄")
        if ($hitchMulti.Count -gt 0) { $o.Add("  - 3건+ 판: " + (($hitchMulti | Select-Object -First 5) -join ' · ')) }
    }
    $o.Add("- 로그 정리: $([math]::Round((S 'Freed') / 1024.0, 1)) GB 지움 (PASS 판의 타겟 추적·클라 중복 로그 · 이상 동작 없는 판의 호스트 이동 로그 — 요약은 판 폴더 ``moveanomaly_summary.txt``)")

    $o.Add(""); $o.Add("### 스테이지별 (판당)"); $o.Add("")
    $o.Add("| 스테이지 | 판 | D 맴돎 | 길 없음 | 못 감 | 제자리 | 순간이동 | 지그재그 | 막혀 정지 |"); $o.Add("|---|---|---|---|---|---|---|---|---|")
    foreach ($g in ($moveRows | Group-Object Stage | Sort-Object Name)) {
        $k = $g.Count; $rowsOfStage = $g.Group
        function A($p) { return '{0:0.0}' -f (($rowsOfStage | Measure-Object $p -Sum).Sum / [double]$k) }
        $o.Add("| $($g.Name)$(if ($k -lt 5) { ' (표본 적음)' }) | $k | $(A 'D') | $(A 'Unreach') | $(A 'NoProg') | $(A 'MStuck') | $(A 'Tele') | $(A 'Zig') | $(A 'NoPath') |")
    }

    # B(주머니 갇힘) 를 어떻게 거기 갔는지로 가른다 — stuckPocketDetail "box=1 coarse=2 | MoveToNearBuilding:1 Displaced:2"
    $src = @{}; $box = 0; $coarse = 0
    foreach ($m in $moveRows) {
        if (-not $m.Pocket) { continue }
        if ($m.Pocket -match 'box=(\d+) coarse=(\d+)') { $box += [int]$Matches[1]; $coarse += [int]$Matches[2] }
        foreach ($kv in ([regex]::Matches($m.Pocket, '([A-Za-z]+):(\d+)'))) {
            $key = $kv.Groups[1].Value; if (-not $src.ContainsKey($key)) { $src[$key] = 0 }; $src[$key] += [int]$kv.Groups[2].Value
        }
    }
    if ($box + $coarse -gt 0) {
        $o.Add(""); $o.Add("### 주머니 갇힘(B) 경로")
        $o.Add("- 작은 주머니(반경 16칸 안) $box · 큰 주머니(구역 단위) $coarse")
        $o.Add("- 마지막으로 그 칸에 온 경로: " + (($src.GetEnumerator() | Sort-Object Value -Descending | ForEach-Object { "$($_.Key) $($_.Value)" }) -join " · "))
        $o.Add("  - MoveToNearBuilding = 건설 완료 후 배출 · Displaced = 밀려남 · TileArrivalSimulator = 걸어 들어감(뒤에 막힘) · BuildingSpawn = 생산 스폰")
    }

    $worst = @($moveRows | Sort-Object { -($_.D * 5 + $_.NoProg + $_.MStuck) } | Select-Object -First 10 | Where-Object { $_.D + $_.NoProg + $_.MStuck -gt 0 })
    if ($worst.Count -gt 0) {
        $o.Add(""); $o.Add("### 많이 난 판 (상위 10 — 판 폴더에 호스트 이동 로그·player.log 가 남아 있으면 그걸로 추적)"); $o.Add("")
        $o.Add("| 라운드 | 판 | 시드 | 스테이지 | 구성 | D | 길 없음 | 못 감 | 제자리 | 순간이동 | 끼임 첫 사례 |"); $o.Add("|---|---|---|---|---|---|---|---|---|---|---|")
        foreach ($w in $worst) { $o.Add("| R$($w.Round) | $($w.Match) | $($w.Seed) | $($w.Stage) | $($w.Shape) | $($w.D) | $($w.Unreach) | $($w.NoProg) | $($w.MStuck) | $($w.Tele) | $($w.First) |") }
    }
    return $o
}

function Get-FocusReport {
    # [집중 맵 2026-11-21] 집중 판만 모은 별도 리포트(길찾기 관점) — report_focus_<맵>.md. 같은 밤 정식 맵 판(집중 판 제외)의 판당을 기준선으로 나란히 둔다.
    #   지표 값이 -1/빈칸(옛 빌드)인 판은 그 지표의 분모에서 뺀다. 지정 시드 반복 판은 양쪽 모두 뺀다.
    #   이동 이상 상세(주머니 B 경로 등)는 Get-MoveCheckReport 를 집중 판으로 걸러 그대로 쓴다(중복 구현 안 함).
    $o = New-Object System.Collections.Generic.List[string]
    $focus = @($testRows | Where-Object { -not $_.FirstSeed -and (Test-FocusRow $_.Row) })
    $base = @($testRows | Where-Object { -not $_.FirstSeed -and -not (Test-FocusRow $_.Row) })
    function Get-RowInt($row, [string]$k) { $v = "$($row.$k)"; $n = 0; if ($v -ne "" -and [int]::TryParse($v, [ref]$n) -and $n -ge 0) { return $n }; return -1 }
    function Get-FocusStat($set, [string]$k) {
        $n = 0; $s = 0; $hit = 0
        foreach ($x in $set) { $v = Get-RowInt $x.Row $k; if ($v -lt 0) { continue }; $n++; $s += $v; if ($v -gt 0) { $hit++ } }
        return [pscustomobject]@{ N = $n; Sum = $s; Hit = $hit; Per = $(if ($n -gt 0) { $s / [double]$n } else { $null }) }
    }
    function Get-AvgTick($set) {
        $t = @($set | ForEach-Object { Get-RowInt $_.Row "host_tick" } | Where-Object { $_ -gt 0 })
        if ($t.Count -eq 0) { return "—" }
        $avg = ($t | Measure-Object -Average).Average
        return ("{0:N0}틱 (≈{1:0}분 · {2}판)" -f $avg, ($avg / 1200.0), $t.Count)   # 20틱/초 (60분 상한 = 72000틱)
    }
    function Get-Cut([string]$s, [int]$len) { if ($s.Length -gt $len) { return $s.Substring(0, $len) + "…" }; return $s }
    $esc = { param($s) ("$s" -replace '\|', '\|') }

    $o.Add("# 집중 맵 리포트 — $FocusStage — $dateTag"); $o.Add("")
    $o.Add("- 본 리포트: [report.md](report.md) · 집중 맵 = 라운드마다 1판째부터 $([math]::Max(1, $FocusEvery))판마다 1판(지정 시드 판 제외) · 판정 판으로 센다(유효 판 포함) · 밸런싱 표본 제외")
    $o.Add("- 기준선 = 같은 밤 정식 맵 판(집중 판·지정 시드 반복 판 제외) $($base.Count)판")
    if ($focus.Count -eq 0) { $o.Add(""); $o.Add("- ⚪ 집중 판 0 — 집중 판이 돌기 전에 끝났거나, 판 실행기가 집중 맵을 모르는 옛 버전"); return $o }

    $vc = { param($v) @($focus | Where-Object { $_.Row.verdict -eq $v }).Count }
    $errN = @($focus | Where-Object { (Test-Anomaly $_.Row) -and $_.Row.verdict -ne "DESYNC" }).Count
    $o.Add(""); $o.Add("## 판 결과"); $o.Add("")
    $o.Add("- 집중 판 $($focus.Count) — PASS $(& $vc 'PASS') · DESYNC $(& $vc 'DESYNC') · ERROR $errN · RUNNER_MISMATCH $(& $vc 'RUNNER_MISMATCH') · ENGINE_CRASH $(& $vc 'ENGINE_CRASH')$(if ((& $vc 'DESYNC') + $errN -gt 0) { ' — 이상 판은 본 리포트 사건 표에도 있다' })")
    $o.Add("- 평균 판 길이(호스트 종료 틱): 집중 $(Get-AvgTick $focus) · 정식 $(Get-AvgTick $base)")

    # 지표 비교 — 집중 합계 · 판당 · 발생 판 비율 vs 정식 맵 판당
    $metrics = @(
        @("stuck_a", "끼임 A 막힌 칸 위"), @("stuck_b", "끼임 B 주머니 갇힘"), @("stuck_c", "끼임 C 장시간 제자리"), @("stuck_d", "끼임 D 좁은 범위 맴돎"),
        @("move_unreach", "길 없음 이동 (move_unreach)"), @("move_noprog", "진행 없음 (move_noprog)"),
        @("ma_stuck", "이동 이상 제자리 (ma_stuck)"), @("ma_teleport", "순간이동 (ma_teleport)"), @("ma_zigzag", "지그재그 (ma_zigzag)"),
        @("ma_nopath", "막혀 정지 (ma_nopath)"), @("ma_hitch", "500ms+ 끊김 (ma_hitch)"),
        @("build_unreachable", "건설 도달 실패 (build_unreachable)"), @("exceptions", "예외 (호스트+클라)"))
    $o.Add(""); $o.Add("## 길찾기 지표 — 집중 맵 vs 정식 맵"); $o.Add("")
    $o.Add("- A~D 는 판당 같은 유닛 한 번 · 진행 없음 = 길 없음 이동 중 한 칸도 못 움직임 · 끊김은 유닛이 아니라 프레임 문제(참고)")
    $o.Add(""); $o.Add("| 지표 | 집중 합계 | 집중 판당 | 발생 판 (비율) | 정식 판당 | 배율 |"); $o.Add("|---|---|---|---|---|---|")
    foreach ($m in $metrics) {
        $fs = Get-FocusStat $focus $m[0]; $bs = Get-FocusStat $base $m[0]
        $fp = if ($null -ne $fs.Per) { '{0:0.00}' -f $fs.Per } else { '—' }
        $bp = if ($null -ne $bs.Per) { '{0:0.00}' -f $bs.Per } else { '—' }
        $rate = if ($fs.N -gt 0) { "$($fs.Hit)/$($fs.N) ($('{0:0}' -f (100.0 * $fs.Hit / $fs.N))%)" } else { '—' }
        $ratio = if ($null -eq $fs.Per -or $null -eq $bs.Per) { '—' } elseif ($bs.Per -gt 0) { '×{0:0.0}' -f ($fs.Per / $bs.Per) } elseif ($fs.Per -gt 0) { '정식 0' } else { '—' }
        $o.Add("| $($m[1]) | $(if ($fs.N -gt 0) { $fs.Sum } else { '—' }) | $fp | $rate | $bp | $ratio |")
    }

    # 리팩토링 관측 중 이동 키(move.*) — "키:건수" 공백 구분 (SYW_RefacGuard.ObserveSummary)
    $keyAgg = {
        param($set)
        $h = @{}
        foreach ($x in $set) {
            foreach ($mm in [regex]::Matches("$($x.Row.refac_observed_keys)", '(move\.[^\s:]+):(\d+)')) {
                $k = $mm.Groups[1].Value
                if (-not $h.ContainsKey($k)) { $h[$k] = @{ Sum = 0; N = 0 } }
                $h[$k].Sum += [int]$mm.Groups[2].Value; $h[$k].N++
            }
        }
        return $h
    }
    $fk = & $keyAgg $focus; $bk = & $keyAgg $base
    $o.Add(""); $o.Add("## 리팩토링 관측 — 이동 키 (move.*)"); $o.Add("")
    if ($fk.Count + $bk.Count -eq 0) { $o.Add("- 집중·정식 모두 0건") }
    else {
        $o.Add("| 키 | 집중 건수 (판) | 정식 건수 (판) |"); $o.Add("|---|---|---|")
        foreach ($k in (@($fk.Keys) + @($bk.Keys) | Select-Object -Unique | Sort-Object)) {
            $fv = if ($fk.ContainsKey($k)) { "$($fk[$k].Sum) ($($fk[$k].N))" } else { "0" }
            $bv = if ($bk.ContainsKey($k)) { "$($bk[$k].Sum) ($($bk[$k].N))" } else { "0" }
            $o.Add("| ``$k`` | $fv | $bv |")
        }
    }

    # 맵 누적 (밤을 넘어 쌓이는 끼임 기록 중 이 맵)
    if (Test-Path $stuckHistory) {
        $hist = @(Import-Csv $stuckHistory -Encoding UTF8 | Where-Object { $_.stage -eq $FocusStage })
        if ($hist.Count -gt 0) {
            $ha = ($hist | Measure-Object stuck_a -Sum).Sum; $hb = ($hist | Measure-Object stuck_b -Sum).Sum; $hc = ($hist | Measure-Object stuck_c -Sum).Sum
            $o.Add(""); $o.Add("- 맵 누적(``StuckData\stuck_history.csv``, 첫 기록 $($hist[0].run)): $($hist.Count)판 · A $ha · B $hb · C $hc · 판당 $('{0:0.00}' -f (($ha + $hb + $hc) / [double]$hist.Count))")
        }
    }

    # 판 로그 보존 — 집중 판은 PASS 여도 큰 로그를 남긴다(판 실행기)
    $mb = 0.0
    foreach ($x in $focus) {
        $d = Join-Path $reportDir ("round{0}\test\{1}" -f $x.Round, $x.Row.match)
        if (Test-Path $d) { $mb += [double](Get-ChildItem $d -File -Recurse -ErrorAction SilentlyContinue | Measure-Object Length -Sum).Sum / 1MB }
    }
    $o.Add("- 판 로그: 집중 판은 PASS 여도 이동 이상·타겟 추적·player.log 를 지우지 않는다 — 집중 판 합계 $('{0:0.0}' -f ($mb / 1024)) GB (판당 ~$('{0:0}' -f ($mb / $focus.Count)) MB) · 폴더 = 아래 '로그' 열(이 리포트 기준 상대 경로)")

    # 상위 사례 — 끼임(A~D) + 이동 이상(제자리·순간이동·지그재그·막혀 정지) 합이 큰 판. 끊김(hitch)은 프레임 문제라 합에서 뺀다
    $scoreKeys = @("stuck_a", "stuck_b", "stuck_c", "stuck_d", "ma_stuck", "ma_teleport", "ma_zigzag", "ma_nopath")
    $ranked = @($focus | ForEach-Object {
        $sc = 0; foreach ($k in $scoreKeys) { $v = Get-RowInt $_.Row $k; if ($v -gt 0) { $sc += $v } }
        [pscustomobject]@{ X = $_; S = $sc } } | Where-Object { $_.S -gt 0 } | Sort-Object S -Descending | Select-Object -First 15)
    $o.Add(""); $o.Add("## 많이 난 판 (상위 $($ranked.Count) — 끼임 A~D + 제자리·순간이동·지그재그·막혀 정지 합)"); $o.Add("")
    if ($ranked.Count -eq 0) { $o.Add("- ✅ 집중 판 모두 0") }
    else {
        $o.Add("- 재현 = 같은 시드·같은 맵 1판 (야간 빌드 ``$Night\Build\Win64`` · 판 로그 전부 보존). 야간 실행이 끝난 뒤 돌린다 — 같은 데이터 폴더(DesyncLogs 등)를 쓴다")
        $o.Add(""); $o.Add("| 판 | 시드 | 판정 | 구성 | 합 | 끼임 A/B/C/D | 제자리/순간/지그/막힘 | 길없음(못감) | 사례 | 로그 | 재현 |"); $o.Add("|---|---|---|---|---|---|---|---|---|---|---|")
        $cv = { param($row, $k) $v = Get-RowInt $row $k; if ($v -lt 0) { '?' } else { "$v" } }
        foreach ($t in $ranked) {
            $x = $t.X; $w = $x.Row
            $parts = @()
            if ($w.stuck_first) { $parts += "첫 " + (Get-Cut "$($w.stuck_first)" 90) }
            if ($w.stuck_cases) {
                $cases = @("$($w.stuck_cases)" -split ';' | Where-Object { $_ })
                $topC = @($cases | Group-Object | Sort-Object Count -Descending | Select-Object -First 3 | ForEach-Object { if ($_.Count -gt 1) { "$($_.Name)×$($_.Count)" } else { $_.Name } })
                $parts += "사례 $($cases.Count)건: $($topC -join ' ')"
            }
            if ($w.pocket_detail -and "$($w.pocket_detail)" -notmatch '^\s*box=0 coarse=0\s*\|?\s*$') { $parts += "주머니 " + (Get-Cut "$($w.pocket_detail)" 70) }
            $rel = "round{0}\test\{1}" -f $x.Round, $w.match
            $mdirAbs = Join-Path $reportDir $rel
            $logNote = if (@(Get-ChildItem $mdirAbs -Filter "moveanomaly_p*_host_*.log" -ErrorAction SilentlyContinue).Count -gt 0) { "이동 로그" } elseif (Test-Path $mdirAbs) { "요약만" } else { "폴더 없음" }
            $repro = "powershell -ExecutionPolicy Bypass -File `"$runner`" -ProjectDir `"$Night`" -MaxMatches 1 -Seeds $($w.seed) -Stage $FocusStage -Difficulty `"$Difficulty`" -Minutes $Minutes -Speed $Speed -Net $Net -KeepAllLogs$(if ($EquipAB) { ' -EquipAB' })$(if (-not $NoPlayerMoves) { ' -PlayerMoves' })"
            $shapeTxt = ("{0} {1}" -f $w.shape, $w.difficulty).Trim()
            $o.Add("| R$($x.Round) $($w.match) | $($w.seed) | $($w.verdict) | $(& $esc $shapeTxt) | $($t.S) | $(& $cv $w 'stuck_a')/$(& $cv $w 'stuck_b')/$(& $cv $w 'stuck_c')/$(& $cv $w 'stuck_d') | $(& $cv $w 'ma_stuck')/$(& $cv $w 'ma_teleport')/$(& $cv $w 'ma_zigzag')/$(& $cv $w 'ma_nopath') | $(& $cv $w 'move_unreach')($(& $cv $w 'move_noprog')) | $(& $esc ($parts -join ' · ')) | ``$rel`` $logNote | ``$repro`` |")
        }
    }

    # 이동 이상 상세 — 기존 '유닛 이상 동작' 절을 집중 판으로 거른 것 (주머니 B 경로 · 스테이지별). $moveRows 를 이 함수 안에서 가려 넘긴다(동적 범위)
    $moveRows = @($moveRows | Where-Object { $_.Focus })
    $o.Add(""); $o.Add("## 이동 이상 상세 (본 리포트 '유닛 이상 동작' 절을 집중 판으로 거른 것)"); $o.Add("")
    foreach ($line in (Get-MoveCheckReport | Select-Object -Skip 3)) {
        if ($line -like "- 로그 정리:*") { continue }
        if ($line -like "### 많이 난 판*") { break }   # 위 '많이 난 판' 표와 겹친다
        $o.Add(($line -replace '^### ', '#### ' -replace '^## ', '### '))
    }
    return $o
}

function Get-Digests([string]$outDir) {
    return @(Get-ChildItem $outDir -Recurse -Filter "digest.md" -ErrorAction SilentlyContinue | ForEach-Object { $_.FullName })
}

function Invoke-Agent([int]$iter, [string[]]$digests, [string]$iterDir, [string]$seed) {
    $decision = Join-Path $iterDir "decision.json"
    $list = ($digests | ForEach-Object { "  - ``$_``" }) -join "`n"
    $prompt = Get-Content $promptTemplate -Raw -Encoding UTF8
    $prompt = $prompt.Replace("{{ITER}}", "$iter").Replace("{{MAX}}", $(if ($MaxIterations -gt 0) { "$MaxIterations" } else { "무제한(마감까지)" }))
    $prompt = $prompt.Replace("{{DEADLINE}}", $deadline.ToString("yyyy-MM-dd HH:mm")).Replace("{{SEED}}", "$seed")
    $prompt = $prompt.Replace("{{DIGESTS}}", $list).Replace("{{NOTES}}", $notes).Replace("{{DECISION}}", $decision)
    $promptFile = Join-Path $iterDir "prompt.md"
    Set-Content -Path $promptFile -Value $prompt -Encoding UTF8

    Say "[회차 $iter] Claude 실행 (상한 ${AgentTimeoutMin}분)"
    $job = Start-Job -ArgumentList $Night, $promptFile, $Model, (Join-Path $iterDir "agent.log") -ScriptBlock {
        param($dir, $pf, $model, $out)
        Set-Location $dir
        $utf8 = New-Object System.Text.UTF8Encoding $false
        $OutputEncoding = $utf8
        try { [Console]::OutputEncoding = $utf8 } catch {}
        $a = @("-p", "--permission-mode", "acceptEdits", "--allowedTools", "Read,Glob,Grep,Edit,Write")
        if ($model) { $a += @("--model", $model) }
        Get-Content $pf -Raw -Encoding UTF8 | & claude @a 2>&1 | Out-File -FilePath $out -Encoding UTF8
    }
    if (-not (Wait-Job $job -Timeout ($AgentTimeoutMin * 60))) {
        Say "[회차 $iter] ⚠️ Claude 시간 초과 — 중단"
        Stop-Job $job
    }
    Remove-Job $job -Force

    if (-not (Test-Path $decision)) { return $null }
    try { return (Get-Content $decision -Raw -Encoding UTF8 | ConvertFrom-Json) } catch { return $null }
}

function Save-Patch([string]$base, [string]$path) {
    Push-Location $Night
    try {
        git add -A Assets/Scripts | Out-Null
        git diff --cached --no-prefix $base --output="$path" -- Assets/Scripts
    } finally { Pop-Location }
}

function Test-NoDiagLeft {
    $hits = Get-ChildItem (Join-Path $Night "Assets\Scripts") -Recurse -Filter *.cs |
        Select-String -Pattern "\[NIGHT-DIAG\]" -SimpleMatch:$false -List
    return (@($hits).Count -eq 0)
}

# ── 본 흐름 ────────────────────────────────────────────────────────────────
# 라운드 = 테스트(마감까지, 첫 이상에서 멈춤) → 이상이면 사건 조사(회차 상한) → 다음 라운드.
#   FIXED          → 수정을 사본에 남긴 채 기준점을 새로 잡고 이어 간다 (이후 판이 수정 검증도 겸한다)
#   그 밖(미해결)  → 사본을 기준점으로 되돌리고 재빌드한 뒤 새 시드로 이어 간다
$status = "OK"              # 파이프라인 자체 상태 — 사건 결과는 $incidents 에 따로 쌓는다
$incidents = New-Object System.Collections.Generic.List[object]
$pureBuild = $true          # 사본이 동기화 시점 코드 그대로인가 — 아니면 밸런싱 표본 폴더에 _fix 표시
$totalMatches = 0; $totalPass = 0

function Reset-ToBaseline([string]$base) {
    # 진단 코드·실패한 수정을 버린다. 추적 대상이 Assets/Scripts 뿐이라 그 밖은 건드리지 않는다.
    Push-Location $Night
    try {
        git checkout -q $base -- Assets/Scripts | Out-Null
        git clean -fdq -- Assets/Scripts | Out-Null
    } finally { Pop-Location }
}

function Wait-Retry([string]$why) {
    # 연속 실패 때 바로 다시 돌면 몇 초 만에 같은 실패를 수백 번 찍는다 → 잠깐 쉬고 다시. 마감은 넘기지 않는다.
    $min = [math]::Min($RetryWaitMin, [math]::Max(0, ($deadline - (Get-Date)).TotalMinutes - 1))
    Say "⏳ $why — ${min}분 뒤 재시도"
    if ($min -gt 0) { Start-Sleep -Seconds ([int]($min * 60)) }
}

function Initialize-NightCopy([string]$tag) {
    # 동기화 → 기준점 → 빌드. 실패해도 멈추지 않는다 — 낮에 원본이 고쳐질 수 있으니 재시도마다 다시 동기화한다.
    for ($try = 1; ; $try++) {
        if ((Get-Date).AddMinutes(30) -gt $deadline) { return $null }
        try {
            if (-not $SkipSync) {
                $script:syncedRev = Get-SourceRev
                # [S0-4 G17] 동기화 직전 원본 상태 = 이 빌드에 들어간 것. 리포트 머리에 쓰고 미커밋 diff 원문은 source_diff.patch 로 남긴다
                try { $script:syncState = Get-SourceState (Join-Path $reportDir "source_diff.patch"); $script:syncCount++ } catch { Say "⚠️ 원본 상태 기록 실패: $_" }
                Sync-NightCopy; $script:syncedAt = Get-Date -Format "MM-dd HH:mm"
                Add-CarriedPatches
            }
            $b = Set-GitBaseline
            Say "기준점 $b"
            if ($SkipBuild -and $try -eq 1) { return $b }
            if (Invoke-NightBuild (Join-Path $reportDir ("build_{0}_{1}.log" -f $tag, $try))) { return $b }
            $script:buildFailures++
            $timeline.Add("| 준비 | 빌드 | $tag 시도 $try | ❌ 빌드 실패 (build_${tag}_$try.log) |")
        } catch {
            Say "❌ 준비 실패: $_"
            $timeline.Add("| 준비 | 동기화/빌드 | $tag 시도 $try | ❌ $_ |")
        }
        Wait-Retry "작업 사본 준비 실패"
    }
}

function Invoke-IncidentIterations($incident, [string]$label, [string]$workDir, [string[]]$digests) {
    # 사건 하나를 회차 상한까지 진단·수정한다 — 회차 = Claude → 재빌드 → (진단) 같은 시드 재실행 / (수정) 같은 시드 + 새 시드 검증.
    #   $incident.Status · Patch 를 채운다(시작 값 UNRESOLVED). 사본 복원·기준점 갱신은 부르는 쪽이 한다.
    #   기본 흐름(이상 판에서 멈춘 라운드)과 판정 모드의 '판정 후 진단' 단계가 같이 쓴다. $label = 타임라인·로그 머리 (R3 · J1 …)
    $seed = $incident.Seed
    $notes = $incident.Notes          # Invoke-Agent 가 프롬프트 {{NOTES}} 로 읽는다
    $roundFix = Join-Path $workDir "fix.patch"
    for ($iter = 1; $MaxIterations -le 0 -or $iter -le $MaxIterations; $iter++) {
        if ((Get-Date).AddMinutes($DiagMinMin) -gt $deadline) { Say "마감이 가까워 회차를 시작하지 않는다"; $incident.Status = "UNRESOLVED_TIME"; break }

        $iterDir = Join-Path $workDir ("iter{0}" -f $iter)
        New-Item -ItemType Directory -Force $iterDir | Out-Null
        $dec = Invoke-Agent $iter $digests $iterDir $seed
        Save-Patch $base (Join-Path $iterDir "changes.patch")

        if ($null -eq $dec) { Say "[$label 회차 $iter] decision.json 없음 — 중단"; $timeline.Add("| $label-$iter | (결정 없음) | — | agent.log 확인 |"); break }
        Say "[$label 회차 $iter] $($dec.action): $($dec.summary)"

        if ($dec.action -eq "give_up") { $timeline.Add("| $label-$iter | 포기 | $($dec.summary) | — |"); $incident.Status = "GAVE_UP"; break }

        if ($dec.action -eq "verify_fix" -and -not (Test-NoDiagLeft)) {
            $p = Join-Path $iterDir "reject.md"
            "# 검증 거부`n[NIGHT-DIAG] 진단 코드가 남아 있다. 전부 제거한 뒤 verify_fix 를 다시 고를 것." | Set-Content $p -Encoding UTF8
            $digests = @($p); $timeline.Add("| $label-$iter | 수정 검증 | $($dec.summary) | 거부: 진단 코드 남음 |"); continue
        }

        $buildLog = Join-Path $iterDir "build.log"
        if (-not (Invoke-NightBuild $buildLog)) {
            $p = Join-Path $iterDir "build_digest.md"; Write-BuildDigest $buildLog $p
            $digests = @($p); $timeline.Add("| $label-$iter | $($dec.action) | $($dec.summary) | 빌드 실패 |"); continue
        }

        if ($dec.action -eq "verify_fix") {
            $vdir = Join-Path $iterDir "verify"
            $need = 1 + $VerifyMatches
            [void](Invoke-Tests $vdir $need "$seed" $true ([datetime]::MinValue) "$($incident.RunStage)")
            $vrows = Read-Summary $vdir
            $vpass = @($vrows | Where-Object { $_.verdict -eq "PASS" }).Count
            $timeline.Add("| $label-$iter | 수정 검증 | $($dec.summary) | $vpass/$need 통과 |")
            if ($vpass -ge $need) {
                Copy-Item (Join-Path $iterDir "changes.patch") $roundFix -Force
                $incident.Status = "FIXED"; $incident.Patch = $roundFix; Say "[$label] 수정 검증 통과 → $roundFix"; break
            }
            $digests = Get-Digests $vdir
            if ($digests.Count -eq 0) {
                $p = Join-Path $iterDir "verify_incomplete.md"
                # 실행기 오탐·알려진 엔진 크래시 판은 통과로 세지 않고 digest 도 없다 → 여기로 온다
                $vec = @($vrows | Where-Object { $_.verdict -eq "ENGINE_CRASH" }).Count; $vrm = @($vrows | Where-Object { $_.verdict -eq "RUNNER_MISMATCH" }).Count
                $vran = @($vrows).Count
                # 원인별 문구 — 판이 모자라면 마감, 다 돌았으면 통과로 안 세는 판(실행기 오탐·알려진 크래시) 때문
                $vwhy = if ($vran -lt $need) { "마감 때문에 $need 판 중 ${vran}판만 돌았다 (통과 $vpass$(if ($vrm -gt 0) { " · 실행기 오탐 $vrm" })$(if ($vec -gt 0) { " · 알려진 엔진 크래시 $vec" }))." }
                        else { "$need 판을 다 돌았지만 실행기 오탐 $vrm · 알려진 크래시 $vec 판이 있어 통과 수 부족 (통과 $vpass/$need)." }
                "# 검증 미완`n$vwhy" | Set-Content $p -Encoding UTF8
                Copy-Item (Join-Path $iterDir "changes.patch") $roundFix -Force
                $incident.Status = "FIX_UNVERIFIED"; $incident.Patch = $roundFix; break
            }
            continue
        }

        # diagnose — 같은 시드 재실행
        $n = [math]::Min(3, [math]::Max(1, [int]$dec.reruns))
        $ddir = Join-Path $iterDir "rerun"
        [void](Invoke-Tests $ddir $n ((@($seed) * $n) -join ",") $false ([datetime]::MinValue) "$($incident.RunStage)")
        $drows = Read-Summary $ddir
        $dbad = @($drows | Where-Object { Test-Anomaly $_ }).Count
        $timeline.Add("| $label-$iter | 진단 | $($dec.summary) | 재실행 $(@($drows).Count)판 중 재현 $dbad |")
        $digests = Get-Digests $ddir
        if ($digests.Count -eq 0) {
            $p = Join-Path $iterDir "repro_none.md"
            "# 재현 안 됨`n진단 로그를 넣은 빌드로 같은 시드 $seed 를 $(@($drows).Count)회 돌렸는데 이상이 없었다.`n각 판 Player.log 의 [NIGHT-DIAG] 줄은 $ddir 아래에 있다 (정상 판 비교용)." |
                Set-Content $p -Encoding UTF8
            $digests = @($p)
        }
    }
}

function Invoke-PostJudgeDiagnosis($pending) {
    # [S0-4 A안] 판정 기준 시각 뒤 남은 시간 — 판정 사건(JUDGE_FAIL)을 이른 것부터 위 무인 진단·수정 흐름으로 본다.
    #   결과는 $postDiag 에만 쌓는다(리포트 '판정 후 진단' 절). 판정 결과($incidents · 유효 판)는 바꾸지 않고,
    #   이 단계의 수정 빌드로 판정 테스트를 다시 돌리지 않는다. 사건마다 사본을 판정 빌드 기준점($base)으로 되돌린다
    #   → 사건은 각각 판정 빌드 위에서 진단되고, fix.patch 도 판정 빌드 대비 차이다.
    $k = 0
    foreach ($src in $pending) {
        if ((Get-Date).AddMinutes($DiagMinMin) -gt $deadline) { Say "판정 후 진단 — 마감이 가까워 남은 사건은 보지 않는다"; break }
        $k++
        $label = "J$k"
        $dDir = Join-Path $reportDir ("postjudge\d{0}" -f $k)
        New-Item -ItemType Directory -Force $dDir | Out-Null
        $d = [pscustomobject]@{ Label = $label; Round = $src.Round; Match = $src.Match; Verdict = $src.Verdict; Seed = $src.Seed
            Status = "UNRESOLVED"; Patch = $null; Notes = (Join-Path $dDir "notes.md"); Dir = $dDir; RunStage = $src.RunStage }
        $postDiag.Add($d)
        $digests = @(Get-Digests (Join-Path $reportDir ("round{0}\test\{1}" -f $src.Round, $src.Match)))
        if ($digests.Count -eq 0) {
            Say "[$label] 판정 후 진단 — R$($src.Round) $($src.Match) digest 없음 → 건너뜀"
            $d.Status = "NO_DIGEST"; $timeline.Add("| $label | 판정 후 진단 | R$($src.Round) $($src.Match) $($src.Verdict) | digest 없음 — 건너뜀 |"); continue
        }
        # 앞 사건 기록을 넘긴다 — 같은 원인이 다른 시드로 나온 것일 수 있다
        foreach ($prev in $postDiag) { if ($prev -ne $d -and (Test-Path $prev.Notes)) { $digests += $prev.Notes } }
        Say "[$label] 판정 후 진단 시작: R$($src.Round) $($src.Match) $($src.Verdict) seed=$($src.Seed)"
        $timeline.Add("| $label | 판정 후 진단 | R$($src.Round) $($src.Match) $($src.Verdict) seed=$($src.Seed) | — |")
        try { Invoke-IncidentIterations $d $label $dDir $digests }
        catch { Say "❌ [$label] $_"; $timeline.Add("| $label | 오류 | $_ | 다음 사건으로 |") }
        try { Reset-ToBaseline $base } catch { Say "⚠️ 기준점 복원 실패: $_" }
        if ($d.Status -eq "UNRESOLVED_TIME") { break }
    }
}

$buildFailures = 0
$postDiag = New-Object System.Collections.Generic.List[object]       # [S0-4 A안] 판정 후 진단 사건 (판정 사건과 별개 — 리포트 '판정 후 진단' 절)
$syncState = $null; $syncCount = 0                                  # [S0-4 G17] 마지막 동기화 시점의 원본 상태 · 동기화 횟수
$testRows = New-Object System.Collections.Generic.List[object]       # [S0-4] 테스트 단계 판 전부 (유효 판 · 실행기 오탐 · 크래시 서명 집계)
$buildUnreach = New-Object System.Collections.Generic.List[object]   # [H3-STUCKBUILDER] 건설 도달 실패가 난 판
$refacRows = New-Object System.Collections.Generic.List[object]      # [H3-REFAC] 리팩토링 불일치 · 관측 · 예외가 난 판
$refacMatches = 0                                                    # [H3-REFAC] 가드 값이 있는 판 수(= 새 빌드로 돈 판) — 노출 확인용
$refacCheck = @{}                                                    # [H3-REFAC 졸업 규칙] 키 → 비교가 일어난 판 수 · 비교 횟수 · 맵 집합
$stuckRows = New-Object System.Collections.Generic.List[object]      # [H3-STUCKUNIT] 이번 실행의 판별 끼임 (값 있는 판 전부)
$moveRows = New-Object System.Collections.Generic.List[object]       # [야간 이동 점검 2026-10-30] 판별 이동 이상 지표
$pathRows = New-Object System.Collections.Generic.List[object]       # [H3-PATHAUDIT 2026-11-25] 판별 길찾기 부하 (PASS · 값 있는 판)
try {
    Say "연결 방식: $(if ($Net -eq 'server') { '로컬 데디 서버' } else { 'P2P' })"
    if ($Judge) { Say "시작 — 마감 $deadline · ⚖️ 판정 모드 (무인 진단·수정 없음 · 이상 판 = FAIL 기록 · 유효 판 하한 $MinValidMatches) · 판정 기준 시각 $(if ($judgeDecided) { '없음(마감까지 판정)' } else { $judgeUntilAt.ToString('MM-dd HH:mm') + ' 뒤 사건이 있으면 진단 단계' })" }
    else { Say "시작 — 마감 $deadline · 사건당 회차 상한 $(if ($MaxIterations -gt 0) { $MaxIterations } else { '무제한' }) · 무슨 일이 있어도 마감까지 계속" }
    if ($FocusStage) { Say "집중 맵: $FocusStage — 라운드마다 1판째부터 $([math]::Max(1, $FocusEvery))판마다 1판 · 판정 판으로 셈 · 밸런싱 표본 제외 · 별도 리포트 report_focus_*.md" }
    Say "이동 섞기(H3-NIGHTMOVE): $(if ($NoPlayerMoves) { '끔' } else { '켬 — AI 이동 일부를 플레이어 이동 경로로' }) · 누적 밸런싱: $(if ($Balance -and $NoPlayerMoves) { '켬' } else { '중단' })"
    $base = Initialize-NightCopy "0"
    if (-not $base) { $status = "BUILD_FAILED"; throw "마감까지 빌드되는 상태를 만들지 못했다" }
    $pureBuild = ($carried.Count -eq 0)
    $failStreak = 0

    for ($round = 1; ; $round++) {
        if ((Get-Date).AddMinutes(30) -gt $deadline) { Say "마감이 가까워 라운드 $round 를 시작하지 않는다"; break }
        # [S0-4 A안] 판정 기준 시각 — 판 실행기가 그 시각 전에 새 판을 시작하지 않게 된 시점에 한 번 판단한다.
        #   판정 사건이 있고 마감까지 진단 1회차 시간이 남으면 판정 테스트를 멈추고 진단 단계 → 끝나면 실행 종료(판정 테스트 재개 없음).
        #   사건이 없거나 시간이 모자라면 마감까지 판정 테스트를 이어 간다.
        if (-not $judgeDecided -and (Get-Date).AddMinutes($runnerMinRemain) -gt $judgeUntilAt) {
            $judgeDecided = $true
            $judgeDiagAt = Get-Date
            $pending =@($incidents | Where-Object { $_.Status -eq "JUDGE_FAIL" })
            $remainMin = [int][math]::Floor(($deadline - (Get-Date)).TotalMinutes)
            $goDiag = ($pending.Count -gt 0 -and $remainMin -ge $DiagMinMin)
            $judgeDiagNote = if ($pending.Count -eq 0) { "판정 사건 0 → 마감까지 판정 테스트 계속" }
                             elseif (-not $goDiag) { "판정 사건 $($pending.Count)건 · 마감까지 ${remainMin}분 < 진단 1회차 최소 ${DiagMinMin}분 → 진단 생략, 판정 테스트 계속" }
                             else { "판정 사건 $($pending.Count)건 → 판정 테스트를 멈추고 진단 단계 (마감까지 ${remainMin}분)" }
            Say "판정 기준 시각 $($judgeUntilAt.ToString('MM-dd HH:mm')) — $judgeDiagNote"
            $timeline.Add("| 판정 기준 시각 | $($judgeUntilAt.ToString('MM-dd HH:mm')) | $judgeDiagNote | — |")
            if ($goDiag) {
                try { Invoke-PostJudgeDiagnosis $pending }
                catch { Say "❌ 판정 후 진단: $_"; $timeline.Add("| 판정 후 진단 | 오류 | $_ | 중단 |") }
                break
            }
        }
        if ($failStreak -gt 0) { Wait-Retry "직전 라운드 실패 (연속 $failStreak 회)" }
        try {
        $roundDir = Join-Path $reportDir ("round{0}" -f $round)
        $testDir = Join-Path $roundDir "test"
        New-Item -ItemType Directory -Force $roundDir | Out-Null
        Say "── 라운드 $round 테스트 ($(if ($pureBuild) { '기준 빌드' } else { '수정 반영 빌드' }))"

        # 1) 마감까지 테스트 — 이상이 나면 멈춘다. 시드는 매번 무작위(스테이지·팀 구성도 시드로 갈린다)
        #    판정 모드는 이상 판에서 멈추지 않는다 — 사건은 기록만 하고 마감까지 같은 빌드로 판을 쌓는다
        #    (A안: 판정 기준 시각 판단 전에는 그 시각까지만 — 판단은 루프 머리에서)
        $testUntil = if ($judgeDecided) { $deadline } else { $judgeUntilAt }
        $code = Invoke-Tests $testDir 1000 $(if ($round -eq 1) { $FirstSeeds } else { "" }) (-not $Judge) $testUntil
        $rows = Read-Summary $testDir
        $passCount = @($rows | Where-Object { $_.verdict -eq "PASS" }).Count
        $totalMatches += @($rows).Count; $totalPass += $passCount
        foreach ($tr in $rows) { $testRows.Add([pscustomobject]@{ Round = $round; Row = $tr; FirstSeed = (Test-FirstSeedRow $tr $round) }) }
        $benignNote = ""
        $rmN = @($rows | Where-Object { $_.verdict -eq "RUNNER_MISMATCH" }).Count; $ecN = @($rows | Where-Object { $_.verdict -eq "ENGINE_CRASH" }).Count
        if ($rmN + $ecN -gt 0) { $benignNote = " · 실행기 오탐 $rmN · 엔진 크래시(알려짐) $ecN" }
        $timeline.Add("| R$round | 테스트 | $(@($rows).Count)판 중 PASS $passCount$benignNote | — |")
        foreach ($br in $rows) {
            if ($br.build_unreachable -and [int]$br.build_unreachable -gt 0) {
                $buildUnreach.Add([pscustomobject]@{ Round = $round; Match = $br.match; Seed = $br.seed; Stage = $br.stage; Count = [int]$br.build_unreachable; First = $br.build_unreachable_first })
            }
        }
        foreach ($rr in $rows) {
            # [H3-REFAC] 값 없는 옛 빌드 판(-1/빈칸)은 건너뛴다
            if ($null -eq $rr.refac_mismatch -or $rr.refac_mismatch -eq "" -or [int]$rr.refac_mismatch -lt 0) { continue }
            $refacMatches++
            foreach ($cm in [regex]::Matches("$($rr.refac_check_keys)", '([^\s:]+):(\d+)')) {
                $k = $cm.Groups[1].Value; $n = [int]$cm.Groups[2].Value
                if ($n -le 0) { continue }
                if (-not $refacCheck.ContainsKey($k)) { $refacCheck[$k] = [pscustomobject]@{ Matches = 0; Checks = 0; Stages = New-Object System.Collections.Generic.HashSet[string] } }
                $e = $refacCheck[$k]; $e.Matches++; $e.Checks += $n; [void]$e.Stages.Add("$($rr.stage)")
            }
            if ([int]$rr.refac_mismatch -gt 0 -or [int]$rr.refac_observed -gt 0 -or [int]$rr.exceptions -gt 0) {
                $refacRows.Add([pscustomobject]@{ Round = $round; Match = $rr.match; Seed = $rr.seed; Stage = $rr.stage
                    Mis = [int]$rr.refac_mismatch; MisKeys = $rr.refac_mismatch_keys; MisFirst = $rr.refac_mismatch_first
                    Obs = [int]$rr.refac_observed; ObsKeys = $rr.refac_observed_keys; Exc = [int]$rr.exceptions; Err = [int]$rr.errors; ExcFirst = $rr.exception_first })
            }
        }
        Add-StuckHistory $rows $round
        Add-PathLoadHistory $rows $round
        foreach ($mr in $rows) {
            # [야간 이동 점검 2026-10-30] 값 있는 판만 (옛 빌드 -1 · 지정 시드 반복 판 제외)
            if ($null -eq $mr.stuck_d -or $mr.stuck_d -eq "" -or [int]$mr.stuck_d -lt 0) { continue }
            if ($round -eq 1 -and $FirstSeeds -and (",$FirstSeeds," -like "*,$($mr.seed),*")) { continue }
            $moveRows.Add([pscustomobject]@{ Round = $round; Match = $mr.match; Seed = $mr.seed; Stage = $mr.stage; Focus = (Test-FocusRow $mr); Shape = (("{0} {1}" -f $mr.shape, $mr.difficulty).Trim())
                D = [int]$mr.stuck_d; Unreach = [int]$mr.move_unreach; NoProg = [int]$mr.move_noprog
                MStuck = [int]$mr.ma_stuck; Tele = [int]$mr.ma_teleport; Zig = [int]$mr.ma_zigzag; NoPath = [int]$mr.ma_nopath
                Hitch = [int]$mr.ma_hitch; HitchTags = $mr.ma_hitch_tags; Pocket = $mr.pocket_detail; Freed = [int]$mr.freed_mb; First = $mr.stuck_first })
        }
        if ($code -eq 2) { throw "테스트 실행 불가 ($testDir\run.log)" }

        # 밸런싱 — 테스트 단계 PASS 판은 전부 쌓는다 (진단 재실행·검증 판은 같은 시드 반복이라 제외).
        # desync 수정이 반영된 빌드 판은 폴더 이름에 _fix 를 붙여 나중에 걸러낼 수 있게 한다.
        # 맵 지정 실행(주간 개발 맵 등)은 정식 맵 누적 표본에 섞지 않는다 (2026-11-20) · 집중 맵 판은 Save-BalanceLogs 가 뺀다 (2026-11-21)
        # [H3-NIGHTMOVE 2026-11-26] 밸런싱은 -Balance 일 때만 (기본 중단 — 이동 섞기 테스트 안정화 전). 섞기 판은 -Balance 여도 쌓지 않는다.
        if ($Balance -and $NoPlayerMoves -and $passCount -gt 0 -and $Stage -eq "random") { Save-BalanceLogs $testDir ("round{0}{1}" -f $round, $(if ($pureBuild) { "" } else { "_fix" })); Invoke-BalanceReport }

        if ($Judge) {
            # [S0-4 판정 모드] 이상 판은 전부 사건으로 기록만 한다 — Claude 회차·복원·재빌드·재동기화 없음 (FIXED 개념이 생기지 않는다)
            $judgeBad = @($rows | Where-Object { Test-Anomaly $_ })
            foreach ($jb in $judgeBad) {
                $incidents.Add([pscustomobject]@{ Round = $round; Match = $jb.match; Verdict = $jb.verdict; Seed = $jb.seed; Status = "JUDGE_FAIL"; Patch = $null
                    Notes = (Join-Path $roundDir "notes.md"); Detail = $jb.detail; RunStage = (Get-RunStage $jb) })
                Say "[R$round] 판정 모드 — 이상 판 기록: $($jb.match) $($jb.verdict) seed=$($jb.seed) (진단 안 함)"
            }
            if ($code -eq 1 -and $judgeBad.Count -eq 0) { $timeline.Add("| R$round | 실행기 이상 | 이상 판 기록 없이 exit 1 | 판정 모드 — 계속 |") }
            $failStreak = 0; continue
        }

        if ($code -ne 1) { $failStreak = 0; continue }   # 이상 없이 끝남 → 마감이면 루프 머리에서 빠진다

        # 2) 사건 조사
        $bad = @($rows | Where-Object { Test-Anomaly $_ })[-1]
        if (-not $bad -or -not $bad.seed) {
            # 실행기가 판 결과를 쓰기 전에 끝났다 (10-24 실측: m14 호스트·클라 모두 정상 종료, 요약 행 없음) → 진단할 사건이 없다
            Say "[R$round] ⚠️ 판 실행기가 이상 판 기록 없이 종료(exit 1) — 진단 생략, 새 시드로 계속 ($testDir\run.log)"
            $timeline.Add("| R$round | 실행기 이상 | 이상 판 기록 없음 | 진단 생략 |")
            $failStreak = 0; continue
        }
        $seed = $bad.seed
        $notes = Join-Path $roundDir "notes.md"
        $incident = [pscustomobject]@{ Round = $round; Match = $bad.match; Verdict = $bad.verdict; Seed = $seed; Status = "UNRESOLVED"; Patch = $null; Notes = $notes; RunStage = (Get-RunStage $bad) }
        $incidents.Add($incident)
        Say "[R$round] 이상 발생: $($bad.match) $($bad.verdict) seed=$seed 난이도=$($bad.difficulty) — 진단 시작"
        $digests = @(Get-Digests (Join-Path $testDir $bad.match))
        # 앞 사건 기록을 넘긴다 — 같은 원인이 새 시드로 다시 나온 것일 수 있다
        foreach ($prev in $incidents) { if ($prev.Round -ne $round -and (Test-Path $prev.Notes)) { $digests += $prev.Notes } }
        Invoke-IncidentIterations $incident "R$round" $roundDir $digests

        # 3) 다음 라운드 준비 — 환경(시드)만 바꿔 이어 간다
        if ($incident.Status -eq "UNRESOLVED_TIME") { break }
        if ($incident.Status -eq "FIXED") {
            # 검증 빌드가 곧 수정 반영 빌드다 → 재빌드 없이 기준점만 새로 잡는다 (다음 패치는 이 위의 차이만 담는다)
            $base = Set-GitBaseline; $pureBuild = $false
            Say "[R$round] 수정 유지, 새 기준점 $base — 새 시드로 이어 간다"
        } else {
            if ($incident.Status -eq "UNRESOLVED") { Say "[R$round] 미해결로 기록 (회차 상한 또는 결정 없음 — agent.log 확인)" }
            Reset-ToBaseline $base
            if (-not (Invoke-NightBuild (Join-Path $roundDir "build_reset.log"))) { throw "기준점 복원 후 재빌드 실패 ($roundDir\build_reset.log)" }
            Say "[R$round] 사본을 기준점으로 복원·재빌드 — 새 시드로 이어 간다"
        }
        if ($incident.Status -eq "FIXED") { $carried.Add($incident.Patch) }

        # 4) 사건 처리 중 원본이 바뀌었으면(밤사이 커밋 등) 다시 동기화한다 — 검증된 수정은 그 위에 다시 얹는다.
        #    감지 기준 = svnversion. 커밋·업데이트는 잡히고, 이미 M 인 파일을 더 고친 것만으로는 안 잡힌다.
        if (-not $NoResync -and -not $SkipSync) {
            $nowRev = Get-SourceRev
            if ($nowRev -ne $script:syncedRev) {
                Say "[R$round] 원본 변경 감지 ($($script:syncedRev) → $nowRev) — 재동기화·재빌드"
                $timeline.Add("| R$round | 재동기화 | $($script:syncedRev) → $nowRev | 검증된 수정 $($carried.Count)건 다시 얹음 |")
                $nb = Initialize-NightCopy "r$round"
                if (-not $nb) { break }
                $base = $nb; $pureBuild = ($carried.Count -eq 0)
            }
        }
        $failStreak = 0
        }
        catch {
            # 라운드 하나가 무엇으로 깨지든 기록하고 복구한 뒤 다음 라운드로 간다
            $failStreak++
            Say "❌ [R$round] $_ — 복구 후 계속"
            $timeline.Add("| R$round | 오류 | $_ | 복구 후 계속 |")
            try { Reset-ToBaseline $base } catch { Say "⚠️ 기준점 복원 실패: $_" }
            if ((Get-Date).AddMinutes(30) -gt $deadline) { break }
            # 복원한 코드로 빌드가 안 되면(테스트 실행 불가·빌드 깨짐 모두) 처음부터 다시 준비한다
            if (-not (Invoke-NightBuild (Join-Path $reportDir ("build_recover_r{0}.log" -f $round)))) {
                $nb = Initialize-NightCopy "r$round"
                if (-not $nb) { break }
                $base = $nb; $pureBuild = ($carried.Count -eq 0)
                # 판정 모드: 원본을 다시 받아 빌드했다 → 이 뒤 판은 다른 빌드일 수 있다 (실패면 위 break 로 판이 더 돌지 않는다)
                if ($Judge -and -not $SkipSync) { $judgeResynced = $true; $timeline.Add("| R$round | 재동기화 | 판정 중 복구 | ⚠️ 한 빌드 판정 아님 |") }
            }
        }
    }
}
catch {
    Say "❌ $_"
}
finally {
    # ── 아침 리포트 (스크립트가 쓴다 — 토큰 0) ──────────────────────────
    $incText = @{
        "FIXED" = "🔧 원인 확정 + 수정 검증 통과"; "FIX_UNVERIFIED" = "⚠️ 수정했으나 마감으로 검증 미완";
        "UNRESOLVED" = "🔴 회차 소진, 미해결 → 복원 후 계속"; "UNRESOLVED_TIME" = "🔴 마감으로 중단, 미해결";
        "GAVE_UP" = "🔴 Claude 가 중단 판단 → 복원 후 계속"; "JUDGE_FAIL" = "❌ FAIL (판정 모드 — 진단 안 함)";
        "NO_DIGEST" = "⚪ digest 없음 — 진단 안 함"
    }
    # [S0-4] 유효 판 = 테스트 단계 PASS 중 지정 시드 반복 판 제외 (진단 재실행·검증 판은 애초에 $testRows 밖)
    $validPass = @($testRows | Where-Object { $_.Row.verdict -eq "PASS" -and -not $_.FirstSeed }).Count
    $rmRows = @($testRows | Where-Object { $_.Row.verdict -eq "RUNNER_MISMATCH" })
    $ecRows = @($testRows | Where-Object { $_.Row.verdict -eq "ENGINE_CRASH" })
    $failRows = @($testRows | Where-Object { Test-Anomaly $_.Row })
    $invalidNight = ($validPass -lt $MinValidMatches)
    # 무효한 밤(상태 INVALID_NIGHT · 머리 경보)은 판정 모드에서만 — 기본 모드는 결과 줄을 그대로 두고 경고 줄만 단다
    if ($Judge -and $invalidNight -and $status -eq "OK") { $status = "INVALID_NIGHT" }
    # [집중 맵] 집중 판 수 · 별도 리포트(본 리포트보다 먼저 써서 링크가 살아 있게). 실패해도 본 리포트는 쓴다
    $focusAll = 0; $focusValid = 0; $focusName = ""
    if ($FocusStage) {
        try {
            $focusAll = @($testRows | Where-Object { -not $_.FirstSeed -and (Test-FocusRow $_.Row) }).Count
            $focusValid = @($testRows | Where-Object { $_.Row.verdict -eq "PASS" -and -not $_.FirstSeed -and (Test-FocusRow $_.Row) }).Count
            $focusName = "report_focus_$($FocusStage -replace '[^\w.-]', '_').md"
            (Get-FocusReport) | Set-Content -Path (Join-Path $reportDir $focusName) -Encoding UTF8
            Say "집중 맵 리포트: $(Join-Path $reportDir $focusName)"
        } catch { Say "⚠️ 집중 맵 리포트 생성 실패: $_"; $focusName = "" }
    }
    $incidentText = if ($Judge) {
        if ($failRows.Count -eq 0) { "✅ 판정 PASS — 이상 판 0" }
        else { "❌ 판정 FAIL — 이상 판 $($failRows.Count) (DESYNC $(@($failRows | Where-Object { $_.Row.verdict -eq 'DESYNC' }).Count) · ERROR $(@($failRows | Where-Object { $_.Row.verdict -ne 'DESYNC' }).Count))" }
    } elseif ($incidents.Count -eq 0) { "✅ 이상 없음" }
    else {
        $fixed = @($incidents | Where-Object { $_.Patch }).Count
        "사건 $($incidents.Count)건 (수정 패치 $fixed 건) — 아래 표 확인"
    }
    $statusText = switch ($status) {
        "BUILD_FAILED"      { "❌ 마감까지 빌드되는 상태를 만들지 못함" }
        "INVALID_NIGHT"     { "⚠️ 무효한 밤 (유효 판 $validPass/$MinValidMatches) — $incidentText" }
        default             { $incidentText }
    }
    $r = New-Object System.Collections.Generic.List[string]
    $r.Add("# 야간 동기화 테스트 — $dateTag")
    # [S0-4 G25] 경보는 맨 위에 크게 — 0판 밤(11-20 Unity 경로)·판 부족 밤을 판정에 쓰지 않게
    if ($totalMatches -eq 0) { $r.Add(""); $r.Add("## 🔴 판 0 — 실행 실패 (빌드·실행기 확인: pipeline.log · build_*.log)") }
    if ($Judge -and $invalidNight) { $r.Add(""); $r.Add("## ⚠️ 무효한 밤 — 유효 판 $validPass/$MinValidMatches (이 밤 결과로 판정하지 않는다)") }
    if ($Judge) { $r.Add(""); $r.Add("> ⚖️ **판정 모드** — 판정 테스트 중 무인 진단·수정 없음 · 이상 판은 FAIL 그대로 · 실행기 오탐/알려진 엔진 크래시는 따로 센다 · 판정 기준 시각 뒤 진단은 '판정 후 진단' 절(판정 결과와 별개)") }
    $r.Add(""); $r.Add("**결과: $statusText$(if ($Judge -and $judgeResynced) { ' · ⚠️ 판정 중 재동기화 — 한 빌드 판정 아님' })**"); $r.Add("")
    $r.Add("- 원본: $Source (동기화 $(if ($syncedAt) { "$syncedAt, 미커밋 변경 포함" } else { '생략' })) → 작업 사본 $Night")
    $r.Add("- 연결: $(if ($Net -eq 'server') { '🖧 로컬 데디 서버 (서버 + 방장 + 클라 · 방장 기록을 host 칸에 표시)' } else { 'P2P (호스트 + 클라 — 스팀 배포와 같은 경로)' })")
    # [S0-4 G17] 빌드 기준 리비전 + 미커밋 diff 해시 — 리포트만 보고 어떤 코드를 돌렸는지 알 수 있게
    try {
        if ($syncState) {
            $r.Add("- 빌드 기준(동기화 $($syncState.At)): $(Format-SourceState $syncState)$(if ($syncCount -gt 1) { " · 밤사이 재동기화 포함 $syncCount 회 — 마지막 것" })")
            if (Test-Path (Join-Path $reportDir "source_diff.patch")) { $r.Add("  - 미커밋 diff 원문: ``source_diff.patch``") }
        }
        $nowState = Get-SourceState
        if (-not $syncState -or $nowState.Rev -ne $syncState.Rev -or $nowState.DiffHash -ne $syncState.DiffHash) {
            $r.Add("- 원본 현재(리포트 시점 $($nowState.At)): $(Format-SourceState $nowState)$(if ($syncState) { ' — ⚠️ 빌드 기준과 다르다' })")
        }
    } catch { $r.Add("- ⚠️ 리비전 기록 실패: $_") }
    if ($carried.Count -gt 0) { $r.Add("- 얹은 수정(fix.patch) $($carried.Count)건 — 순수 원본 빌드가 아니다: $(($carried | ForEach-Object { Split-Path $_ -Leaf }) -join ', ')") }
    if ($EquipAB) { $r.Add("- 🧪 장비 실험: 판마다 한 팀만 상인 장비 (장비 팀 vs 무장비 팀) — 결과 = balance_report.md '장비 실험' 절") }
    if (-not $NoPlayerMoves) { $r.Add("- 🧪 이동 섞기(H3-NIGHTMOVE): AI 이동 3번 중 1번 = 뭉쳐서 이동 + 속도 맞추기, 1번 = 줄 세우기 — JU7-24 플레이어 이동 경로 검증") }
    if (-not $Balance) { $r.Add("- ⏸ 누적 밸런싱 중단 (이동 섞기 테스트 안정화 전, 2026-11-26 사용자 결정) — 다시 켜기: -Balance -NoPlayerMoves") }
    if ($equipAbStale) { $r.Add("- $equipAbStale") }
    if ($FocusStage) {
        $r.Add("- 🎯 집중 맵: $FocusStage ($([math]::Max(1, $FocusEvery))판마다 1판) — 집중 판 $focusAll (유효 $focusValid) · 판정 판으로 셈 · 밸런싱 표본 제외 · 아래 끼임·이동 절은 집중 판 포함(스테이지별 표로 구분)")
        $r.Add("- 집중 맵 리포트: $(if ($focusName) { "[$focusName]($focusName)" } else { '⚠️ 생성 실패 — pipeline.log 확인' })")
    }
    $r.Add("- 마감: $deadline · 종료: $(Get-Date -Format 'yyyy-MM-dd HH:mm') · 테스트 $totalMatches 판 중 PASS $totalPass")
    $r.Add("- 유효 판(지정 시드 반복 제외 PASS): $validPass$(if ($FocusStage) { " (집중 맵 $focusValid 판 포함)" }) / 하한 $MinValidMatches · 이상(FAIL) $($failRows.Count) · 실행기 오탐 $($rmRows.Count) · 엔진 크래시(알려짐) $($ecRows.Count)")
    if ($invalidNight -and -not $Judge) { $r.Add("- ⚠️ 유효 판 하한 미달 ($validPass/$MinValidMatches) — 판정 밤이었다면 무효") }
    if ($incidents.Count -gt 0) {
        $r.Add(""); $r.Add("## 사건"); $r.Add(""); $r.Add("| 라운드 | 판 | 판정 | 시드 | 결과 | 패치 |"); $r.Add("|---|---|---|---|---|---|")
        foreach ($i in $incidents) { $r.Add("| R$($i.Round) | $($i.Match) | $($i.Verdict) | $($i.Seed) | $($incText[$i.Status]) | $(if ($i.Patch) { $i.Patch } elseif ($i.Status -eq 'JUDGE_FAIL' -and $i.Detail) { $i.Detail } else { '—' }) |") }
    }
    # [S0-4 A안] 판정 후 진단 — 판정 기준 시각 뒤 남은 시간에 판정 사건을 무인 진단·수정 흐름으로 본 결과. 판정 결과(위 결과 줄·유효 판)와 별개.
    if ($Judge) {
        try {
            # 제목 = 실제 판단 시각 (판 실행기 여유만큼 기준 시각보다 이르다) · 판단 전에 끝났으면 기준 시각
            $diagHead = if ($judgeDiagAt) { "$($judgeDiagAt.ToString('HH:mm'))~ · 기준 시각 $($judgeUntilAt.ToString('HH:mm'))" } else { "$($judgeUntilAt.ToString('HH:mm'))~" }
            $r.Add(""); $r.Add("## 판정 후 진단 ($diagHead)"); $r.Add("")
            $r.Add("- 판정 결과(결과 줄 · 유효 판)와 별개다 — 판정 빌드 위에서 기록된 사건을 기존 무인 진단·수정 흐름으로 본 것이고, 이 수정 빌드로 판정 테스트를 다시 돌리지 않았다")
            if ($judgeUntilAt -ge $deadline) { $r.Add("- 판정 기준 시각이 마감 이후 → 진단 단계 없음 (마감까지 판정)") }
            elseif (-not $judgeDiagNote) { $r.Add("- 판정 기준 시각에 닿기 전에 실행이 끝남 → 진단 단계 없음") }
            else { $r.Add("- $judgeDiagNote") }
            if ($postDiag.Count -gt 0) {
                $r.Add(""); $r.Add("| 진단 | 원 사건 (라운드·판·판정) | 시드 | 결과 | 패치 |"); $r.Add("|---|---|---|---|---|")
                foreach ($d in $postDiag) { $r.Add("| $($d.Label) | R$($d.Round) $($d.Match) $($d.Verdict) | $($d.Seed) | $($incText[$d.Status]) | $(if ($d.Patch) { $d.Patch } else { '—' }) |") }
                $pdPatches = @($postDiag | Where-Object { $_.Patch } | ForEach-Object { $_.Patch })
                if ($pdPatches.Count -gt 0) {
                    $r.Add(""); $r.Add("- 수정 후보 — 각각 판정 빌드 기준(서로 독립)이다. 적용 후에는 다시 판정 밤으로 확인한다")
                    $r.Add('```'); $r.Add("cd $Source")
                    foreach ($pp in $pdPatches) { $r.Add("svn patch --dry-run `"$pp`"   # 충돌 먼저 확인"); $r.Add("svn patch `"$pp`"") }
                    $r.Add('```')
                }
                foreach ($d in $postDiag) {
                    if (Test-Path $d.Notes) { $r.Add(""); $r.Add("### $($d.Label) Claude 조사 기록 (notes.md)"); $r.Add(""); (Get-Content $d.Notes -Encoding UTF8) | ForEach-Object { $r.Add(($_ -replace '^#{1,3} ', '#### ')) } }
                }
            }
        } catch { $r.Add("- ⚠️ 판정 후 진단 절 생성 실패: $_") }
    }
    # [H3-STUCKBUILDER] 건설 도달 실패 — 동기화와 별개인 게임 이상. 0 이 정상.
    $r.Add(""); $r.Add("## 건설 도달 실패 (H3-STUCKBUILDER)"); $r.Add("")
    if ($buildUnreach.Count -eq 0) { $r.Add("- ✅ 0건 — 일꾼이 건설 위치에 못 닿아 취소된 판 없음") }
    else {
        $r.Add("- ⚠️ $(($buildUnreach | Measure-Object Count -Sum).Sum)건 / $($buildUnreach.Count)판 — 첫 사례로 리플레이 · moveanomaly 확인")
        $r.Add(""); $r.Add("| 라운드 | 판 | 시드 | 스테이지 | 건수 | 첫 사례 |"); $r.Add("|---|---|---|---|---|---|")
        foreach ($b in $buildUnreach) { $r.Add("| R$($b.Round) | $($b.Match) | $($b.Seed) | $($b.Stage) | $($b.Count) | $($b.First) |") }
    }
    # [H3-REFAC] 리팩토링 검증 — 그림자 비교 불일치(0 이 정상) · 위험 경로 관측 · 예외. 동기화 판정과 별개.
    $r.Add(""); $r.Add("## 리팩토링 검증 (H3-REFAC)"); $r.Add("")
    if ($refacMatches -eq 0) { $r.Add("- ⚪ 가드 값이 있는 판 0 — 이 밤 빌드에 검증 가드가 없다(옛 리비전)") }
    else {
        $misSum = ($refacRows | Measure-Object Mis -Sum).Sum; $obsSum = ($refacRows | Measure-Object Obs -Sum).Sum; $excSum = ($refacRows | Measure-Object Exc -Sum).Sum
        if (-not $misSum) { $misSum = 0 }; if (-not $obsSum) { $obsSum = 0 }; if (-not $excSum) { $excSum = 0 }
        $r.Add("- 가드가 돈 판: $refacMatches")
        $r.Add("- $(if ($misSum -eq 0) { '✅' } else { '🔴' }) 그림자 불일치 $misSum 건 — 0 이어야 새 구현으로 넘길 수 있다")
        $r.Add("- $(if ($obsSum -eq 0) { '✅' } else { '🟡' }) 위험 경로 관측 $obsSum 건 — 0 이 확인돼야 다음 패치에 막거나 지운다")
        $r.Add("- $(if ($excSum -eq 0) { '✅' } else { '🟡' }) 예외 $excSum 건 (양쪽에서 같이 나는 예외는 desync 로 안 잡힌다)")
        # [H3-REFAC 졸업 규칙] 키별 비교 근거 — 졸업 = 전환 뒤 7일 · 비교 판 300+ · 맵 5종+ · 불일치 0 (여러 밤 합산은 리포트 요청 때)
        $r.Add(""); $r.Add("**그림자 비교 근거 (이 실행)** — 졸업 기준: 비교한 판 300+ · 맵 5종+ · 불일치 0 · 전환 뒤 7일 (여러 밤 합산)"); $r.Add("")
        if ($refacCheck.Count -eq 0) { $r.Add("- ⚪ 비교 횟수 값 없음 — 진행 중인 그림자가 없거나(12-09 그림자 3종 졸업·삭제 뒤엔 정상) 옛 리비전 빌드다") }
        else {
            $r.Add("| 키 | 비교한 판 | 비교 횟수 | 맵 수 |"); $r.Add("|---|---|---|---|")
            foreach ($k in ($refacCheck.Keys | Sort-Object)) { $e = $refacCheck[$k]; $r.Add("| $k | $($e.Matches) | $($e.Checks) | $($e.Stages.Count) |") }
        }
        if ($refacRows.Count -gt 0) {
            $r.Add(""); $r.Add("| 라운드 | 판 | 시드 | 스테이지 | 불일치 | 관측 | 예외/오류 | 첫 사례 |"); $r.Add("|---|---|---|---|---|---|---|---|")
            foreach ($x in $refacRows) {
                $first = if ($x.MisFirst) { $x.MisFirst } elseif ($x.ExcFirst) { $x.ExcFirst } else { $x.ObsKeys }
                if ($first.Length -gt 160) { $first = $first.Substring(0, 160) + "…" }
                $r.Add("| R$($x.Round) | $($x.Match) | $($x.Seed) | $($x.Stage) | $($x.Mis) $($x.MisKeys) | $($x.Obs) $($x.ObsKeys) | $($x.Exc)/$($x.Err) | $first |")
            }
        }
    }
    # [S0-4 G16] 실행기 오탐 — 시뮬 발산 없음(양쪽 firstDesync -1 + 공통 해시 일치)인데 종료 방식만 다른 판. 이상 판으로 세지 않는다.
    try {
        $r.Add(""); $r.Add("## 실행기 오탐 (RUNNER_MISMATCH)"); $r.Add("")
        if ($rmRows.Count -eq 0) { $r.Add("- 0판") }
        else {
            $r.Add("- $($rmRows.Count)판 — 발산 없이 종료 틱·결과만 다르다(time_limit 틱을 프레임에서 읽음 · 호스트 종료 뒤 클라 연결 해제). 동기화 문제 아님")
            $r.Add(""); $r.Add("| 라운드 | 판 | 시드 | 스테이지 | host | client | 내용 |"); $r.Add("|---|---|---|---|---|---|---|")
            foreach ($x in $rmRows) { $w = $x.Row; $r.Add("| R$($x.Round) | $($w.match) | $($w.seed) | $($w.stage) | $($w.host_result)@$($w.host_tick) | $($w.client_result)@$($w.client_tick) | $($w.detail) |") }
        }
    } catch { $r.Add("- ⚠️ 실행기 오탐 절 생성 실패: $_") }
    # [S0-4 G25] 엔진 크래시 — 서명(UnityPlayer 오프셋 상위 3프레임)별 횟수. 알려진 서명은 진단 대상에서 빠지고, 기준선보다 늘었는지만 본다.
    try {
        $crashRows = @($testRows | Where-Object { $_.Row.crash_sig })
        $r.Add(""); $r.Add("## 알려진 엔진 크래시 (크래시 서명)"); $r.Add("")
        if ($crashRows.Count -eq 0) { $r.Add("- 네이티브 크래시 0판 (테스트 $totalMatches 판)") }
        else {
            $rate = if ($totalMatches -gt 0) { '{0:0.0}%' -f (100.0 * $crashRows.Count / $totalMatches) } else { '—' }
            # 미분류 = 알려진 서명에 맞지 않는 판 (알려진 서명이지만 결과 파일이 있어 ENGINE_CRASH 가 아닌 판 = '알려짐 · 이상 판 유지')
            $knownCrashRows = @($crashRows | Where-Object { Test-KnownCrashRow $_.Row })
            $knownKept = $knownCrashRows.Count - $ecRows.Count
            $r.Add("- 네이티브 크래시 $($crashRows.Count)판 / 테스트 $totalMatches 판 ($rate) — 알려짐 $($knownCrashRows.Count) (ENGINE_CRASH $($ecRows.Count)$(if ($knownKept -gt 0) { " · 결과 파일 있어 이상 판 유지 $knownKept" })) · 미분류 $($crashRows.Count - $knownCrashRows.Count)")
            $r.Add("- 알려진 서명 목록 = ``run_night_desync.ps1`` 상단 ```$KnownCrashes``. 미분류 서명은 이상 판(FAIL)으로 남는다 — 조사 후 목록에 올릴지 결정")
            $r.Add(""); $r.Add("| 서명 | 분류 | 판 수 | 예 (라운드·판·시드) |"); $r.Add("|---|---|---|---|")
            foreach ($g in ($crashRows | Group-Object { $_.Row.crash_sig } | Sort-Object Count -Descending)) {
                $first = $g.Group[0]
                $known = @($g.Group | Where-Object { Test-KnownCrashRow $_.Row })
                $kind = "🔴 미분류"
                if ($known.Count -gt 0) {
                    $kid = if ($known[0].Row.PSObject.Properties['crash_known'] -and $known[0].Row.crash_known) { $known[0].Row.crash_known }
                           elseif ($known[0].Row.detail -match '알려짐: ([^)]+)') { $Matches[1] } else { "" }
                    $kept = @($known | Where-Object { $_.Row.verdict -ne "ENGINE_CRASH" }).Count
                    $kind = "알려짐 $kid$(if ($kept -gt 0) { " (이상 판 유지 $kept)" })".Trim()
                }
                # 두 쪽 서명은 '|' 로 이어 기록된다 → 표 칸이 갈라지지 않게 이스케이프
                $r.Add("| ``$($g.Name -replace '\|', '\|')`` | $($kind -replace '\|', '\|') | $($g.Count) | R$($first.Round) $($first.Row.match) $($first.Row.seed) |")
            }
        }
    } catch { $r.Add("- ⚠️ 크래시 서명 절 생성 실패: $_") }
    try { foreach ($line in (Get-StuckReport)) { $r.Add($line) } } catch { $r.Add(""); $r.Add("- ⚠️ 유닛 끼임 절 생성 실패: $_") }
    try { foreach ($line in (Get-MoveCheckReport)) { $r.Add($line) } } catch { $r.Add(""); $r.Add("- ⚠️ 유닛 이상 동작 절 생성 실패: $_") }
    try { foreach ($line in (Get-PathLoadReport)) { $r.Add($line) } } catch { $r.Add(""); $r.Add("- ⚠️ 길찾기 부하 절 생성 실패: $_") }
    $r.Add(""); $r.Add("## 진행"); $r.Add(""); $r.Add("| 단계 | 행동 | 요약 | 결과 |"); $r.Add("|---|---|---|---|")
    foreach ($t in $timeline) { $r.Add($t) }
    $patches = @($incidents | Where-Object { $_.Patch } | ForEach-Object { $_.Patch })
    if ($patches.Count -gt 0) {
        $r.Add(""); $r.Add("## 수정 적용 (확인 후 직접, **라운드 순서대로**)")
        $r.Add('```'); $r.Add("cd $Source")
        foreach ($pp in $patches) { $r.Add("svn patch --dry-run `"$pp`"   # 충돌 먼저 확인"); $r.Add("svn patch `"$pp`"") }
        $r.Add('```')
        $r.Add("- 패치 기준은 동기화 시점이다. 그 뒤 같은 파일을 고쳤다면 충돌할 수 있다.")
        $r.Add("- 뒤 라운드 패치는 앞 라운드 수정 위의 차이만 담는다 → 순서를 바꾸면 충돌한다.")
        $r.Add("- 시뮬레이션 코드 수정이므로 적용 후 2클라 desync 확인 전에는 백로그를 '확인' 에 둔다.")
    }
    foreach ($i in $incidents) {
        if (Test-Path $i.Notes) { $r.Add(""); $r.Add("---"); $r.Add("## R$($i.Round) Claude 조사 기록 (notes.md)"); $r.Add(""); (Get-Content $i.Notes -Encoding UTF8) | ForEach-Object { $r.Add(($_ -replace '^## ', '### ')) } }
    }
    $balanceCopy = Join-Path $reportDir "balance_report.md"
    if (Test-Path $balanceCopy) {
        $r.Add(""); $r.Add("---"); $r.Add("")
        (Get-Content $balanceCopy -Encoding UTF8) | ForEach-Object { $r.Add(($_ -replace '^# ', '## ')) }
        $r.Add(""); $r.Add("표본 수동 초기화: ``$balanceDir\reset.txt`` 첫 줄에 시각(예: 2026-10-21 09:00) — 그 이후 판만 센다. 밸런스 데이터(SO)가 바뀌면 자동 초기화된다.")
    }
    $r.Add(""); $r.Add("근거 파일: $reportDir")
    $r | Set-Content -Path (Join-Path $reportDir "report.md") -Encoding UTF8
    Say "리포트: $(Join-Path $reportDir 'report.md') — $statusText"

    [void][SYW.Power]::SetThreadExecutionState([uint32]2147483648)   # 절전 방지 해제
    Set-RunMarker "done"   # 창(-NoExit)이 남아 있어도 autostart 가 '끝난 실행' 으로 본다
}
