# Desync 패턴 상세 · 조사 실무 · 해결 이력

> `Assets/Scripts/Network/CLAUDE.md` 에서 2026-12-02 분리한 원문 그대로다(CLAUDE.md 토큰 다이어트, 근거 `Docs/05_기술_분석/조사/2026-12-02_CLAUDE_md_분리_후보.md`).
> `CLAUDE.md` 에는 한 줄 규칙만 남겼다. 새 desync 이력·규칙은 **이 문서에 추가**하고, 규칙이 바뀌면 `CLAUDE.md` 의 한 줄도 함께 고친다.

## Desync 패턴 상세

### P13. 입력 정족수를 '개수' 로 판정 (이력 #29, 2026-09-12)

```csharp
// 잘못된 판정 — 누가 보냈는지를 보지 않는다
public bool HasAllInputsForTick(int tick)
    => tickInputs.Count >= PlayerCount;
```

**증상** — 전원 관전 + AI 구성에서 21초(첫 밤 전환)에 desync.
호스트만 밤이 되고 클라는 낮에 머물렀다. 유닛·자원·경로 전부 일치하고 **환경 해시만** 갈라진다.

**인과**

```
GetActivePlayerIds()  →  관전자·AI 제외  →  활성 0명  →  폴백으로 호스트만 드라이버
드라이버 = [0],  PlayerCount = 1
   ↓
클라 p1 의 버퍼 { 1: 자기 빈 입력 }  →  count 1 >= 1  →  "준비됨"
   ↓
호스트(p0)의 환경 커맨드를 기다리지 않고 틱 실행  →  그 커맨드는 영영 미적용
```

🔑 **관전 구성만의 문제가 아니다.** 드라이버가 아닌 <b>누구의</b> 입력이든 정족수를 채운다 —
관전자가 한 명이라도 있으면 도착 순서에 따라 진짜 드라이버를 건너뛸 수 있다.

🔑 **AI 는 무관하다.** AI 커맨드는 입력 버퍼를 거치지 않고 `SYW_AICommandIssuer.Flush()` 로
실행기에 직행한다(각 클라가 로컬에서 같은 판단 → 결정론). 드라이버 필터링에 영향받지 않는다.

**수정** — `SYW_InputBuffer` 가 개수 대신 **드라이버 ID 목록**을 들고, 전원이 도착했는지 대조한다.
이탈 시 `SetDrivers()` 로 목록을 갱신한다.

🔑 **환경(낮/밤)이 이 버그를 드러낸 이유** — 환경 커맨드는 **호스트만 발행**했다 (H3-DSa 2026-11-23 부터는 커맨드 없이 전 클라가 틱 1.1단계에서 계산 — 이 경로로는 재발하지 않는다).
다른 커맨드는 각자 자기 유닛에 대해 내므로 "내 커맨드가 나에게만 적용" 되어도 티가 잘 안 나지만,
환경은 시뮬에 하나뿐이라(`SYW_EnvironmentState`) 화면·FOW·유닛 실효 사거리·AI 판단이 **동시에** 갈린다.

🔑 **`SYW_EnvironmentState.Default` 의 해시는 정확히 0 이다**(모든 필드가 0/false).
그래서 낮 동안은 환경이 해시에 기여하지 않아 **전환 시점까지 증상이 숨는다.**
"환경 해시 0" 을 "매니저 없음" 으로 오독하지 말 것 — 진단 시 실제로 한 번 헷갈렸다.

---

### P1. UI → Lockstep 우회
- UI에서 `controller.Stop()`, `unit.Attack()` 등 직접 호출 → 누른 그 클라에서만 실행
- 올바른 흐름: `UI → NetworkGameAdapter.IssueXxx() → CommandCollector → Lockstep → CommandHandler`
- 상세: `Assets/Scripts/UI/CLAUDE.md` 참조

### P2. Start() 비결정론적 호출 순서
- MonoBehaviour.Start() 순서는 머신마다 다름
- 해결: `ResetForNetworkGame()` 패턴으로 lockstep 시작 전 상태 재초기화

#### P2-b. **게임 중 생산된 유닛** — `ResetForNetworkGame` 이 못 막는 창 (이력 #27·#28)

`ResetForNetworkGame` 은 **게임 시작 시 1회**뿐이다. 게임 중 생산된 유닛에는 적용되지 않는다.
생산된 유닛은 **생산 틱부터** 틱 함수가 돌지만 `Start()` 는 **다음 프레임 이후**에 떨어진다
→ 그 사이 틱의 동작이 클라마다 갈린다. 몇 틱인지는 `20 / fps` 다(20Hz 기준).

| fps | 프레임당 틱 = 창의 크기 |
|---|---|
| 60 | 0.33틱 |
| **20** | **1틱** ← 이력 #28 은 1틱으로 충분했다 |
| 7.5 | 2.67틱 (= 리플레이 8배속 재생과 동일) |

**규칙**: 시뮬이 읽는 상태는 **스폰 시점에 확정**한다.
`InitializeForProduction` / `InitializeForDeterministicSpawn` / `InitializeForSpawn` 에 넣고,
`Start()` 는 그걸 **덮어쓰지 않도록 가드**한다(판정 기준 예: `GridSetCount != 0`, `_isInitializedForSpawn`).

⚠️ 가드 범위를 넓히면 회귀한다 — `Start()` 대입이 **다른 일도 하고 있었는지** 확인할 것
(실측: HP 대입은 피해 복구 + 레벨 HP clamp 두 가지를 하고 있었고, 통째로 막으니 clamp 가 사라져 발산).

### P3. Update()에서 비틱 기반 로직
- `Update()`에서 lockstep 시 `return` (UpdateVisual만)
- 모든 시뮬레이션 로직은 `UpdateTick(int tick)` 메서드로 이동
- float 값은 정수에서 재구성 (position, rotation 모두)

### P4. ResetForNetworkGame() 누락
- 모든 시뮬레이션 엔티티에 `ResetForNetworkGame()` 구현
- `SYW_UnitSimState.Create()` 등 팩토리 메서드로 올바른 초기값 보장

### P5. Race Condition
- 메시지 큐잉 (미등록 메시지 보관 → 핸들러 등록 시 처리)
- SceneReady 동기화

