<#
.SYNOPSIS
  야간 무인 테스트 자동 시작 — 자정까지 무인 테스트가 안 돌고 있으면 대신 띄운다 (H3-NIGHT, 2026-11-19).

.DESCRIPTION
  Windows 작업 스케줄러가 매일 22:00 · 00:00 (+ 토·일 09:00 · 13:00 · 17:00) 에 이 스크립트를 실행한다 (등록 = -Register).
    1. night_pipeline.ps1 가 이미 돌고 있으면 → 아무것도 안 한다 (손으로 띄운 실행 우선)
       끝나고 창(-NoExit)만 남은 실행은 돌고 있는 것으로 보지 않는다 — 파이프라인의 실행 표식 NightReport\pipeline_pid_{PID}.txt 가 done.
       표식이 없는 실행(표식 도입 전 실행 등)은 종전처럼 '돌고 있음' 으로 본다
    2. 오늘 밤 건너뛰기 파일이 있으면 → 지우고 건너뛴다 (한 번만 유효 · 밤 실행에만 적용, 주말 낮 실행은 소비하지 않는다)
    3. 평일: 지금이 허용 시간대(00:00 ~ -LatestHour 시 · 12시 이후) 밖이면 → 건너뛴다
       (PC 가 꺼져 있다 아침에 켜졌을 때 업무 시간에 빌드·게임이 뜨는 것을 막는다)
       토·일: 시간대 제한 없음 (2026-11-21 사용자: '주말은 따로 명령 없어도 테스트 유지')
    4. 그 외 → night_pipeline.ps1 -Speed 8 -Until {마감} 을 새 창으로 띄우고 알림 팝업
       - 마감: 주말 낮(토·일 09:00~21:59 시작) = 당일 -WeekendDayUntil(21:30) · 그 외 = 다음 -Until(09:00). 둘 다 'yyyy-MM-dd HH:mm' 로 넘긴다
       - 마감까지 -MinRunMin 분이 안 남으면 띄우지 않는다 (평일 허용 시간대에서는 늘 남는다)
       같은 폴더 night_mode.json 이 {"judge": true} 면 -Judge(판정 모드)를 붙인다 — 없거나 false 면 붙이지 않는다
       판정 모드면 -JudgeUntil 도 넘긴다: 밤 = night_mode.json "judgeUntil"(기본 06:00) · 주말 낮 = 마감 -WeekendJudgeLeadHours(3)시간 전

  ⚠️ 파이프라인은 E:\P.SYW 의 '미커밋 변경까지' 미러링해 빌드한다 — 손으로 띄울 때와 같다.
     작업 중이던 코드가 컴파일되지 않으면 빌드 실패 → 10분마다 재시도한다.

  로그: D:\P.SYW_Night\NightReport\autostart.log

.EXAMPLE
  # 작업 스케줄러에 등록 (한 번만, 일반 권한 PowerShell)
  powershell -ExecutionPolicy Bypass -File E:\P.SYW\BuildTools\NightDesync\night_autostart.ps1 -Register

.EXAMPLE
  # 등록 해제
  powershell -ExecutionPolicy Bypass -File E:\P.SYW\BuildTools\NightDesync\night_autostart.ps1 -Unregister

.EXAMPLE
  # 오늘 밤만 건너뛰기 (다음 날부터 다시 자동)
  powershell -ExecutionPolicy Bypass -File E:\P.SYW\BuildTools\NightDesync\night_autostart.ps1 -SkipTonight
#>
param(
    [string]$Until = "09:00",        # 파이프라인 마감 (2026-11-19 사용자: 06:00 → 09:00) (night_pipeline.ps1 -Until 로 그대로 전달)
    [int]$Speed = 8,                 # 야간 실행은 항상 8배속 (2026-10-27 사용자 요청)
    [int]$LatestHour = 3,            # 이 시각(시)이 지나서 실행되면 띄우지 않는다
    [string]$At = "22:00,00:00",     # -Register 때 매일 실행 시각 (쉼표 목록. 2026-11-20 사용자: 22시 시작 · 0시에 멈췄으면 재시작)
    [string]$WeekendAt = "09:00,13:00,17:00",  # -Register 때 토·일 추가 실행 시각 (09시 시작 · 13·17시는 멈췄으면 재시작, 2026-11-21)
    [string]$WeekendDayUntil = "21:30",        # 주말 낮 실행의 마감 (당일) — 22:00 밤 실행 전에 끝낸다
    [int]$WeekendJudgeLeadHours = 3,           # 주말 낮 판정 모드: 판정 기준 시각 = 마감 이만큼 전 (21:30 → 18:30)
    [int]$MinRunMin = 60,                      # 마감까지 이만큼(분) 안 남았으면 띄우지 않는다
    [switch]$Register,
    [switch]$Unregister,
    [switch]$SkipTonight
)

