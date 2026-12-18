# Network - Lockstep & Desync 규칙

## Initialization Order

1. NetworkSession.OnGameStarting → NetworkSceneManager.LoadGameScene()
2. Unity loads scene → All MonoBehaviour.Awake()
3. GameSceneController.Start() → InitializeGameRoutine() waits
4. **전원(호스트·클라·방장)**: 자기 씬이 준비되면 `SYW_GameSceneController` 가 직접 LockstepRunner.StartGame() → SceneReady 송신
5. SceneReady 는 **아무도 기다리지 않는다** — P2P 호스트는 세기만 하고(죽은 집계), 데디 서버는 무시한다 (2026-11-24 확인). 시작 틱 정렬은 락스텝 입력 대기가 맡는다
6. LockstepRunner → LockstepManager.StartLockstep() → initial Tick inputs

### Files to Check for Timing Issues
- Scene: SYW_NetworkSceneManager.cs, SYW_GameSceneController.cs
- Singletons: Any MonoBehaviour (check Awake timing)
- Messages: SYW_MessageHandler.cs registration timing

---

## Desync 패턴 히트 카운트 (디버깅 우선순위)

Desync 발생 시 **카운트 높은 순서대로** 체크.

| 순위 | 히트 | 패턴 | 체크 방법 |
|------|------|------|-----------|
| 1 | **7** | **Start() 비결정론적 순서** | Singleton 초기화, NetworkId 할당, 타일맵 리셋 시점 확인. ⭐ **생산 유닛은 이게 상시 열린 창이다** — 생산 틱부터 틱 함수가 도는데 `Start()` 는 다음 프레임 이후다. `Update*(tick)` 첫 줄이 `if (xxx == null) return;` 인 컨트롤러 / `Start()` 가 무조건 대입하는 시뮬 상태(위치·HP)를 볼 것 (이력 #27·#28) |
| 2 | 3 | **Update() 비틱 로직** | Update()/ProcessGameLogic에서 Time.frameCount/deltaTime 사용, 정수 재구성 누락 |
| 3 | 3 | **ResetForNetworkGame 누락** | 엔티티 초기 상태 불일치 (SimState, 생산큐 잔존). 스폰이 ResetAllUnitsForNetworkGame 시점 이후면 리셋 누락 → 스폰은 GarrisonsRegistered 마킹 전 완료 필수 |
| 4 | 2 | **UI → Lockstep 우회** | UI에서 게임 상태 직접 변경 여부 (가장 먼저!) |
| 5 | 3 | **Race Condition** | 메시지 핸들러 미등록, 초기화 순서 타이밍, **월드 생성이 세션 상태에 의존** |
| 6 | 1 | **Null-Safe 무시** | `?.` 연산자가 초기화 실패를 숨김 |
| 7 | 1 | **중복 로직** | 같은 초기화를 2곳에서 실행 |
| 8 | 1 | **공유/전역 랜덤 오염** | `UnityEngine.Random`(전역 static)을 sim에 영향 주는 경로가 사용 + 프레임/다른 소비자가 사이에 소비 → 결과 발산. 특히 ThirdParty(TWC) 절차생성이 전역 랜덤 사용 시. → sim은 `SYW_DeterministicRandom`, 부득이 전역 랜덤 경로면 소비 직전 고정 시드 재시드 |
| 9 | 1 | **머신 간 float 비호환** | 같은 코드라도 Mono(에디터)↔IL2CPP(빌드) 또는 다른 CPU에서 float 최하위 비트가 달라 누적 발산(이동 서브타일 위치 등). → 이동/위치 등 sim 경로는 정수/고정소수점(정수 시뮬레이터) |
| 10 | 1 | **설정 SO 불일치 (코드는 동일)** | 시뮬 수치를 담은 SO 가 빌드에 구워지므로 '에디터 호스트 + 구형 빌드 클라' 조합에서 값만 어긋난다. 코드를 아무리 봐도 안 나온다. → 전역 템포는 호스트 권위 브로드캐스트로 막았다(아래 § 전역 템포). **새로 추가하는 시뮬 영향 SO 도 반드시 같은 경로를 태울 것** |
| 11 | 2 | **해시가 로컬 조회에 의존 (오검출)** | 값은 같은데 **해시 대상 집합**이 기계마다 다름. lazy-init 컬렉션을 "존재하는 것만" 훑으면, 로컬 UI 한 번 조회가 그 기계에만 항목을 만들어 집합이 갈린다. → 해시는 **고정 범위 + 미등록도 기본값으로 항상 섞기**(건너뛰기 금지, 회전 횟수도 고정), 표시용 읽기는 항목을 만들지 않는 API 사용 |
| 12 | 1 | **결정론 가드가 초기화 순서로 조용히 무력화** | `const` 로 고정한 결정론 경로가 실제로는 `const && obj != null` 로 분기하는데, 그 `obj` 가 초기화 순서 때문에 null 로 남아 **레거시 폴백 경로가 돈다**. 코드를 읽으면 "고정됨" 으로 보여 절대 안 나온다. → 폴백이 존재하는 결정론 분기는 **폴백 진입을 계측**하거나, 생성을 "쓰는 시점 보장" 으로 옮길 것 |
| 13 | **2** | **호스트 권위 값의 적용 지점이 한쪽에만** | 호스트가 브로드캐스트하는 값(명부·템포·스테이지·**시작 위치 시드**)은 적용 지점이 **네 곳**이다 — 호스트 자신(`StartGame`) · 클라 수신(`HandleGameStart`, 데디 서버 방은 방장 포함 전원) · 리플레이 · 오프라인. 한쪽에만 넣으면 **틱 0부터 다른 월드**가 된다. 게다가 대개 "값이 없으면 기존 동작" 폴백이 붙어 있어 **로그 한 줄 없이** 갈린다. 체크: `SYW_NetworkSession` 에서 `ApplyFromHost` 류 호출을 **라이브 두 자리 모두** grep + 아래 § 호스트 권위 값 추가 체크리스트 (이력 #30) |
| 14 | 1 | **입력 정족수를 '개수' 로 판정** | 락스텝이 "드라이버 전원의 입력이 왔는가" 를 **ID 대조가 아니라 개수 비교**로 하면, **드라이버가 아닌 참가자(관전자)가 보낸 입력이 정족수를 채워** 진짜 드라이버를 건너뛰고 틱이 실행된다. 그 드라이버가 발행한 커맨드는 그 클라에서 영영 적용되지 않는다. → 관전자가 한 명이라도 있는 모든 대전이 영향권. 체크: `HasAllInputsForTick` 이 `Count >= PlayerCount` 인지 (이력 #29) |

### 히트 카운트 규칙
- 새 Desync가 기존 패턴 → 히트+1, 재정렬
- 새 패턴 → 테이블에 추가 (히트=1)

---

## Desync 패턴 — 한 줄 규칙

> 코드 예시 · 증상 · 인과 · 사고 경위 전문 → [Desync_패턴_상세_및_해결_이력.md](../../../Docs/02_시스템/네트워크/Desync_패턴_상세_및_해결_이력.md) — desync 를 조사하거나 아래 패턴을 고칠 때 읽는다

- **P1 UI 우회** — UI 는 `NetworkGameAdapter.IssueXxx()` → CommandCollector → Lockstep → CommandHandler 만. 직접 `controller.Stop()`·`unit.Attack()` 금지 (`Assets/Scripts/UI/CLAUDE.md`)
- **P2 Start() 순서** — lockstep 시작 전 `ResetForNetworkGame()` 으로 재초기화. ⭐ **게임 중 생산 유닛**은 이게 안 걸린다 → 시뮬이 읽는 상태는 **스폰 시점**(`InitializeForProduction` / `InitializeForDeterministicSpawn` / `InitializeForSpawn`)에 확정하고 `Start()` 는 덮어쓰지 않게 가드 (`GridSetCount != 0` 등). ⚠️ 가드를 넓히면 `Start()` 가 하던 다른 일(HP 레벨 clamp)까지 사라져 회귀한다
- **P3 Update() 비틱** — lockstep 중 `Update()` 는 시각만, 시뮬은 `UpdateTick(int tick)`. float 위치·회전은 정수에서 재구성
- **P4 Reset 누락** — 모든 시뮬 엔티티에 `ResetForNetworkGame()`, 초기값은 `SYW_UnitSimState.Create()` 같은 팩토리로. 스폰은 `GarrisonsRegistered` 마킹 전에 끝낸다
- **P5 Race** — 미등록 메시지는 큐잉. **월드 구성(본영 수·AI·팀)은 로컬 세션 딕셔너리가 아니라 호스트 권위 명부(`SYW_MatchRoster`)로**
- **P6 Null-Safe** — 시뮬 경로에서 `?.` 로 초기화 실패를 숨기지 않는다 → 명시적 null 체크 + `LogError`
- **P7 중복 로직** — 같은 초기화·완료 처리는 한 곳에서만 (복붙 사본 하나만 고쳐 생긴 사고 다수)
- **P8 생명주기 = 프레임 결합** — 결정론 상태의 등록·해제를 `Start()`/`OnDestroy()` 에 맡기지 않는다. **`Destroy(x)` 앞에 매니저 등록 해제**(정답 형태 = `SYW_BuildingManager.DestroyBuilding`). 배속에서만 틀리면 이 패턴, 1배속과 8배속이 같은 값으로 발산하면 코드 회귀
- **P13 정족수** — "입력이 다 왔는가" 는 개수가 아니라 **드라이버 ID 대조**(`SYW_InputBuffer.SetDrivers`). 관전자 입력이 정족수를 채우면 드라이버 커맨드가 영영 미적용
- **해시** — 로컬 조회(lazy-init)에 기대지 않는다: 고정 범위 `0~MaxHashPlayerId` 를 건너뛰지 않고, 비생성 읽기(`Peek*`/`Read*`)만, 미등록도 기본값으로 섞는다. 통행 테이블 재계산은 **틱 고정 지점(Phase 1.2)** 에서만. `SYW_EnvironmentState.Default` 해시는 정확히 0 — '매니저 없음' 으로 오독 금지

---

## Desync 조사 실무

- **로그 위치** `%USERPROFILE%/AppData/LocalLow/REDGINKGOGAMES/SevenYearsWar_Remake/DesyncLogs` (옛 `NDREAM*` 아님). `DesyncHash` 트레이스가 꺼져 있으면 파일이 **아예 안 생긴다**(기본 OFF · 배포 빌드도 OFF). 데디 서버 방은 `_host` 파일이 없다(야간은 `Rename-MasterAsHost`)
- **읽기** — 두 판 `hash_*.csv` 를 tick 으로 diff → 첫 갈린 틱. **tick 0 부터 다르면 초기 월드**(스폰·명부·시드) 문제. 어느 필드인지는 `report_*.log` 의 `HASH BREAKDOWN`
- **리플레이 한계** — 재생은 AI 판단을 돌리지 않는다 → **AI 변경은 리플레이로 검증 불가**(같은 리플레이 2회 재생 = AI 뺀 sim 격리 검증). 검증용 녹화는 1배속으로. sim 을 바꾼 뒤 이전 리플레이가 발산하는 것은 정상
- RTT 가 입력 지연 예산을 넘으면 **멈칫**이지 desync 가 아니다 — 추적 전에 RTT 부터 (§ 전송 계층)

---

## 리플레이 버전 (H3-REPLAYVER, 2026-11-13)

- 이전 판이 **확실히 다르게 재생되는** sim 변경이면 `SYW_ReplayConst.REPLAY_VERSION` 을 올리고 그 상수 주석의 이력 표에 한 줄:
  커맨드 직렬화·의미 · `SYW_GameStartMessage`·시작 배정·맵 로드 순서 · 전투 공식·이동/경로 규칙·결정론 랜덤 순서 · 동봉 밖 SO(Balance 등)·맵 전체 영향 · desync 수정
- **애매하면 올리지 않는다** — 시뮬 지문이 이미 노랑('다른 버전')으로 떨어뜨린다. 올리면 그 전 판은 유저가 다시 볼 수 없다
- 유닛·건물·자원 노드·연구 **SO 수치**는 녹화에 동봉돼 올리지 않는다. 단 그 SO 의 **필드 이름**을 바꾸면 이전 판 값이 안 맞는다 → sim 에 닿으면 올림. 이 4개 폴더에 다른 타입 SO 를 두지 않는다
- `REPLAY_VERSION` 은 **표시·게이트 전용** — sim 분기에 넣지 않는다. 에디터에서 재생 중엔 데이터 SO 를 편집·저장하지 않는다
- **구간 이동 스냅샷에 장면 매니저를 더할 때** = `ISYW_SnapshotManager` 를 단다 — 네임스페이스·이름 규칙으로 고르지 않는다(12-09). 쓰기·읽기 순서가 바뀌면 `snapshot_order_dump.py` + `SYW_ReplaySnapshotFile.FORMAT` 판단

> 표시 3단계 · 변경 종류별 표 · 체크리스트 전문 → [리플레이_버전_규칙.md](../../../Docs/02_시스템/네트워크/리플레이_버전_규칙.md) — `REPLAY_VERSION` 을 올릴지 판단할 때 읽는다

---

## 해결 이력

desync 해결 이력 #1~#30 · #28 재발 탐색 단서 · 미해결 잠재 위험 · 해시 커버리지 → [Desync_패턴_상세_및_해결_이력.md](../../../Docs/02_시스템/네트워크/Desync_패턴_상세_및_해결_이력.md)
새 desync 를 고치면 **그 문서 표에 한 줄** 추가하고 위 히트 카운트를 갱신한다.

### 호스트 권위 값 추가 체크리스트 (이력 #30)

호스트가 정해 전원이 따라야 하는 값을 새로 추가할 때 — 하나라도 빠지면 틱 0 발산이고 대개 로그가 없다.
- `SYW_GameStartMessage` 필드 추가(`[Key(n)]` 충돌 주의) → 값은 `BuildGameStartMessage` 안에서 채운다(P2P 호스트·데디 방장 공용)
- 적용 4곳: 호스트 `StartGame` · **클라 `HandleGameStart`(자주 빠짐, 데디 방은 방장 포함 전원)** · 리플레이 `SYW_ReplayBoot` · 오프라인 `SYW_GameSimulation` — **씬 로드 전**
- 메시지 필드를 바꿨으면 `SYW_NetworkConst.PROTOCOL_VERSION` 올림(서버 재배포) · 값이 없을 때 다른 월드를 만드는 폴백은 **반드시 경고**(`LogAlways`)
> 전문 · 자리 규칙/슬롯 그룹(Key 19·22) 적용 지점 메모 → 위 문서 § 호스트 권위 값 추가 체크리스트

### 미해결 잠재 위험

- **시뮬 영향 값의 `[SerializeField]`** — 프리팹 값이 시뮬 결과를 바꾼다(실측: 코드 10 · 프리팹 15개 전부 30). 시뮬 영향 값은 예외 없이 const 로 이관
- **틱 파이프라인 경계** — AI(1.5단계)는 같은 틱 3단계에서 스폰된 유닛을 못 본다. 생산 완료가 1틱 밀리면 첫 명령이 AI 주기 하나만큼 밀려 발산이 증폭된다

---

## 전역 템포 (호스트 권위, 2026-08-21)

- `SYW_TempoConfig` / `SYW_GameTempo` 는 **틱 내용 자체**(이속·공속·사거리·생산·건설·연구 배율 + 시작 일꾼 수)를 바꾼다. 로비 배속(`SpeedMultiplier`, 재생 페이싱)과 혼동 금지
- 호스트 SO 값을 `SYW_GameStartMessage` Key 6~13 에 실어 `HandleGameStart` → `SYW_GameTempo.ApplyFromHost` — **씬 로드 전**(시작 일꾼이 씬 로드 중 스폰)
- 클라 로컬 SO 는 덮지 않는다(그 판에만 적용) · `HasTempoOverride=false` 면 로컬 유지 + 경고 · 적용 값은 항상 로그
- **새로 추가하는 시뮬 영향 SO 도 같은 경로**를 태운다 (히트 #10)
> 경로도 · 남은 한계 → [네트워크_구조_메모.md](../../../Docs/02_시스템/네트워크/네트워크_구조_메모.md)

## 데디 서버 방 (H3-DSc L1, 2026-11-24)

- 서버(`Server/SYW.DedicatedServer` + `SYW_ServerRoom`)는 sim 을 돌리지 않는다 — **대조·중계만**. 방장이 `BuildGameStartMessage` 로 만든 GameStart 를 서버가 대조해 방장 포함 전원에 보낸다 → 적용 지점은 `HandleGameStart` 하나
- 방장(`IsRoomMaster`)은 로비 설정·AI 슬롯·시작을 서버 요청으로 보낸다. 로비 UI 권한 = `CanManageLobby` · P2P 호스트 PlayerId = `SYW_NetworkSession.P2PHostPlayerId` 한 곳 · 연결 방식 = `ConnectionKind` 하나
> 방장 승계 · 중계 · desync 대조 · L2 · 클라 흐름(D12·D13) → [네트워크_구조_메모.md](../../../Docs/02_시스템/네트워크/네트워크_구조_메모.md) · [데디_서버_프로그램_및_방_동작.md](../../../Docs/02_시스템/네트워크/데디_서버_프로그램_및_방_동작.md) · `Docs/02_시스템/네트워크/Dedicated_Server_착수_기획_일정.md`

## 전송 계층 이원화 (2026-09-12)

- 내부·에디터 = LiteNetLib(IP), 스팀 배포 = Steam SDR. 분기는 `SYW_NetworkManager.EnsureTransport` / `ResolveTransportMode` 두 곳만 — **상위에 `if (isSteam)` 금지**
- ⚠️ **`peerId` 를 sim(해시·정렬·상태)에 넣지 않는다** · 이탈 판정 타임아웃은 `SYW_TransportConfig` 로 어댑터 간 같게
- RTT 가 입력 지연 예산(inputDelay 3 = 150ms)을 넘으면 전원 대기 = **멈칫이지 desync 아님**. `NetPeer.Ping` 은 편도 → `RoundTripTime` 사용
> 선택 순위표 · 링크 계측(R-9) → [네트워크_구조_메모.md](../../../Docs/02_시스템/네트워크/네트워크_구조_메모.md)

---

## Confirmed NOT Desync Sources

CongestionHeatmapManager, A*, Y-distance, Projectile (Lockstep 모드 시각 전용), Unit order, BlockedTiles

⚠️ ResourceNode 는 이전에 안전 목록에 있었으나 §15 케이스로 비결정론 확인 — 잔존 위험 (위 표 참조).

## 캐시/풀 · 디버그 로그

- 핫패스(매 틱·매 프레임)에서 `new` 컬렉션 금지 → 필드 캐시 + `Clear()` 재사용 (`SYW_DesyncDetector`, `SYW_LockstepRunnerCore.sortedPlayerIds` 예시는 [네트워크_구조_메모.md](../../../Docs/02_시스템/네트워크/네트워크_구조_메모.md) · `Docs/02_시스템/엔진_도구/규칙/GC_최적화_패턴.md`)
- 새 디버그 출력은 `SYW_DebugFlags` 등록 필수(루트 `CLAUDE.md` § 디버그 출력 통제). `SYW_DesyncDetector` 의 `_fileLogging` / `_screenOverlay` / `_alertOnDesync` 도 인스펙터가 아니라 플래그다