### P6. Null-Safe Operator 무시
- `?.` 대신 명시적 NULL 체크 + `Debug.LogError`

### P7. 중복 로직
- 단일 책임 원칙: 한 곳에서만 초기화

---

## P8. 결정론 상태를 Unity 생명주기에 맡기면 프레임 결합 (⚠️ 4건 확진)

**결정론 상태의 초기화·매니저 등록/해제를 `Start()` / `OnDestroy()` 에 맡기면 안 된다.**
그 시점은 **틱이 아니라 프레임**이라, 프레임당 틱 수가 달라지면(배속 재생·저사양 클라·부하 스파이크)
같은 입력에서도 반영 틱이 갈린다.

> 실측(2026-09-16 리플레이 결정론 추적): 같은 패턴으로 **4건**이 확진됐다.
> 4번째는 건물 등록해제가 `Destroy()` 뒤 프레임 끝에 일어나, 8배속에서 **21틱** 어긋났다.

**재발 단서 — 이것만 보면 된다:**

```csharp
// ❌ 위험: 등록해제가 Destroy 뒤 프레임 경계로 밀린다
Destroy(gameObject);          // OnDestroy 는 이번 프레임 끝
// ✅ 안전: 틱 경계에서 명시적으로 먼저 뺀다
manager.Unregister(this);
Destroy(gameObject);
```

- 🔑 **`Destroy(x)` 앞에 매니저 등록해제가 있는가** — 없으면 의심한다
- 🔑 **정답이 이미 코드 안에 있었다** — `SYW_BuildingManager.DestroyBuilding` 이 올바른 형태다. 그걸 따른다
- 🔑 수정하고 나면 **배속 재생이 검증 도구가 된다**(8배속 266/266 일치, 검증 사이클 8배 단축).
  반대로 말하면 **배속에서만 틀리면 이 패턴**이다
- 🔑 **1배속과 8배속이 "같은 값으로" 발산하면** 이 패턴이 아니라 코드 회귀다

---

## Desync 조사 실무 — 로그가 없거나 못 믿을 때

### 로그 파일이 안 보인다

| 원인 | 확인 |
|---|---|
| **경로가 회사명 변경으로 옮겨졌다** | `%USERPROFILE%/AppData/LocalLow/**REDGINKGOGAMES**/SevenYearsWar_Remake/DesyncLogs` (옛 `NDREAM*` 아래를 보고 있으면 영영 못 찾는다) |
| **트레이스가 꺼져 있으면 파일이 아예 생성되지 않는다** | `SYW Tools/Debug/디버그 콘솔 창` 에서 `DesyncHash` 트레이스 ON (저장 위치 = `{persistentDataPath}/SYW_DebugUser.json` 의 `traces`). 기본값은 **전부 OFF** |
| **배포(스팀) 빌드** | DesyncHash 기본 OFF → **배포 빌드는 desync 로그를 안 남긴다** |

산출물: `DesyncLogs/hash_p{N}[_host]_<날짜>.csv` · `report_p{N}_<날짜>.log`
(데디 서버 방엔 호스트가 없어 `_host` 파일이 안 생긴다. 야간 서버 모드는 `run_night_desync.ps1` 의 `Rename-MasterAsHost` 가 방장 파일을 `_host_` 이름으로 바꿔 기존 판정 코드를 그대로 쓴다 — 2026-11-24)

### 어떻게 읽나

- **두 판의 `hash_*.csv` 를 diff** → 처음 갈린 틱을 찾는다
- 🔑 **첫 줄(tick 0)이 이미 다르면 진행 중 발산이 아니라 "초기 월드가 다른 것"** — 스폰/명부/시드 쪽을 본다
  (→ `report_*.log` 의 tick 0 `HASH BREAKDOWN` diff)
- **어느 필드가 갈렸는지**까지 보려면 `report_*.log` 의 `HASH BREAKDOWN` 을 쓴다 (CSV diff 보다 낫다)

### ⚠️ 리플레이 재생으로 검증할 수 없는 것

- 🔑 **재생 중에는 AI 판단 코드가 실행되지 않는다**(의도된 설계). **AI 관련 변경은 리플레이로 검증 불가** →
  클라 2대 desync 테스트로만 확인한다
- 🔑 뒤집으면 유용하다 — 같은 리플레이를 연속 2회 재생하면 **AI 를 뺀 sim 만 격리 검증**할 수 있다
  ("잔존 상태" 정조준 도구)
- 🔑 **본게임을 배속으로 돌리면 녹화본 자체가 오염된다.** 그 파일은 1배속으로 재생해도 안 맞을 수 있으니,
  검증용 녹화는 1배속으로 만든다
- 🔑 시뮬 동작을 바꾸는 수정을 하면 **그 이전 리플레이는 발산하는 게 정상**이다 (버그로 오인 금지)

---

## 해결 이력