$TaskName = "SYW 야간 무인 테스트 자동 시작"
$Night = "D:\P.SYW_Night"
$pipeline = Join-Path $PSScriptRoot "night_pipeline.ps1"
$skipFile = Join-Path $Night "NightReport\autostart_skip.txt"   # NightReport 는 미러 동기화 대상 밖
$log = Join-Path $Night "NightReport\autostart.log"

function Say([string]$msg) {
    $line = "{0} {1}" -f (Get-Date -Format "MM-dd HH:mm:ss"), $msg
    Write-Host $line
    New-Item -ItemType Directory -Force (Split-Path $log) | Out-Null
    Add-Content -Path $log -Value $line -Encoding UTF8
}

function Popup([string]$text, [int]$icon) {
    # 별도 프로세스 — 팝업이 떠 있어도 이 스크립트(작업 스케줄러 작업)는 바로 끝난다
    $cmd = "(New-Object -ComObject WScript.Shell).Popup('$($text -replace "'", "''")', 0, '야간 무인 테스트', $icon) | Out-Null"
    Start-Process powershell.exe -WindowStyle Hidden -ArgumentList @("-NoProfile", "-Command", $cmd) | Out-Null
}

# ── 등록 / 해제 ──────────────────────────────────────────────────────────────
if ($Register) {
    $self = $MyInvocation.MyCommand.Path
    $action = New-ScheduledTaskAction -Execute "powershell.exe" `
        -Argument "-NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File `"$self`""
    $trigger = @($At.Split(",") | ForEach-Object { New-ScheduledTaskTrigger -Daily -At $_.Trim() })
    # 토·일 낮 — 09시 시작, 13·17시는 '돌고 있으면 그대로' 재시작 감시 (같은 스크립트가 판단한다)
    if ($WeekendAt) {
        $trigger += @($WeekendAt.Split(",") | Where-Object { $_.Trim() } |
            ForEach-Object { New-ScheduledTaskTrigger -Weekly -DaysOfWeek Saturday, Sunday -At $_.Trim() })
    }
    # 게임 창이 떠야 하므로 '로그온 상태일 때만' (대화형). 잠금 화면이어도 돈다
    $principal = New-ScheduledTaskPrincipal -UserId "$env:USERDOMAIN\$env:USERNAME" -LogonType Interactive
    # WakeToRun = 절전 중이면 깨워서 실행 · StartWhenAvailable 끔 = 놓친 실행을 아침에 몰아서 하지 않는다
    $settings = New-ScheduledTaskSettingsSet -WakeToRun -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
        -ExecutionTimeLimit (New-TimeSpan -Minutes 10) -MultipleInstances IgnoreNew
    $settings.StartWhenAvailable = $false
    Register-ScheduledTask -TaskName $TaskName -Action $action -Trigger $trigger -Principal $principal `
        -Settings $settings -Description "자정까지 night_pipeline.ps1 이 안 돌고 있으면 자동으로 띄운다 (H3-NIGHT) · 토·일은 낮에도" -Force | Out-Null
    Say "작업 스케줄러 등록 — 매일 $At$(if ($WeekendAt) { " · 토·일 $WeekendAt" }) ('$TaskName')"
    return
}
if ($Unregister) {
    Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false -ErrorAction SilentlyContinue
    Say "작업 스케줄러 해제 ('$TaskName')"
    return
}
if ($SkipTonight) {
    New-Item -ItemType Directory -Force (Split-Path $skipFile) | Out-Null
    Set-Content -Path $skipFile -Value (Get-Date -Format "yyyy-MM-dd HH:mm") -Encoding UTF8
    Say "오늘 밤 자동 시작 건너뛰기 예약 ($skipFile)"
    return
}

# ── 자동 시작 판단 ───────────────────────────────────────────────────────────
# 돌고 있는 실행 = 명령줄에 night_pipeline.ps1 이 있는 powershell 중 실행 표식이 done 이 아닌 것.
#   autostart 는 -NoExit 로 띄우므로 끝난 실행도 창이 닫힐 때까지 프로세스가 남는다 → 표식으로 가른다.
#   표식이 없으면(표식 도입 전 실행 · 표식 쓰기 실패) 종전처럼 돌고 있는 것으로 본다.
$markerDir = Join-Path $Night "NightReport"
$procs = @(Get-CimInstance Win32_Process -Filter "Name='powershell.exe'" |
    Where-Object { $_.CommandLine -like '*night_pipeline.ps1*' })
$active = @(); $finished = @()
foreach ($p in $procs) {
    $mk = Join-Path $markerDir "pipeline_pid_$($p.ProcessId).txt"
    $state = $null
    if (Test-Path $mk) { try { $state = Get-Content $mk -TotalCount 1 -Encoding UTF8 -ErrorAction Stop } catch {} }
    if ("$state" -like 'done*') { $finished += $p.ProcessId } else { $active += $p.ProcessId }
}
# 죽은 실행의 표식 정리 (창을 닫았거나 강제 종료된 것)
$liveIds = @($procs | ForEach-Object { "$($_.ProcessId)" })
Get-ChildItem $markerDir -Filter "pipeline_pid_*.txt" -ErrorAction SilentlyContinue | ForEach-Object {
    if ($_.BaseName -match '^pipeline_pid_(\d+)$' -and $liveIds -notcontains $Matches[1]) { Remove-Item $_.FullName -Force -ErrorAction SilentlyContinue }
}
if ($active.Count -gt 0) {
    Say "이미 실행 중 (PID $($active -join ',')) → 그대로 둠"
    return
}
if ($finished.Count -gt 0) { Say "끝난 실행의 창만 남아 있음 (PID $($finished -join ',')) → 실행 중 아님으로 본다" }

$now = Get-Date
$weekend = ($now.DayOfWeek -eq [DayOfWeek]::Saturday -or $now.DayOfWeek -eq [DayOfWeek]::Sunday)
$weekendDay = ($weekend -and $now.Hour -ge 9 -and $now.Hour -lt 22)   # 토·일 09:00~21:59 시작 = 주말 낮 실행

if (-not $weekendDay) {
    # 밤 실행 — 건너뛰기 파일은 밤에만 쓴다 ('오늘 밤만 건너뛰기' 를 주말 낮 실행이 먼저 써 버리지 않게)
    if (Test-Path $skipFile) {
        $made = (Get-Item $skipFile).LastWriteTime
        Remove-Item $skipFile -Force
        # 이틀 넘게 묵은 파일은 잊고 남은 것 — 건너뛰지 않고 알린다
        if ((Get-Date) - $made -lt (New-TimeSpan -Hours 36)) {
            Say "건너뛰기 파일 ($($made.ToString('MM-dd HH:mm')) 작성) → 오늘 밤은 건너뜀"
            return
        }
        Say "오래된 건너뛰기 파일 ($($made.ToString('MM-dd HH:mm'))) 무시 · 삭제"
    }
    # 평일만 허용 시간대 제한 — 토·일은 제한 없음
    if (-not $weekend -and $now.Hour -ge $LatestHour -and $now.Hour -lt 12) {
        Say "허용 시간대 밖 ($($now.ToString('HH:mm')), 00:00~$($LatestHour):00) → 건너뜀"
        return
    }
}

# 마감 — 파이프라인에는 늘 'yyyy-MM-dd HH:mm' 로 넘긴다 (HH:mm 해석 차이로 날짜가 어긋나지 않게)
$fmts = [string[]]@("HH:mm", "yyyy-MM-dd HH:mm"); $inv = [System.Globalization.CultureInfo]::InvariantCulture
if ($weekendDay) {
    $deadlineAt = $now.Date.Add(([datetime]::ParseExact($WeekendDayUntil, "HH:mm", $inv)).TimeOfDay)
} else {
    $deadlineAt = [datetime]::ParseExact($Until, $fmts, $inv, [System.Globalization.DateTimeStyles]::None)
    if ($Until.Length -le 5) {
        # HH:mm = 다음 그 시각 (종전 파이프라인 해석과 같다)
        $deadlineAt = $now.Date.Add($deadlineAt.TimeOfDay)
        if ($deadlineAt -le $now) { $deadlineAt = $deadlineAt.AddDays(1) }
    }
}
$untilArg = $deadlineAt.ToString("yyyy-MM-dd HH:mm")
if (($deadlineAt - $now).TotalMinutes -lt $MinRunMin) {
    Say "마감 $untilArg 까지 ${MinRunMin}분이 안 남음 ($($now.ToString('HH:mm'))) → 건너뜀"
    return
}

# [S0-4] 판정 모드 — 같은 폴더 night_mode.json {"judge": true} 면 -Judge (판정 테스트 중 무인 진단·수정 없음, 이상 판 = FAIL 기록).
#   파일이 없거나 false · 읽기 실패면 지금까지와 같다(기본 꺼짐). 켜고 끄는 것은 사용자가 파일을 고쳐서 한다.
#   "judgeUntil": "HH:mm" (기본 06:00) = 판정 기준 시각(A안) — 그 뒤 판정 사건이 있으면 남은 시간에 진단 단계. 주말 낮은 마감 N시간 전으로 자동 계산
#   [H3-DSc L1 2026-11-24] "net": "server" | "p2p" (기본 p2p) = 연결 방식. 평소 밤 = server(로컬 데디 서버) · 패치 전날 = p2p(스팀 배포와 같은 경로)
#   "netUntil": "yyyy-MM-dd HH:mm" + "netAfter": "server"|"p2p" = 그 시각 이후 시작하는 실행은 netAfter (기한부 전환)
$judge = $false; $judgeUntil = "06:00"; $net = "p2p"
$modeFile = Join-Path $PSScriptRoot "night_mode.json"
if (Test-Path $modeFile) {
    try {
        $mode = Get-Content $modeFile -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($mode.judge -eq $true) { $judge = $true }
        if ($mode.net) {
            if (@("server", "p2p") -contains "$($mode.net)") { $net = "$($mode.net)" }
            else { Say "⚠️ night_mode.json net '$($mode.net)' 값 오류(server|p2p) → p2p" }
        }
        # [2026-11-26] 기한부 연결 방식 — "netUntil": "yyyy-MM-dd HH:mm" 이후 시작하는 실행은 "netAfter" 를 쓴다
        #   (패치 주간에 P2P 로 잠깐 돌렸다가 정해진 날 데디 서버로 자동 복귀 — 파일을 다시 고치는 것을 잊어도 된다)
        if ($mode.netUntil -and $mode.netAfter) {
            try {
                $netUntilAt = [datetime]::ParseExact("$($mode.netUntil)", "yyyy-MM-dd HH:mm", $inv)
                if (@("server", "p2p") -notcontains "$($mode.netAfter)") { Say "⚠️ night_mode.json netAfter '$($mode.netAfter)' 값 오류(server|p2p) → 무시" }
                elseif ($now -ge $netUntilAt) { Say "연결 방식 기한 $($mode.netUntil) 지남 → $($mode.netAfter)"; $net = "$($mode.netAfter)" }
                else { Say "연결 방식 $net (기한 $($mode.netUntil) 까지, 그 뒤 $($mode.netAfter))" }
            } catch { Say "⚠️ night_mode.json netUntil '$($mode.netUntil)' 형식 오류(yyyy-MM-dd HH:mm) → 무시" }
        }
        if ($mode.judgeUntil) {
            if ("$($mode.judgeUntil)" -match '^\d{1,2}:\d{2}$') { $judgeUntil = "$($mode.judgeUntil)" }
            else { Say "⚠️ night_mode.json judgeUntil '$($mode.judgeUntil)' 형식 오류(HH:mm) → 06:00" }
        }
    } catch { Say "⚠️ night_mode.json 읽기 실패 → 판정 모드 끔: $_" }
}
if ($weekendDay) { $judgeUntil = $deadlineAt.AddHours(-$WeekendJudgeLeadHours).ToString("HH:mm") }

$pipeArgs = @('-NoExit', '-ExecutionPolicy', 'Bypass', '-File', $pipeline, '-Speed', "$Speed", '-Until', "`"$untilArg`"")
if ($judge) { $pipeArgs += @('-Judge', '-JudgeUntil', $judgeUntil) }
$pipeArgs += @('-Net', $net)
$kindText = if ($weekendDay) { "주말 낮" } else { "밤" }
Say "무인 테스트가 안 돌고 있음 → 자동 시작 ($kindText · -Speed $Speed -Until $untilArg$(if ($judge) { " -Judge -JudgeUntil $judgeUntil" }) -Net $net)"
Start-Process powershell -ArgumentList $pipeArgs | Out-Null
$popupHead = if ($weekendDay) { "주말 낮 무인 테스트가 돌고 있지 않아 자동으로 시작했습니다." } else { "자정까지 무인 테스트가 돌고 있지 않아 자동으로 시작했습니다." }
Popup "$popupHead`n(8배속 · 마감 $untilArg$(if ($judge) { " · 판정 모드 (판정 기준 $judgeUntil)" }) · $(if ($net -eq 'server') { '로컬 데디 서버' } else { 'P2P' }))`n`n로그: $log" 64