| # | 문제 | 패턴 | Fix |
|---|------|------|-----|
| 1 | Scene Loading 전 StartGame | Start()순서 | GameSceneController에서 대기 후 호출 |
| 2 | `?.` 무시 | Null-Safe | 명시적 NULL 체크 + LogError |
| 3 | Message Handler 미등록 | Race | MessageHandlerCore 큐잉 |
| 5 | 중복 Input 제출 | 중복로직 | LockstepRunner에서 제거 |
| 7 | SimState 기본값 | Reset누락 | SYW_UnitSimState.Create() |
| 8 | Quaternion 드리프트 | Update()비틱 | 정수에서 재구성 |
| 9 | Resource Blocker 초기화 | Start()순서 | EnsureResourceBlockers() 3x |
| 11 | Construction FPS | Update()비틱 | Tick-based UpdateConstructionTick |
| 12 | Building NetworkId | Start()순서+Reset | ResetAllBuildingsForNetworkGame() |
| 13 | UI Train 우회 | UI우회 | NetworkGameAdapter.IssueTrain() |
| 14 | SafetyNet Time.frameCount | Update()비틱 | ProcessGameLogic에서 tick 파라미터 사용 (Time.frameCount 제거) |
| 15 | Gathering tick 미전달 | 커맨드 틱 전달 규칙 위반 | RegisterGatherer → TryOccupyResource → GatherResource → EnqueueGather → ApplyPendingRally 전 체인에 tick 파라미터 전파. 내부 GetCurrentTick() 제거. (100유닛 빌드멀티 검증, 2026-05-12) |
| 16 | 유닛 스폰이 ResetAllUnitsForNetworkGame 시점을 지나침 | Start()순서+Reset누락 | 모든 유닛 스폰은 GarrisonsRegistered 마킹(=Lockstep 시작 차단) 전에 완료돼야 함. TestSpawner 의 OnPostInitialize 자동 스폰/코루틴 대기 제거 → StageLoader.RegisterGarrisons 가 SpawnIfEnabled() 직접 호출. 증상: 한쪽만 lastAttackTick=NetworkId%cooldown 적용되고 다른쪽 0 → Tick 0 desync. (2026-05-27) |
| 17 | 건물 occlusion 적용/해제 불균형 | 중복로직(공유 카운트 리셋 비대칭) | `EnsureResourceBlockers` 의 `ResetAllOcclusionBlockers` 가 자원+건물 공유 `occlusionBlockerCount` 를 0으로 리셋하지만 자원 노드만 재적용 → 초기 건물 그림자 이동차단이 사라지고, 건물 파괴 시 `ReleaseOcclusionBlockers` 로 count<0 에러. Fix: `SYW_Building.ReapplyOcclusionBlockers()`(occlusionApplied 가드 우회) + `BuildingManager.ReapplyAllOcclusion()` → LockstepRunner 에서 EnsureResourceBlockers 직후 호출(자원 경로와 대칭). (2026-07-16) |
| 18 | AI 포함 대전에서 자동 Desync 검출 무력화 | 검출 기대치 과대계상 | `CheckForDesync` 의 `expectedPlayers=PlayerCount` 가 AI(IsNonPlayer)까지 카운트하는데 AI는 in-sim이라 해시 미전송 → `hashes.Count < expectedPlayers` 영구참 → 매 틱 early-return. AI 1명만 껴도(PC vs PC + AI 포함) 사람 PC 해시조차 비교 안 됨. Fix: `SYW_NetworkSession.HashParticipantCount`(=!IsNonPlayer, 관전자 포함) 신설 → `CheckForDesync` 가 이걸 사용. 참고: occlusion 차단 상태는 해시 미포함(HasResourceBlocker만 포함) — 비대칭 occlusion 버그 조기검출 원하면 별도 추가 필요. (2026-07-16) |
| 19 | 머신 간 float 이동으로 위치 발산 | 머신 간 float 비호환 | 레거시 float 이동경로(`MoveTowardsTarget`, `useMovementSimulator=false`)가 매 틱 `direction(정규화 sqrt)×dist` 를 float 월드좌표에 누적 → 에디터(Mono)↔빌드(IL2CPP)·다른 CPU 간 최하위 비트 발산 → 서브타일 위치(simPositionMM) 갈림. Fix: `useMovementSimulator` 를 const true(정수 `SYW_MovementSimulator` 경로) 고정 + 타일이동비용 정수화(`GetMovementCostPercent`). (2026-07-29) |
| 20 | 시작 즉시 desync (자원노드 가림 발산) | 공유/전역 랜덤 오염 | TWC 트리 변형 선택(`ObjectBuildLayer.GetRandomPrefabObject` → **전역 `UnityEngine.Random`**)이 클라마다 갈림 → 프리팹(Oak1/2/3)별 baked occlusion 상이 → `SYW_TileData.CanMove`(가림 이동차단) 발산 → A* 경로 발산 → 위치 desync. 원인: `Configuration.ExecuteBuildLayers` 는 시작 시 전역 랜덤 재시드하지만, **SYW_StageLoader 헬퍼 `ExecuteBuildLayersExcept/OfType` 가 `layer.ExecuteLayer` 직접 호출로 재시드 우회** → 런타임 2회 빌드+`WaitForStability` 프레임 사이 다른 소비자가 전역 랜덤 오염. Fix: `SYW_StageLoader.ReseedTwcRandom(config)`(=`UnityEngine.Random.InitState(globalRandomSeed)`)를 두 헬퍼 빌드 직전 호출(TWC 미수정). 참고: 추적 중 넣었던 occlusion 게이트/건물가림 흐름 변경은 오진(프레임경쟁) 기반이라 통과 후 원복. blocker 발산 조기검출용 `ComputeBlockerHash`는 매틱 전체맵 스캔 비용이라 메인 해시엔 미포함 — 진단 브레이크다운 `[Blockers]`/`[OccNodeDump]`(_fileLogging ON 또는 desync 시)로만 계산. 추적법: 게시판 HTML "Desync 추적 플레이북" 참조. (2026-07-30) |
| 21 | 시작 즉시 desync (본영 개수 발산) | Race Condition | 4클라 AIvAI 틱 0 에서 호스트만 해시 상이. 브레이크다운: `buildings=1 vs 0`, 건물 그림자 41칸 차이. TWC 산출물은 완전 일치(nodes=3618, res blocker, node 그림자). 원인: `SYW_StageLoader.BuildGarrisonEntries` 가 **세션 비관전자 수**로 본영 개수를 정하는데, 클라에 PlayerList 가 도착하기 전에 `RegisterGarrisons` 가 실행됨(호스트 1개 / 클라 0개). **2026-08-03 `BuildTwc` 3패스+2회 대기 → 1패스+1회 단축이 로드를 빠르게 만들어, 그전까지 우연히 목록 도착을 기다려주던 지연이 사라진 것** — 변경이 버그를 만든 게 아니라 기존 레이스를 드러냄. 구조적 구멍: `SYW_StageLoadStep` 6단계에 '세션 목록 확정'이 없어 `GarrisonsRegistered` 가 0개를 만들어도 조용히 통과. Fix: `WaitForSessionRoster()`(비관전자 수 5프레임 연속 동일+≥1, 타임아웃 10초 시 LogError 후 진행) + `LogGarrisonComposition()` 검출 로그. 대기가 프레임 기반이어도 되는 이유 = lockstep 시작 **전**이라 대기 '시간'이 아니라 결과 월드만 같으면 됨. 함께: 이력 #20 의 `ReseedTwcRandom` 등 구 TWC 헬퍼가 주석 처리된 채 죽어 있어 삭제 + 재시드 보장 사유 주석으로 대체. (2026-08-06) |
| 22 | 시작 즉시 desync (**오검출** — 자원 해시가 딕셔너리 키 집합에 의존) | 해시가 로컬 조회에 의존 | 4클라 틱 0 부터 4대 해시가 전부 상이한데 브레이크다운은 **틱 0~140 전 구간 비트 단위 완전 일치**(Random/hero/env/Blockers/OccNodeDump 2324줄/units=0·buildings=4·nodes=3618). 역산: 6개 쌍 모두 `hash_i ^ hash_j == rotl((i*PRIME1)^(j*PRIME1), 1)` 성립 → 다른 항은 **`playerId*PRIME1` 하나뿐**이고 그 뒤 회전 정확히 1회(=자원 루프의 `<<1` 하나. env 블록은 EnvironmentManager 가 null 이라 rotl2 미적용). 원인: 이력 없음 — 2026-08-10 추가한 자원 해시가 `PeekResources` 로 **등록된 pid 만** 훑는데, 자원 항목은 `EnsurePlayer` lazy-init 이고 그걸 처음 만드는 게 **로컬 UI**(`SYW_ResourcePanel.UpdateResources` 매 프레임 `GetResources(LocalPlayerId)`) → 각 기계에 자기 pid 키만 존재 → `pid` 항이 갈림. 시뮬 상태는 정상(미등록=초기값이라 값은 수렴). Fix: 해시를 **등록 여부 무관**으로 — 고정 범위 0~`MaxHashPlayerId` 를 건너뛰지 않고 `SYW_ResourceManager.ReadResources`(비생성 읽기, 미등록이면 initial)로 항상 섞음(회전 횟수도 고정). 함께 UI 7곳 + `ActivationEvaluator.HasResource` 를 `ReadResources` 로 교체(표시/판정 읽기가 시뮬 딕셔너리를 만들지 않게). 진단 보강: `[PlayerRes]` 에 `reg=` 등록 pid 집합 출력 — 이번엔 이게 없어서 해시 차이를 수치로 역산해야 했다. (2026-08-11) |
| 23 | **정수 이동 시뮬레이터가 꺼진 채 레거시 float 경로가 돌고 있었음** (= 이력 #19 무력화) | 결정론 가드가 초기화 순서로 무력화 | `useMovementSimulator` 는 `const true` 인데 실제 분기는 `useMovementSimulator && movementSimulator != null` 이다. `movementSimulator` 는 `InitializeSimState()` 안에서만 생성되고 그 함수는 첫 줄이 `if (unit == null) return;`, 재진입 조건은 `simState.moveSpeedMMPerSec == 0` 하나뿐 → **스폰 시 이속이 이미 캐시되면 영구 null** → 레거시 float `MoveTowardsTarget` 경로가 돈다(머신 간 서브타일 발산 = #19 의 원인). 발견 경로: Shift 루트 건너뛰기를 추적하다 "완료 통지 3곳 중 훅 없는 한 곳(레거시 `OnTileArrival`)에서만 통지가 나온다" 는 계측 결과로 역추적. Fix: `EnsureMovementSimulator()` 로 분리해 `UpdateMovement()` 경로 분기 **직전에 호출**(생성 지점 1곳으로 통일) + 레거시 경로 진입 계측 훅. 함께: 완료 처리가 3곳 복붙이고 레거시 사본에만 경유지 연속 이동이 빠져 있어 장거리 이동이 첫 경유지에서 "도착" 처리됐다 → `CompleteMovement()` 위임으로 통합. **미해결 desync T880 의 유력 후보.** 상세: `Docs/04_작업내역/2026-08/2026-08-21_이동명령_4대이슈_수정.md`. 🔴 **desync 테스트 대기** (2026-08-21) |

| 24 | **틱 0 desync — 월드 구성이 로컬 세션 딕셔너리에 의존 (= 이력 #21 재발)** | Race Condition | 4클라 판에서 호스트 `units/buildings=2/2` vs 클라 3대 `1/1`. 자원 노드(3618)·res blocker(7262)·Random 해시는 **완전 일치** → TWC/랜덤 무관. occ 차이 41칸 = 건물 1개분 그림자(파생). 원인: 본영 개수·진영이 각 클라의 `SYW_NetworkSession.Players` 에서 나오고, 이력 #21 의 `WaitForSessionRoster` 는 "로컬이 아는 비관전자 수가 5프레임 안정 + ≥1" 만 보므로 **정족수를 모른다** → PlayerList 미도착 클라는 '자기 1명' 으로 안정돼 통과. 4클라 판인데 호스트조차 2만 봤다. 같은 구멍이 `RegisterAIPlayers` 에도 있었다(누가 AI인지·난이도가 로컬 딕셔너리 → 클라가 **사람을 AI로 등록**해 AI 커맨드를 발행할 수 있다). Fix: `SYW_GameStartMessage` Key14~17 에 **참가자 명부**(playerId·faction·isAI·aiDifficulty) 를 실어 호스트 권위로 브로드캐스트 → `SYW_MatchRoster` 가 씬 로드 **전** 적용 → `BuildGarrisonEntries` / `RegisterAIPlayers` 가 명부만 사용(명부 없으면 기존 로컬 폴백, 오프라인 시작 경로는 `Clear()`). 대기(WaitForSessionRoster)는 명부가 있으면 즉시 통과 — 추측을 확정값으로 대체. 진단: desync 리포트에 `[Roster]`/`[Session]`/`[Garrison]` 3줄 추가(**빌드 테스트는 콘솔을 볼 수 없다** — 이번에 그래서 특정이 늦었다). ✅ **4클라 재테스트 통과**(해시 281샘플 틱0~5580 바이트 일치, 리포트 비어 있음) (2026-08-23) |

| 25 | **영웅 상태 해시가 딕셔너리 키 집합에 의존 (오검출)** | 해시가 로컬 조회에 의존 | `SYW_HeroStateManager.ComputeStateHash` 가 **등록된 playerId 만** 훑었다. `GetState` 는 lazy-create 라 시뮬 밖(UI/조건평가) 조회 하나가 키를 만든다 → 그 기계만 해시가 갈린다. **리플레이 검증이 잡아냈다**(1배속 재생 T320 발산): 진단 프로브가 `HeroHash 기대 1055 / 실제 17` 을 짚고, 역산 `1055 = 527 + (527+1)` 로 **playerId 1 의 빈 항목 1개**가 원인임이 확정. 영웅은 없고 **키만 있는 유령 항목**이었다(원본은 사람이 플레이해 UI 조회가 키를 만들고, 재생은 입력 차단으로 안 만듦). Fix: 이력 #22 와 같은 처방 — 고정 범위 `0~MaxHashPlayerId` 를 건너뛰지 않고 훑고, 조회는 `PeekState`(비생성)만 쓰며, 미등록 pid 는 `EmptyStateHash(pid)=Combine(17,pid)` 로 **'빈 상태와 같은 값'** 을 섞는다 → '미등록' 과 '등록됐지만 빈 상태' 가 같은 해시가 되어 키 집합이 무의미해진다. ⚠️ `SYW_PlayerHeroState.ComputeHash` 앞부분을 바꾸면 `EmptyStateHash` 도 같이 바꿀 것. ✅ **1배속 리플레이 재검증 통과**(해시 611/611 일치) (2026-08-25) |

| 26 | **팀(TeamId) 이 로컬 세션 딕셔너리에서 해석됨 (= 이력 #24 의 남은 구멍, Key 18)** | 월드 구성이 로컬 조회에 의존 | 이력 #24 로 본영/AI 는 명부 권위로 옮겼지만 `TeamId` 는 각 클라의 세션 딕셔너리에서 해석되고, 세션이 없으면 `ownerPlayerId` 로 폴백했다. 리플레이 재생(세션 없음)에서 **로비 2v2 판이 `팀 = 0,0,1,1` → `0,1,2,3`(전원 서로 적)** 으로 바뀌어 재생이 원리적으로 불가능했고, 같은 구멍이 멀티에도 있었다(아군 판정이 갈리면 전투가 갈린다). Fix: `SYW_GameStartMessage` `[Key(18)] RosterTeamIds` 신설 → `SYW_MatchRoster.ResolveTeamIdFor()` 단일 해석 함수(① 명부 → ② 세션 딕셔너리(구버전 호환) → ③ `ownerPlayerId`) → `SYW_Unit`/`SYW_Building` 의 복붙 2곳을 그 함수로 통합(패턴 P7). `NetworkGameAdapter.LocalPlayerTeamId` 도 같은 권위 사용. (2026-08-26) |
| 27 | **`SYW_Unit.Start()` 가 결정론 그리드 캐시를 렌더 좌표로 덮어씀** | Start()순서 + 렌더값이 시뮬에 유입 | `Start()` 의 `UpdateGridPosition()` 이 **`transform.position`(렌더 보간 좌표)** 에서 그리드를 만든다. 원 주석의 전제("Start() 시점에는 아직 Lockstep 이 아니므로")는 **씬 배치 유닛에만** 참이다 — 게임 중 생산된 유닛은 스폰 코드가 `SetGridPosition()` 으로 정확한 값을 넣은 **뒤** Unity 가 다음 프레임에 `Start()` 를 부르므로 그 값을 덮어쓴다. 렌더 좌표는 시뮬보다 뒤처지므로(실측 1배속 0.46타일 / 8배속 10타일) **한 칸 뒤 타일**이 되고, 무엇보다 **몇 번째 틱에 `Start()` 가 떨어지는지가 프레임 타이밍에 달려 있다.** 이 캐시는 시뮬이 읽는다(채집 탐색 원점 `SYW_GatheringContext.Position`, 적 탐색 원점 `GetNearestEnemyInRangeGrid`). Fix: 새 `GridSetCount` 로 판정 — 스폰 경로가 이미 썼으면(`!= 0`) 손대지 않고, 씬 배치 유닛(`== 0`)만 기존대로 정규화. 부수 효과로 이동 중 transform 스냅(시각적 튐)도 없어짐. 진단: `SetGridPosition(pos, GridSetSource)` 로 캐시 writer 8곳 태깅 → "어느 코드가 썼는지" 확정. (2026-08-25) |
| 28 | **결정론 상태의 초기화가 Unity `Start()` 에만 있어 생산 유닛의 첫 행동 틱이 프레임 경계에 종속 (3건 + HP)** | Start()순서 (신규 패턴 — #27 과 같은 뿌리) | 생산된 유닛은 **생산 틱부터** 틱 함수가 돌지만 `Start()` 는 다음 프레임 이후에 떨어진다. 그 사이 틱의 동작이 클라마다 갈린다. ① **전투 컨트롤러**: 내부 `unit` 이 `Start()` 에만 → `UpdateCombat` 첫 줄 `if (unit == null) return;` 로 **전투가 통째로 스킵**. 게다가 `lastTargetSearchTick = 0`(스태거 없음, `ResetForNetworkGame` 은 게임 시작 1회뿐)이라 `tick - 0 >= 10` 이 항상 참 → **`Start()` 직후 첫 틱에 무조건 탐색**. ② **채집 컨트롤러**: `context` 가 `Start()` 에만 → 채집 개시 틱이 프레임 종속. ③ **이동 컨트롤러**: `unitController` / `pathfindingManager` 가 `Start()` 에만인데 `InitializeForProduction` 에 빠져 있었다. `unitController` 는 `skipOccupancyCheck: IsGatheringRelated()` 로 **정수 이동 시뮬레이터에 직접 전달**되고(+도착 시 `TryAtomicOccupy` / `TryClaimGoal` / 교착 재시도 게이트, 총 5곳), `pathfindingManager` 는 A* 진입점 전부인데 null 이면 래퍼 2곳이 **조용히 `return null/false`** (일부 호출부는 지연 대입 → "어느 경로가 먼저 닿았는가" 에 따라 동작이 갈렸다). ④ `SYW_Unit.Start()` 가 무조건 `currentHP = unitData.maxHP` → **생산 직후 피격당한 피해를 되돌린다.** Fix: `InitializeForSpawn(unitRef, spawnTick)` 신설(전투=탐색·공격 스케줄을 `spawnTick − (NetworkId % 간격)` 으로 시딩 / 채집=context 생성) + `InitializeForDeterministicSpawn(unitRef, **spawnTick**)` 이 `CacheSubControllers` **이후** 호출 + `InitializeForProduction` 에서 `unitController`·`pathfindingManager` 바인드 + HP 는 **증가(피해 복구) 방향만** 차단(감소=레벨 HP clamp 은 기존 유지 — 넓히면 회귀한다, 아래 ⚠️). 확진: 리플레이 8배속 재생에서 매 틱 해시 CSV 로 **T1313 유닛 스폰 → T1314 발산**, 갈린 것은 그 유닛 하나(`Gather:MovingToResource`), 항목은 `UnitPosMMSum` 뿐. ⚠️ **HP 가드 회귀**: "생산 유닛이면 대입 전체 건너뛰기" 로 했더니 T8480 에서 `UnitHpSum +105`. `MaxHP` 는 `unitData.maxHP` 가 아니다(`_effectiveMaxHP`) — 영웅 스폰이 `SetUnitData`(base) → `ApplyEffectiveStats(healToFull)`(base 초과) → `Start()` 순서라 **기존 코드가 레벨 보너스 HP 를 base 로 깎고 있었고** 그 감소까지 사라졌다. ✅ **1배속·8배속 리플레이 통과.** 상세: `Docs/04_작업내역/2026-08/2026-08-26_리플레이_결정론추적_핸드오프.md` §6-B/§6-D (2026-08-29) |

| 30 | **틱 0 desync — 진형 섞기 시드가 클라 경로에만 누락** | 호스트 권위 값의 적용 지점이 한쪽에만 | 2클라 4AI 판에서 `hash_*.csv` **첫 줄부터** 불일치(`0,2D5D5441,4` vs `0,81CE425D,4`). 유닛 수는 같으니 진행 중 발산이 아니라 **초기 월드가 다르다**. 리포트 tick 0 BREAKDOWN 을 나란히 놓으니 **딱 한 줄** 차이 — `[Garrison] ... p4@(32,142) p5@(143,30)` vs `p4@(143,30) p5@(32,142)` (**p4·p5 주둔지 스왑**). 명부(`[Roster]`)는 양쪽 동일. 원인: 같은 날 들어간 **진형 섞기**(`SYW_SpawnAssignment`)의 `ApplySeedFromHost` 가 호스트 경로(`StartGame`)에만 있고 **클라 `HandleGameStart` 에 없었다** → 호스트는 시드로 Fisher-Yates 셔플 `[0,1,3,2]`, 클라는 시드가 없어 `EnsureAssigned` 가 **조용히 return** → 고정 배정 `[0,1,2,3]`. "p2·p3 는 같고 p4·p5 만 뒤바뀜" 과 정확히 일치. **셔플 로직 자체는 결정론이었다**(입력이 시드·슬롯 수뿐이고 둘 다 전 클라 동일) — 깨진 것은 시드가 한쪽에만 간 것. Fix: ① 클라 경로에 `SYW_SpawnAssignment.Clear()/ApplySeedFromHost(msg.RandomSeed)` 추가(명부·템포·스테이지와 **같은 자리 = 씬 로드 전**. 주둔지는 씬 로드 중에 만들어진다) ② `EnsureAssigned` 의 `if (!HasSeed) return;` 폴백에 **경고 추가**(슬롯 2개 이상일 때) — "구버전 호환" 이 아니라 무증상 발산이었다. ✅ **재테스트 통과**(2클라 779샘플 → **4클라 1878샘플 틱0~37540 약 31분** 바이트 일치, 4대 리포트 비어 있음). 상세: `Docs/03_문제해결/desync/2026-09-18_desync_시작위치배정_클라시드누락.md` (2026-09-18) |

### 호스트 권위 값 추가 체크리스트 (이력 #30)

새로 "호스트가 정해 전원이 따라야 하는 값" 을 추가할 때는 **아래를 전부 확인**한다.
하나라도 빠지면 틱 0 발산이고, 대개 **아무 로그도 안 남는다.**

- [ ] `SYW_GameStartMessage` 에 필드 추가 (`[Key(n)]` 번호 충돌 주의 — 어긋나면 조용히 다른 필드를 읽는다)
- [ ] **호스트 자신에게 적용** — `SYW_NetworkSession.StartGame`
- [ ] **클라 수신 시 적용** — `SYW_NetworkSession.HandleGameStart` ← **여기가 자주 빠진다**
- [ ] **리플레이 경로** — `SYW_ReplayBoot` (헤더에 기록/복원. 세션이 없으므로 폴백이 통하지 않는다)
- [ ] **오프라인 경로** — `SYW_GameSimulation` (로컬 시드로 계산 + 녹화 헤더에 실림)
- [ ] **데디 서버 방** — 값은 `BuildGameStartMessage` 에서 만든다(P2P 호스트 · 방장 공용). 방장은 `StartGameRequest` 로 보내고 서버는 대조·전달만 → **방장도 `HandleGameStart` 로 적용**. 따로 넣을 곳은 없지만, 값을 `BuildGameStartMessage` 밖에서 채우면 서버 방에서 빠진다
- [ ] 메시지 필드를 바꿨으면 `SYW_NetworkConst.PROTOCOL_VERSION` 올림 (서버가 같은 `SYW.Protocol` 을 링크한다 → 서버 재배포)
- [ ] 적용 시점이 **씬 로드 전**인가 (본영·시작 일꾼은 씬 로드 중에 스폰된다)
- [ ] 값이 없을 때의 폴백이 **다른 월드를 만드는가?** 만든다면 **반드시 경고를 남길 것**

> **자리 규칙 맵의 시작 자리 (2026-11-23, H3-GUNYOUNG)** — `RosterSlotIndex`(Key 19)를 실전 게임 시작에도 쓴다.
> 지금까지는 리플레이 헤더에만 실렸고, 이제 **자리 규칙 맵(카탈로그 `slotRules`)에서만** 호스트가 채워 보낸다.
> 호스트 `StartGame`(`SYW_SlotPlanner.PlanForHost`) · 클라 `HandleGameStart`(받은 배정 적용, 없으면 경고) · 리플레이(기존 그대로) · 오프라인(미적용).
> 데디 서버 방은 방장 클라가 같은 `BuildGameStartMessage` 안에서 `PlanForHost` 를 돌려 실어 보낸다 — 서버는 카탈로그를 읽지 않는다 (2026-11-24).
> 기존 셔플 맵은 이 칸이 비어 있어 이전과 같다. 설계: `Docs/02_시스템/맵_환경/군영전_자리설정_규칙AI_설계.md`
> **규칙 AI 자동 참가 (2026-11-24)** — 자리 규칙 맵이면 'AI 만' 자리 수만큼 `PlanSoloAutoAI` 가 AI 를 넣는다(`SYW_SlotPlanner.PlanSlotRuleAI`, 혼자 하는 판 자동 적 대신).
> P2P 는 호스트가 직접, 데디 방은 방장이 AI 슬롯 요청 → 명부로 전파되므로 새 적용 지점 없음. 오프라인 경로(모드 테스트 플레이)는 세션이 없어 **규칙 AI 가 생기지 않는다** — 로비를 거쳐 시험할 것.

> **슬롯 그룹 (2026-11-26, H3-GUNYOUNG-LOCK)** — 위 '자리 규칙' 은 이제 **그룹이 유일한 권위**다(옛 칸은 `SYW_SlotGroups.Resolve` 가 그룹으로 바꿔 읽음).
> 새 호스트 권위 값 `RosterSeatIndex`(Key 22, 참가자 → 그룹 자리) — 규칙 AI 판별(그룹 `aiKind`)이 쓴다.
> 호스트 `StartGame`(`PlanForHost` → `ApplySeatsFromHost`) · 클라 `HandleGameStart`(적용, 그룹 맵인데 없으면 `LogAlways`) · 리플레이(녹화 `LockstepRunner` 기록 · `ReplayBoot` 적용, 옛 판은 시작 위치로 되찾음) · 오프라인(미적용).
> 로비 'AI 고정' 자리 채움 = `SYW_SlotPlanner.PlanSeatAI`(옛 `PlanSlotRuleAI` 대체). 설계: `Docs/02_시스템/맵_환경/슬롯_고정_설계.md`

### #28 재발 탐색 단서 (같은 패턴을 더 찾을 때)

1. `Update*(tick)` 첫 줄이 `if (xxx == null) return;` 인 컨트롤러 — 그 `xxx` 가 `Start()` 에서만 세워지면 후보다
2. `InitializeForProduction` / `InitializeForSpawn` 이 세우지 **않는** `Start()` 전용 필드
3. `Start()` 가 **무조건 대입**하는 시뮬 상태(위치·HP·MP·쿨다운) — 스폰 경로가 이미 세웠다면 덮어쓰기다

**진단 판정 규칙 2개** (리플레이 검증 시 한 라운드를 아낀다):

- **1배속과 8배속이 "같은 값" 으로 발산하면 배속 문제가 아니라 코드 회귀다.** 배속에서만 갈리고 1배속이 통과하면 프레임 결합
- **발산 틱은 `persistentDataPath/DesyncLogs/hash_*.csv` 두 판을 tick 컬럼으로 diff** 하는 것이 가장 정확하다. 리플레이 리포트는 파일 체크포인트 간격(기본 20틱)으로만 검출한다 → 실측 T1320 이 실은 **T1314** 였고 그 6틱이 "스폰 다음 틱" 이라는 결정적 단서를 줬다

## 미해결 잠재 위험 (차후 cleanup)

다음 항목들은 현재 직접 desync 원인은 아니지만 결정론 모델 위반 패턴. 다음 cleanup 단계에서 정리.

| 위치 | 위험 | 영향 |
|------|------|------|
| ~~`SYW_HeroStateManager.ComputeStateHash`~~ | ✅ **해결됨 — 이력 #25** (2026-08-25). 예고대로 실제 발산했고 리플레이 검증이 잡아냈다. 고정 범위 스캔으로 키 집합 의존 제거 | — |
| ~~`SYW_ResearchManager.ComputeStateHash`~~ | ✅ **해소 — 함수 삭제** (2026-11-28 H3-REFAC R2a-1 r84723). 연구 해시는 `SYW_StateHasher` 가 맡는다 | — |
| ~~월드 구성이 **로컬 세션**에서 나오는 나머지 경로~~ | ✅ **해결됨 — 이력 #26** (2026-08-26). 팀(TeamId)까지 명부 권위(Key 18)로 이관. `SYW_MatchRoster.ResolveTeamIdFor()` 단일 해석 | — |
| 시뮬 영향 값의 `[SerializeField]` | 프리팹/씬에 직렬화된 값이 **시뮬레이션 결과를 바꾼다**. 실측: `alternativeSearchRadius` 코드 기본값 10 인데 **프리팹 15개 전부 30**(툴팁에 "★★★ 클라간 동일 필수" 라고 적혀 있었다). 2026-08-21 에 집결 반경 3종은 `SYW_PathfindingConst` 로 이관했으나 **같은 성격의 필드가 더 남아 있다** | 프리팹이 다른 빌드끼리 붙으면 코드가 같아도 결과가 갈린다. 코드만 읽으면 실제 값을 알 수 없다. → 시뮬 영향 값은 예외 없이 const 이관 |
| ~~**배속(SpeedMultiplier > 1x) 이 시뮬 결과를 바꾼다**~~ | ✅ **해결됨 — 이력 #28** (2026-08-29). 원인은 `Time.timeScale` 이 아니라 **프레임당 틱 수**였고, 그 값이 노출시킨 것은 컨트롤러 초기화의 `Start()` 프레임 종속이었다. 8배속 재생 = **7.5fps 클라이언트**(프레임당 틱 = 20/fps) 이므로 이것은 배속 전용 문제가 아니라 **저프레임 클라에서 나는 멀티 desync** 였다. 1배속·8배속 리플레이 통과. ⚠️ 여기 적혀 있던 기각 후보 중 **"`SYW_PathfindingManager` 미사용" 은 틀렸다** — `SYW_UnitMovementController` 가 A* 전부를 이 참조로 부른다(그게 원인 ③이었다). 나머지 기각 후보와 새로 기각한 11종은 핸드오프 §6-D-6 | 🔴 2x/4x·배속 전환은 미테스트 |
| ~~`SYW_ResourceNode.cs` lock~~ | ✅ **해소** (2026-05-13 — lock 제거, 2026-11-28 확인) | — |
| ~~`SYW_ResourceNode.cs` HashSet 순회~~ | ✅ **해소** (2026-05-13 — `HashSet<SYW_Unit>` 제거, 2026-11-28 확인) | — |
| ~~`SYW_GatheringResourceState.cs` float 간격~~ | ✅ **해소** — `gatherIntervalSeconds` · `RoundToInt` 변환이 코드에 없다 (2026-11-28 확인) | — |
| ~~`SYW_Building.cs` 지연 파괴~~ | ✅ **해소** — 즉시 파괴로 바뀜(`SYW_Building.cs` 주석 '이전: Destroy(gameObject, 0.5f)', 2026-11-28 확인) | — |
| 틱 파이프라인 경계 | AI(1.5단계)는 **같은 틱 3단계에서 스폰된 유닛을 못 본다**. 생산 주기가 AI 판단 주기의 배수면 스폰 틱과 판단 틱이 상시 겹침 | 생산 완료가 1틱만 밀려도 그 유닛의 첫 명령이 **한 주기(Hard=10틱)** 통째로 밀린다 → 사소한 발산이 크게 증폭되는 지점 |

### 해시 커버리지 (2026-08-10 확장)

`SYW_DesyncDetector.CalculateStateHash` 에 오래 비어 있던 두 칸을 채웠다. 둘 다 **"어긋나도 한참 뒤에 엉뚱한 곳에서 드러나는"** 값이었다.

| 추가 | 왜 필요했나 |
|------|------------|
| 플레이어 자원(식량/목재) | 자원은 *생산 개시 여부*를 가르는 입력인데 해시에 아예 없었다. 딕셔너리 순회(비결정론) 대신 **고정 id 범위(0~`MaxHashPlayerId`) + 부작용 없는 `SYW_ResourceManager.PeekResources`** 로 훑는다 (`GetResources` 는 `EnsurePlayer` 로 항목을 만들어 진단이 상태를 바꿔버린다) |
| 건물 작업 진행 틱 (`ActiveTaskElapsedTicks/RequiredTicks`) | `IsProducing`/`QueueCount` 만 있어서 생산이 1틱 어긋나도 **완료되는 순간까지** 해시가 같았다 |

함께: 유닛 생산 완료 시 `!SPAWN` 트레이스(`SYW_GatherTrace`) 기록 — "생산이 밀렸나 / AI가 안 봤나"를 로그만으로 가르기 위한 값.

### 해시 커버리지 (2026-08-23 — 통행성 맵이 사실상 편입됨)

계층적 경로탐색의 거친 블록 테이블 해시(`SYW_TileMap.NavTable.ComputeHash()`)를 메인 해시에 넣었다.
**이력 #20 이 남긴 숙제("전체-맵 blocker 스캔은 매 틱 비용이라 메인 해시에 못 넣는다")가 값싸게 풀렸다.**

- 비용: 블록 484개 × 2도메인 = **968바이트 순회** (기존 blocker 스캔은 29k 타일)
- 커버리지: 어떤 타일이든 통행성(`CanMove`)이 갈리면 그 블록의 `walkableCount`/`edgeMask` 가 달라진다
  → 자원/가림 blocker·건물·타일 타입 발산을 **발생 틱에** 검출
- 진단 라인: `[CoarseNav] hash=… blocks=… fullBuild=… blockRebuild=…`
  (`fullBuild` 는 전 클라 동일해야 하고 보통 1, `blockRebuild` 는 통행성 변경 누적 횟수)
- ⚠️ 테이블 재계산은 **틱 고정 지점 = Phase 1.2**(커맨드 적용 직후 / AI 판단·경로 탐색 직전)에서만.
  타일 쓰기 시점에는 dirty 만 찍는다 — 틱 중간에 테이블이 바뀌면 같은 틱 안의 경로 결과가 호출 순서에 따라 갈린다
- Phase 1.2 인 이유(2026-08-23 조정): 원래 Phase 2(경로 탐색 직전)였는데 그러면 **AI(1.5)가 같은 틱에서 낡은
  테이블**을 보고, 첫 틱에는 테이블이 아예 없어 AI 이동만 레거시 분할로 새어나갔다. `SetNavTableUpdater` 로 분리

### 해시 커버리지 (2026-12-09 — 연구 · 인구 상한, H3-REFAC 감사 1단계)

`SYW_StateHasher` 메인 해시에 **완료 연구 집합**과 **인구 상한**을 넣었다(자원 바로 뒤). 연구가 한쪽만 끝나면 공격력·해금이 갈리는데
지금까지는 한참 뒤 유닛 HP 로만 드러났다.

- 자원과 같은 규칙: 고정 범위 `0~MaxHashPlayerId` · **만들지 않는 읽기**(`SYW_ResearchManager.PeekState` · `SYW_PopulationManager.GetPopulationCap`) →
  상태가 없는 것과 빈 상태가 같은 값이다(패턴 #11 — 로컬 조회가 만든 빈 항목이 해시를 가르지 않는다)
- 완료 연구 집합 = **순서 무관 합**(`SYW_DeterministicHash.HashString` 합 + 개수) — HashSet 순회 순서와 무관 · 할당 없음
- 같이: 시뮬 경로의 `GetState(pid).IsCompleted` 7곳 → `IsResearchCompleted`(만들지 않음)
- 진단 라인: `[ResearchPop] P{n} cap=… research=N(목록) | After:…` (브레이크다운이 메인 해시와 같은 순서로 누적)
- ⚠️ **해시 형식이 바뀐다** — 이 변경 전 녹화한 리플레이는 첫 연구 완료 틱부터 체크포인트가 어긋난다(진단 로그 '재생 발산' 만, 재생 자체는 그대로).
  sim 변경과 같이 들어가 시뮬 지문이 이미 '다른 버전'(노랑)으로 표시한다
