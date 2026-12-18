# Lockstep 시스템 기술문서

> 작성일: 2026-02-21
> 대상: 프로그래머
> 상태: 현행 시스템 기준
> 관련 CLAUDE.md: `Assets/Scripts/Simulation/CLAUDE.md`, `Assets/Scripts/Network/CLAUDE.md`

---

## 목차

1. [시스템 개요](#1-시스템-개요)
2. [아키텍처](#2-아키텍처)
3. [핵심 클래스 레퍼런스](#3-핵심-클래스-레퍼런스)
4. [틱 처리 흐름](#4-틱-처리-흐름)
5. [커맨드 시스템](#5-커맨드-시스템)
6. [입력 동기화](#6-입력-동기화)
7. [결정론 보장 메커니즘](#7-결정론-보장-메커니즘)
8. [Desync 감지 시스템](#8-desync-감지-시스템)
9. [오프라인 모드](#9-오프라인-모드)
10. [초기화 순서](#10-초기화-순서)
11. [GC 최적화](#11-gc-최적화)
12. [새 커맨드 추가 가이드](#12-새-커맨드-추가-가이드)
13. [Desync 디버깅 가이드](#13-desync-디버깅-가이드)
14. [설계 결정 사항](#14-설계-결정-사항)
15. [알려진 Desync 패턴과 해결 이력](#15-알려진-desync-패턴과-해결-이력)

---

## 1. 시스템 개요

### 동기화 방식

**결정론적 Lockstep**: 모든 클라이언트가 동일한 입력을 동일한 순서로 실행하여 동일한 결과를 보장하는 P2P 동기화 방식.

- 게임 상태를 전송하지 않고 **입력 커맨드만** 전송
- 모든 클라이언트가 동일한 시뮬레이션을 독립적으로 실행
- 대역폭 사용 최소 (유닛 300개의 상태 전송 불필요)

### 핵심 파라미터

| 파라미터 | 값 | 설명 |
|---------|-----|------|
| 틱 레이트 | 20Hz (50ms) | 초당 시뮬레이션 스텝 수 |
| 입력 지연 | 3틱 (150ms) | 네트워크 지연 흡수 버퍼 |
| 최대 플레이어 | 8인 | 확장성 고려 |
| 직렬화 | MessagePack + LZ4 | 커맨드 직렬화 |
| 네트워크 | LiteNetLib (Reliable UDP) | P2P 통신 |
| 타임아웃 | 5초 | 입력 미도착 시 대기 한계 |

### 코드 분리 원칙

```
Pure C# 코어 (결정론적)          Unity 어댑터 (비결정론적)
─────────────────────────        ──────────────────────────
SYW_LockstepManagerCore          SYW_LockstepManager (MonoBehaviour)
SYW_LockstepRunnerCore           SYW_LockstepRunner  (MonoBehaviour)
SYW_InputBuffer                  SYW_GameTick        (MonoBehaviour)
SYW_CommandCollectorCore         SYW_GameSimulation   (MonoBehaviour)
SYW_CommandExecutorCore          SYW_NetworkGameAdapter (MonoBehaviour)
SYW_CommandSerializer
SYW_GameTickCore
```

모든 결정론적 로직은 **MonoBehaviour 의존 없는 Pure C# 클래스**로 구현되어 있으며, Unity 어댑터가 이를 래핑합니다.

---

## 2. 아키텍처

### 전체 데이터 흐름

```
┌──────────────────────────────────────────────────────────────┐
│                         UI Layer                              │
│   마우스/키보드 입력 → SYW_NetworkGameAdapter.IssueXxx()      │
└─────────┬──────────────────────────────────┬─────────────────┘
          │ (온라인)                          │ (오프라인)
          ▼                                  ▼
┌──────────────────────┐          ┌──────────────────────┐
│ SYW_CommandCollector │          │ ExecuteLocalXCommand │
│ - SetSelectedUnits() │          │ → 직접 게임상태 변경  │
│ - AddXxxCommand()    │          └──────────────────────┘
│ - FlushCommands()    │
└─────────┬────────────┘
          │ byte[] (직렬화된 커맨드)
          ▼
┌──────────────────────────────────────┐
│ SYW_LockstepManager                  │
│ - SubmitInput(byte[])                │
│ - InputBuffer에 저장                  │
│ - 네트워크 브로드캐스트               │
│ - 모든 플레이어 입력 대기             │
└─────────┬────────────────────────────┘
          │ (모든 입력 도착)
          ▼
┌──────────────────────────────────────┐
│ SYW_LockstepRunner.HandleTickExecute │
│                                      │
│ [1] ApplyCommands(tick, inputs)      │
│     → SYW_CommandExecutor            │
│     → ISYWCommandHandler.Execute()   │
│                                      │
│ [1.1] 환경 진행 (H3-DSa)              │
│     → 낮밤·날씨·침수·풍향 전 클라 계산│
│ [1.2] 통행 테이블(NavTable) 갱신      │
│ [1.5] AI 판단 + AI 커맨드 실행        │
│                                      │
│ [2] PathfindingProcessor(tick)       │
│     → A* 경로 계산                    │
│                                      │
│ [3] GameLogicUpdater(tick)           │
│                                      │
│ [4] SimulationAdvance()              │
│     → SYW_GameTick.AdvanceManually() │
│     → OnTick 이벤트                   │
│     → 유닛/건물/자원 업데이트         │
└─────────┬────────────────────────────┘
          │
          ▼
┌──────────────────────────────────────┐
│ SYW_DesyncDetector                   │
│ - CalculateStateHash()               │
│ - 호스트에 해시 전송                  │
│ - 호스트: 전체 플레이어 해시 비교     │
│ - 불일치 시 상세 리포트               │
└──────────────────────────────────────┘
```

### 레이어별 네임스페이스

| 레이어 | 네임스페이스 | 결정론 필수 |
|--------|-------------|:---------:|
| 시뮬레이션 코어 | `SevenYearsWar.Simulation.Network` | **YES** |
| 커맨드 시스템 | `SevenYearsWar.Simulation.Commands` | **YES** |
| 결정론 유틸 | `SevenYearsWar.Simulation.Deterministic` | **YES** |
| Unity 어댑터 | `SevenYearsWar.Network.Deterministic` | **YES** |
| 게임플레이 | `SevenYearsWar.Gameplay.*` | 주의 필요 |

---

## 3. 핵심 클래스 레퍼런스

### 3.1 SYW_LockstepManagerCore

**위치**: `Assets/Scripts/Simulation/Network/`
**역할**: Lockstep 동기화의 핵심 - 입력 수집과 틱 스케줄링

```csharp
// 주요 프로퍼티
int ExecutionTick;           // 현재 실행할 틱
int InputTick;               // 입력 수집 대상 틱 (= ExecutionTick + InputDelay)
int InputDelay;              // 입력 지연 (기본 3)
float InterpolationFactor;   // 보간 계수 (0~1)

// 주요 메서드
void Tick(float deltaTime, float currentTime)
    // 매 프레임 호출. 누적 시간으로 틱 처리 결정
    // 모든 플레이어 입력 도착 시 ExecuteTick()

void SubmitInput(byte[] commandData)
    // 로컬 입력 제출 → InputBuffer 저장 + 네트워크 전송

void ReceiveInput(int tick, int playerId, byte[] commandData, ...)
    // 원격 플레이어 입력 수신 → InputBuffer 저장

// 이벤트
Action<int> OnTickExecute;           // 틱 실행 시점
Action<int> OnInputRequired;         // 입력 수집 요청
Action<List<int>> OnWaitingForPlayers; // 대기 중인 플레이어 알림
Action OnTimeout;                    // 타임아웃 발생
```

### 3.2 SYW_LockstepRunnerCore

**위치**: `Assets/Scripts/Simulation/Network/`
**역할**: 틱 실행 오케스트레이션 - 정확한 실행 순서 보장

```csharp
// 콜백 의존성 주입
void SetCommandCollector(Func<byte[]>)         // 커맨드 수집
void SetCommandExecutor(Action<int,int,byte[]>) // 커맨드 실행
void SetPathfindingProcessor(Action<int>)       // 경로탐색 처리
void SetGameLogicUpdater(Action<int>)           // 게임 로직 업데이트
void SetSimulationAdvance(Action)               // 시뮬레이션 진행
void SetInputSubmitter(Action<byte[]>)          // 네트워크 입력 전송
```

**실행 순서가 중요한 이유**: 커맨드에서 이동 명령 → PathfindingQueue 추가 → A* 계산 → 경로 할당 → 유닛 이동. 이 순서가 바뀌면 한 틱 지연 발생.

### 3.3 SYW_InputBuffer

**위치**: `Assets/Scripts/Simulation/Network/`
**역할**: 틱별 플레이어 입력 저장소

```csharp
// 자료구조
Dictionary<int/*tick*/, Dictionary<int/*playerId*/, byte[]/*commandData*/>>

// 핵심 메서드
bool HasAllInputsForTick(int tick)        // 모든 플레이어 입력 도착 여부
Dictionary<int, byte[]> GetInputsForTick(int tick) // 특정 틱 전체 입력
void ClearUpToTick(int tick)              // 메모리 정리
List<int> GetMissingPlayers(int tick, List<int> allPlayerIds) // 미도착 플레이어
```

### 3.4 SYW_CommandCollectorCore / SYW_CommandCollector

**위치**: `Assets/Scripts/Simulation/Commands/`
**역할**: 플레이어 입력 → 커맨드 수집 → 직렬화

```csharp
// 유닛 선택 (결정론 보장을 위해 NetworkId 순 정렬)
void SetSelectedUnits(IEnumerable<int> unitIds)

// 커맨드 추가
void AddMoveCommand(float targetX, float targetZ, bool queued)
void AddAttackCommand(int targetNetworkId)
void AddStopCommand()
void AddBuildCommand(string buildingId, int gridX, int gridY)
void AddGatherCommand(int targetNodeId)
void AddReturnResourceCommand()
void AddTrainCommand(string unitId, int buildingNetworkId)

// 수집된 커맨드 직렬화 후 반환
byte[] FlushCommands()
```

### 3.5 SYW_CommandExecutorCore

**위치**: `Assets/Scripts/Simulation/Commands/`
**역할**: 직렬화된 커맨드 → 역직렬화 → 핸들러 실행

```csharp
// 핸들러 등록
void RegisterHandler(ISYWCommandHandler handler)

// 커맨드 실행
(int success, int failed) ExecuteCommands(int tick, int playerId, byte[] commandData)
    // 1. Deserialize
    // 2. PlayerId 검증
    // 3. handler.Execute(command, tick)
```

### 3.6 SYW_CommandSerializer

**위치**: `Assets/Scripts/Simulation/Commands/`
**역할**: MessagePack + LZ4 기반 커맨드 직렬화

```csharp
static byte[] Serialize(List<SYW_GameCommand> commands)
static List<SYW_GameCommand> Deserialize(byte[] data)
```

**좌표 인코딩 (Fixed Point)**:
```csharp
// 부동소수점 → 정수 변환 (3자리 소수점)
TargetX = (int)(worldX * 1000f);   // 12.345 → 12345
TargetZ = (int)(worldZ * 1000f);

// 정수 → 부동소수점 복원
(float x, float z) = (TargetX / 1000f, TargetZ / 1000f);
```

### 3.7 SYW_GameTickCore / SYW_GameTick

**위치**: `Assets/Scripts/Simulation/Network/` (Core), `Assets/Scripts/Network/Deterministic/` (Unity)
**역할**: 틱 카운터 및 틱 이벤트 관리

```csharp
// 프로퍼티
int CurrentTick;
float TickDelta;     // 0.05f (20Hz)
float TickRate;      // 20

// 틱은 락스텝만 진행한다 (자동 진행 없음)
void AdvanceTickManually()  // LockstepRunner가 직접 호출
void SetTick(int tick)      // 시작 틱 · 리플레이
void StopGame()             // 틱 0 으로

// 이벤트
Action<int> OnTick;        // 여기서 유닛 업데이트 등 실행
```

> 2026-12-09 (H3-REFAC): 프레임 시간으로 틱을 돌리던 자유 진행 경로 — `Tick(deltaTime)` 누적기 · `StartGame/Pause/Resume` ·
> `IsRunning` · `InterpolationFactor` · `OnPreTick/OnPostTick` · 초↔틱 변환 유틸 — 와 그것을 켜던 `SYW_GameSimulation.StartGame` 을 삭제했다.
> 호출처 0 이었고, 켜졌다면 락스텝과 이중으로 틱이 진행됐다. 렌더 보간 권위는 `SYW_LockstepManager.InterpolationFactor` 하나다.

### 3.8 SYW_GameSimulation

**위치**: `Assets/Scripts/Network/Deterministic/`
**역할**: 게임 시뮬레이션 통합 관리

```csharp
// 네트워크 게임 시작
void StartNetworkGame(uint seed, int startTick)
    // GameSeed 설정
    // DeterministicRandom 초기화
    // IsLockstepMode = true
    // Tick 초기화 (자동 진행 비활성)

// 시뮬레이션 진행
void AdvanceTick()
    // LockstepRunner에서 호출
    // → GameTick.AdvanceTickManually()

// 결정론적 랜덤
SYW_DeterministicRandom Random;
uint GameSeed;
```

### 3.9 SYW_NetworkGameAdapter

**위치**: `Assets/Scripts/Network/`
**역할**: UI ↔ Lockstep 중간 어댑터 + 오프라인/온라인 자동 전환

```csharp
// 커맨드 발행 (UI에서 호출)
void IssueMove(int[] unitIds, float targetX, float targetZ, bool queued)
void IssueAttack(int[] unitIds, int targetNetworkId)
void IssueStop(int[] unitIds)
void IssueBuild(int workerId, string buildingId, int gridX, int gridY)
void IssueGather(int[] unitIds, int nodeId)
void IssueReturnResource(int[] unitIds)
void IssueTrain(string unitId, int buildingNetworkId)

// 각 메서드 내부:
// if (!_isNetworkGame) → ExecuteLocalXxxCommand() (직접 실행)
// else → CommandCollector.AddXxxCommand() (Lockstep 경유)
```

### 3.10 SYW_DesyncDetector

**위치**: `Assets/Scripts/Network/Debug/`
**역할**: 클라이언트 간 상태 불일치 감지

```csharp
// Inspector 설정
bool _enabled;           // 활성화 여부
int _checkInterval;      // N틱마다 체크 (기본 1)
bool _verboseLogging;    // 상세 로그 (디버깅 시)

// 핵심 메서드
uint CalculateStateHash()       // 전체 게임 상태 해시
void SendStateHash(int tick, uint hash) // 호스트에 전송
void CheckForDesync(int tick)   // 호스트: 플레이어 간 비교
string BuildDetailedHashBreakdown(int tick) // 상세 리포트
```

---

## 4. 틱 처리 흐름

### 4.1 한 틱의 전체 실행 과정

```
LockstepManager.Tick(deltaTime) ← 매 Update()마다 호출
│
├── 누적 시간 += deltaTime
├── while (누적 시간 >= TickDelta)
│   │
│   ├── TryProcessTick()
│   │   ├── InputBuffer.HasAllInputsForTick(ExecutionTick)?
│   │   │   ├── NO → 대기 (OnWaitingForPlayers 이벤트)
│   │   │   │       타임아웃 5초 경과 시 → OnTimeout 이벤트
│   │   │   │
│   │   │   └── YES ↓
│   │   │
│   │   └── ExecuteTick()
│   │       │
│   │       ├── inputs = InputBuffer.GetInputsForTick(ExecutionTick)
│   │       │
│   │       ├── OnTickExecute(ExecutionTick)
│   │       │   └── LockstepRunner.HandleTickExecute()
│   │       │       │
│   │       │       ├── [1] ApplyCommands(tick, inputs)
│   │       │       │   ├── 플레이어 ID 정렬 (결정론)
│   │       │       │   └── foreach (playerId in sorted)
│   │       │       │       └── CommandExecutor.Execute(tick, playerId, data)
│   │       │       │           └── ISYWCommandHandler.Execute(command, tick)
│   │       │       │
│   │       │       ├── [2] PathfindingProcessor(tick)
│   │       │       │   └── PathfindingManager.ProcessQueue()
│   │       │       │       └── A* 경로 계산 → 유닛에 경로 할당
│   │       │       │
│   │       │       ├── [3] GameLogicUpdater(tick)
│   │       │       │
│   │       │       └── [4] SimulationAdvance()
│   │       │           └── GameSimulation.AdvanceTick()
│   │       │               └── GameTick.AdvanceTickManually()
│   │       │                   └── OnTick(tick)
│   │       │                       ├── UnitManager.UpdateAllUnits(tick)
│   │       │                       ├── BuildingManager.Update(tick)
│   │       │                       └── ResourceManager.Update(tick)
│   │       │
│   │       ├── InputBuffer.ClearUpToTick(...)  // 메모리 정리
│   │       │
│   │       ├── ExecutionTick++
│   │       │
│   │       └── OnInputRequired(InputTick)
│   │           └── 다음 틱의 입력 수집 및 제출
│   │
│   └── 누적 시간 -= TickDelta
│
└── (다음 프레임 대기)
```

### 4.2 실행 순서가 중요한 이유

```
[1] ApplyCommands → MoveCommandHandler → PathfindingQueue에 요청 추가
[2] PathfindingProcessor → A* 계산 → 유닛에 경로 할당
[3] (미사용)
[4] SimulationAdvance → OnTick → 유닛이 할당된 경로를 따라 이동

만약 [4]가 [2]보다 먼저 실행되면:
→ 유닛이 아직 경로가 없어서 이동 못함
→ 다음 틱에서야 이동 시작
→ 한 틱 지연 (클라이언트마다 타이밍 다르면 Desync)
```

---

## 5. 커맨드 시스템

### 5.1 커맨드 타입 목록

| 타입 | 클래스 | 핸들러 | 상태 |
|------|--------|--------|------|
| Move | `SYW_MoveCommand` | `SYW_MoveCommandHandler` | 완전 구현 |
| Attack | `SYW_AttackCommand` | `SYW_AttackCommandHandler` | 완전 구현 |
| Stop | `SYW_StopCommand` | `SYW_StopCommandHandler` | 완전 구현 |
| Build | `SYW_BuildCommand` | `SYW_BuildCommandHandler` | 완전 구현 |
| Gather | `SYW_GatherCommand` | `SYW_GatherCommandHandler` | 완전 구현 |
| ReturnResource | `SYW_ReturnResourceCommand` | `SYW_ReturnResourceCommandHandler` | 완전 구현 |
| Train | `SYW_TrainCommand` | `SYW_TrainCommandHandler` | Stub (TODO) |

### 5.2 커맨드 데이터 구조 (MessagePack Union)

```csharp
[MessagePackObject]
[Union(0, typeof(SYW_MoveCommand))]
[Union(1, typeof(SYW_StopCommand))]
[Union(2, typeof(SYW_AttackCommand))]
// ... 총 11개 타입
public abstract class SYW_GameCommand
{
    [Key(0)] public SYW_CommandType Type;
    [Key(1)] public int PlayerId;
    [Key(2)] public int[] UnitIds;
}
```

### 5.3 커맨드 흐름 예시: 이동 명령

```
1. 플레이어가 유닛 [5,7,9] 선택 후 맵 우클릭 (x=12.345, z=67.890)

2. UI → NetworkGameAdapter.IssueMove([5,7,9], 12.345f, 67.890f, false)

3. CommandCollector:
   SetSelectedUnits([5,7,9]) → 내부: [5,7,9].Sort() → [5,7,9]
   AddMoveCommand(12.345f, 67.890f, false)
   → SYW_MoveCommand {
       PlayerId: 2,
       UnitIds: [5,7,9],
       TargetX: 12345,    // (int)(12.345 * 1000)
       TargetZ: 67890,    // (int)(67.890 * 1000)
       IsQueued: false
     }

4. FlushCommands() → MessagePack 직렬화 + LZ4 압축 → byte[]

5. LockstepManager.SubmitInput(byte[])
   → InputBuffer[InputTick][localPlayerId] = byte[]
   → NetworkBroadcast(InputTick, localPlayerId, byte[])

6. (모든 플레이어 입력 도착 대기)

7. CommandExecutor.ExecuteCommands(tick, playerId, byte[])
   → Deserialize → SYW_MoveCommand
   → MoveCommandHandler.Execute(command, tick)
     → 유닛 5,7,9 각각 PathfindingQueue에 목표 추가
     → 이동 상태 설정

8. PathfindingProcessor → A* 계산 → 경로 할당

9. SimulationAdvance → OnTick → 유닛이 경로 따라 이동 시작
```

### 5.4 ISYWCommandHandler 인터페이스

```csharp
public interface ISYWCommandHandler
{
    SYW_CommandType HandledType { get; }
    void Execute(SYW_GameCommand command, int tick);
}
```

**핵심 규칙**: `Execute`에서 받은 `tick` 파라미터를 하위 시스템에 반드시 전달. 내부에서 `GetCurrentTick()` 재호출 금지 (타이밍 차이 → Desync).

---

## 6. 입력 동기화

### 6.1 Input Delay 메커니즘

```
InputDelay = 3틱

타임라인:
──────────────────────────────────────────────────
틱 10: ExecutionTick=10, InputTick=13
       → 플레이어는 13틱용 입력을 수집/전송
       → 10틱용 입력은 이미 모두 도착 → 실행

틱 11: ExecutionTick=11, InputTick=14
       → 14틱용 입력 수집/전송
       → 11틱용 입력 실행

...
──────────────────────────────────────────────────

플레이어 A (로컬):
  T=10: 13틱 입력 생성 → 즉시 InputBuffer에 저장 + 네트워크 전송

플레이어 B (원격):
  T=10: 13틱 입력 생성 → 네트워크 전송 → (네트워크 지연) → 수신

3틱 = 150ms 동안 네트워크 지연을 흡수
→ 대부분의 국내 네트워크(RTT < 100ms)에서 끊김 없음
```

### 6.2 대기 및 타임아웃

```csharp
// HasAllInputsForTick(ExecutionTick) == false 일 때:
// → 해당 틱 실행을 보류하고 대기
// → OnWaitingForPlayers 이벤트로 UI에 표시 가능
// → 5초 타임아웃 시 OnTimeout 이벤트

// 타임아웃 시 행동은 상위 레이어에서 결정
// (연결 끊김 처리, 자동 입력 생성 등)
```

### 6.3 플레이어 입력 순서 결정론

```csharp
// ApplyCommands에서 플레이어 ID를 정렬 후 실행
_sortedPlayerIdsCache.Clear();
foreach (var kvp in inputs)
    _sortedPlayerIdsCache.Add(kvp.Key);
_sortedPlayerIdsCache.Sort();  // [1, 2, 3] 순서 보장

// 모든 클라이언트가 동일한 순서로 커맨드 실행
foreach (int playerId in _sortedPlayerIdsCache)
    _commandExecutor(tick, playerId, inputs[playerId]);
```

---

## 7. 결정론 보장 메커니즘

### 7.1 금지 패턴 (Simulation 영역)

```csharp
// ❌ 절대 사용 금지
Time.time                          // 실시간 - 클라이언트마다 다름
Time.deltaTime                     // 프레임 시간 - 클라이언트마다 다름
DateTime.Now                       // 시스템 시간
Random.Range()                     // Unity Random - 비결정론적
Vector2Int.Distance()              // sqrt → 부동소수점 오차
Mathf.Sqrt()                       // 부동소수점 오차
transform.position 직접 비교        // 부동소수점 오차
```

### 7.2 필수 대체 패턴

```csharp
// ✅ 시간
SYW_GameSimulation.GetCurrentTick()           // 틱 기반 시간
SYW_GameSimulation.Instance.TickDelta         // 고정 0.05f

// ✅ 랜덤
SYW_DeterministicRandom.Instance.Range()      // 시드 기반, 모든 클라이언트 동일

// ✅ 거리
SYW_SimulationMath.GridDistanceSquared()      // 정수 기반, 오차 없음

// ✅ 정렬 — NetworkId(또는 좌표) tie-breaker 를 붙인 비교자로 List.Sort
//    (SYW_DeterministicSort 는 호출처 0 이라 2026-11-21 삭제, H3-REFAC)
```

### 7.3 결정론 보장 요소

| 요소 | 구현 방식 |
|------|----------|
| 틱 시간 | 고정 50ms (프레임레이트 무관) |
| 랜덤 | 공유 시드 기반 `SYW_DeterministicRandom` (Xorshift) |
| 좌표 | Fixed Point 인코딩 (float × 1000 → int) |
| 실행 순서 | 플레이어 ID 정렬, 유닛 NetworkId 정렬 |
| 거리 계산 | 정수 기반 GridDistanceSquared |
| 정렬 | 항상 tie-breaker 포함 (거리 같을 때 X → Y → NetworkId) |
| Dictionary 순회 | 반드시 정렬 후 순회 |

### 7.4 커맨드 tick 전달 규칙

```csharp
// ✅ 올바른 패턴: 커맨드 핸들러에서 받은 tick을 하위로 전달
public void Execute(SYW_GameCommand command, int tick)
{
    unitController.StartMove(targetPos, tick);  // tick 전달
}

// ❌ 잘못된 패턴: 내부에서 GetCurrentTick() 재호출
public void Execute(SYW_GameCommand command, int tick)
{
    int currentTick = SYW_GameSimulation.GetCurrentTick();  // Desync 위험!
    unitController.StartMove(targetPos, currentTick);
}
```

### 7.5 재귀 알림 방지 (협공/도움 요청)

```csharp
// 유닛 A가 공격받으면 근처 아군에게 도움 요청
// 아군 B가 반응하면서 또 다른 아군 C에게 요청 → 무한 재귀
// → skipNotification 파라미터로 방지

void SetAttackTarget(SYW_Unit target, int tick, bool skipNotification = false)
{
    // ...
    if (!skipNotification)
        NotifyAlliesOfAttack(target, tick);
}

void OnAllyAttacked(SYW_Unit enemy, int tick)
{
    SetAttackTarget(enemy, tick, skipNotification: true);  // 재귀 차단
}
```

---

## 8. Desync 감지 시스템

### 8.1 상태 해시 계산

매 N틱(기본 1)마다 전체 게임 상태의 해시를 계산합니다.

**해시에 포함되는 상태**:

| 카테고리 | 포함 항목 |
|---------|----------|
| 랜덤 | DeterministicRandom 내부 상태 |
| 유닛 위치 | GridPosition (X, Y), simPositionMM |
| 유닛 상태 | HP, IsAlive, IsDying, Faction, moveState |
| 전투 | AttackTarget.NetworkId, LastAttackTick |
| 채집 | GatheringState, CarriedFood, CarriedWood, TargetNodeId |
| 자원 노드 | NodeId, CurrentAmount, IsDepleted, WorkerCount |
| 건물 | NetworkId, HP, ProductionQueueCount, IsProducing |

**해시 알고리즘**: XOR + 소수 곱 + 비트 회전

```csharp
const uint PRIME1 = 73856093;
const uint PRIME2 = 19349663;
const uint PRIME3 = 83492791;

// 유닛별 해시 기여
hash ^= (uint)(unit.NetworkId * PRIME1);
hash ^= (uint)(gridPos.x * PRIME2);
hash ^= (uint)(gridPos.y * PRIME3);
hash ^= (uint)(unit.CurrentHP * PRIME1);
// ...
hash = (hash << 5) | (hash >> 27);  // 비트 회전
```

### 8.2 감지 프로세스

```
각 클라이언트:
  OnTickProcessed(tick)
  → CalculateStateHash() → uint hash
  → SendStateHash(tick, hash) → 호스트에 전송

호스트:
  모든 플레이어 해시 수신 시:
  → CheckForDesync(tick)
  → for (i) for (j) if hash[i] != hash[j] → Desync!
  → 모든 클라이언트에 Desync 메시지 브로드캐스트
  → BuildDetailedHashBreakdown(tick) → 상세 리포트
```

### 8.3 상세 리포트 예시

```
=== HASH BREAKDOWN at Tick 150 (LocalPlayer: 2) ===
[System] LockstepMode: True, SimTick: 150

[Random] Hash: 0x12345678

[Units] Count: 5
  [Unit 1] Pos(5,10) HP:50 State:Moving Path:[6,10]→[7,10]→...
           GatherState:None CarriedFood:0 CarriedWood:0
           AttackTarget:-1 LastAttackTick:-1
           Hash: 0x87654321

  [Unit 3] Pos(8,12) HP:100 State:Idle
           GatherState:Gathering CarriedFood:25 CarriedWood:0
           TargetNode:7
           Hash: 0x11223344

[Resources] Count: 3
  [Node 1] Pos(15,20) Amount:80 Depleted:False Workers:1

[Buildings] Count: 2
  [Building 2] Pos(20,25) HP:200 IsProducing:True Queue:2

[Final Hash] 0xDEADBEEF
```

### 8.4 Inspector 설정

| 설정 | 기본값 | 설명 |
|------|-------|------|
| `_enabled` | true | false면 해시 계산 스킵 |
| `_checkInterval` | 1 | N틱마다 체크 (성능과 정밀도 트레이드오프) |
| `_verboseLogging` | false | true: 매 틱 상세 로그 (디버깅용, 성능 저하) |

---

## 9. 오프라인 모드

### 9.1 오프라인 모드 판별

```csharp
// NetworkGameAdapter가 씬에 없으면 오프라인
// 또는 _isNetworkGame == false

SYW_NetworkGameAdapter adapter = SYW_NetworkGameAdapter.Instance;
if (adapter == null || !adapter.IsNetworkGame)
{
    // 오프라인 모드
}
```

### 9.2 필수 오프라인 Fallback 패턴

**모든 IssueX 메서드에 반드시 구현**:

```csharp
public void IssueMove(int[] unitIds, float targetX, float targetZ, bool queued)
{
    if (!_isNetworkGame)
    {
        ExecuteLocalMoveCommand(unitIds, targetX, targetZ, queued);
        return;  // 조기 반환
    }

    // 온라인: 커맨드 수집기 경유
    var collector = SYW_CommandCollector.Instance;
    if (collector != null)
    {
        collector.SetSelectedUnits(unitIds);
        collector.AddMoveCommand(targetX, targetZ, queued);
    }
}
```

### 9.3 현재 구현 상태

| Issue 메서드 | 온라인 | 오프라인 로컬 실행 |
|-------------|:-----:|:-----------------:|
| IssueMove | 완료 | TODO |
| IssueAttack | 완료 | TODO |
| IssueStop | 완료 | TODO |
| IssueBuild | 완료 | 완료 |
| IssueGather | 완료 | 완료 |
| IssueTrain | 완료 | TODO |
| IssueReturnResource | 완료 | 완료 |

---

## 10. 초기화 순서

네트워크 게임 시작 시 정확한 초기화 순서가 Desync 방지에 매우 중요합니다.

### 10.1 씬 로딩 → 게임 시작

```
1. NetworkSession.OnGameStarting
   → NetworkSceneManager.LoadGameScene()

2. Unity loads scene
   → 모든 MonoBehaviour.Awake() 실행

3. GameSceneController.Start()
   → InitializeGameRoutine() 대기

4. 전원(호스트 · 클라 · 방장 모두 같음) — 자기 씬이 준비되면:
   → LockstepRunner.StartGame()   (SYW_GameSceneController)
   → SceneReady 메시지 전송

5. SceneReady 는 아무도 기다리지 않는다 (2026-11-24 정정):
   → P2P 호스트는 받아서 세기만 한다 (HandleSceneReady)
   → 데디 서버 방은 서버가 무시한다
   → 틱이 맞는 것은 락스텝 입력 대기 덕분이다 (먼저 시작한 쪽은 입력이 올 때까지 멈춘다)

6. LockstepRunner
   → LockstepManager.StartLockstep()
   → 초기 틱 입력 제출
   → 게임 시작
```

### 10.2 주의사항

- `Start()` 실행 순서는 Unity가 보장하지 않음 → Singleton 초기화 순서 확인 필요
- 모든 엔티티에서 `ResetForNetworkGame()` 패턴 구현 필요
- ~~SceneReady 동기화 없이 StartGame 호출하면 Race Condition 발생~~ → 지금은 SceneReady 를 기다리지 않는다(위 5). 씬 로드 전 적용(명부 · 템포 · 시드)과 '자기 씬 준비 후 StartGame' 이 지켜야 할 순서다

---

## 11. GC 최적화

150:150 전투 (300유닛) 기준, 매 틱/프레임 핫패스에서 힙 할당 최소화가 필수입니다.

### 11.1 금지 패턴 (핫패스)

```csharp
// ❌ LINQ
allUnits.OrderBy(u => u.NetworkId).ToList()

// ❌ 매번 new 컬렉션
var list = new List<int>(dict.Keys);

// ❌ Sort 인라인 람다 (델리게이트 할당)
list.Sort((a, b) => a.Id.CompareTo(b.Id));

// ❌ 핫패스 Debug.Log + 문자열 보간
Debug.Log($"Unit {id} at ({x},{y})");
```

### 11.2 필수 대체 패턴

```csharp
// ✅ 캐시 리스트 재사용
private readonly List<SYW_Unit> _cache = new();
_cache.Clear();
_cache.AddRange(source);

// ✅ Sort 비교자 static readonly 캐시
private static readonly Comparison<SYW_Unit> _comparer =
    (a, b) => a.NetworkId.CompareTo(b.NetworkId);
list.Sort(_comparer);

// ✅ 조건부 로깅
if (SYW_DesyncDetector.EnableDesyncDebugLogs) Debug.Log(...);

// ✅ SYW_Unit 캐시 프로퍼티 (GetComponent 금지)
unit.Controller              // SYW_UnitController
unit.MovementController      // SYW_UnitMovementController
unit.CombatController        // SYW_UnitCombatController
unit.GatheringController     // SYW_UnitResourceGatheringController
```

### 11.3 주요 최적화 적용 이력

| 클래스 | 최적화 | 효과 |
|--------|--------|------|
| `SYW_LockstepRunnerCore` | sortedPlayerIds 캐시 | 매 틱 new List 제거 |
| `SYW_InputBuffer` | ticksToRemove 캐시 | 매 틱 new List 제거 |
| `SYW_DesyncDetector` | 캐시 리스트 + static 비교자 | LINQ 제거, Sort 할당 제거 |
| `SYW_AStarCore` | closedSet/neighborsCache 필드화 | 경로탐색마다 new 제거 |
| `SYW_PathfindingQueue` | Sort 람다 static 캐시 | 델리게이트 할당 제거 |
| `SYW_Unit` | 컴포넌트 캐시 4종 | GetComponent 1200회/틱 제거 |
| `SYW_CommandExecutorCore` | StringBuilder + Debug.Log 제거 | 매 커맨드 힙 할당 제거 |

---

## 12. 새 커맨드 추가 가이드

### 12.1 파일 수정 순서

```
1. SYW_GameCommand.cs
   → 새 커맨드 데이터 클래스 추가 ([MessagePackObject])
   → Union 번호 등록

2. SYW_XxxCommandHandler.cs
   → ISYWCommandHandler 구현
   → Execute(command, tick) 구현

3. SYW_CommandCollectorCore.cs
   → AddXxxCommand() 메서드 추가

4. SYW_CommandCollector.cs
   → MonoBehaviour 래퍼 메서드 추가

5. SYW_CommandExecutorCore.cs 또는 초기화 코드
   → RegisterHandler(new SYW_XxxCommandHandler(...))

6. SYW_NetworkGameAdapter.cs
   → IssueXxx() + ExecuteLocalXxxCommand() 구현
   → 오프라인 fallback 반드시 포함

7. UI 코드
   → adapter.IssueXxx() 호출로 변경
   → 절대 컨트롤러 직접 호출 금지
```

### 12.2 결정론적 안전 체크리스트

새 핸들러 작성 시 모든 항목 확인:

- [ ] `Time.time` / `Time.deltaTime` / `DateTime.Now` 미사용
- [ ] `Random.Range()` 대신 `SYW_DeterministicRandom` 사용
- [ ] `Vector2Int.Distance()` 대신 `GridDistanceSquared()` 사용
- [ ] 정렬 시 tie-breaker 포함 (거리 같을 때 X → Y → NetworkId)
- [ ] 커맨드 `tick` 파라미터를 하위 시스템에 전달
- [ ] Dictionary/HashSet 순회 시 정렬 후 순회
- [ ] 재귀 알림 방지 (`skipNotification` 패턴)
- [ ] LINQ 사용 금지 (핫패스)
- [ ] new List/Dictionary 금지 (필드 캐시 재사용)
- [ ] 조건부 Debug.Log (`EnableDesyncDebugLogs`)
- [ ] Sort 람다 static readonly 캐시
- [ ] `SYW_Unit` 캐시 프로퍼티 사용 (GetComponent 금지)

### 12.3 DesyncDetector 해시 업데이트

새 상태가 추가되면 해시 계산에 반영 필요:
- `CalculateStateHash()` 에 해당 상태 추가
- `BuildDetailedHashBreakdown()` 에 상세 출력 추가

---

## 13. Desync 디버깅 가이드

### 13.1 단계별 디버깅 절차

**Step 1: DesyncDetector 동작 확인**
```
콘솔에서 순서대로 확인:
1. [DesyncDetector] 초기화 완료
2. [DesyncDetector] LockstepRunner 이벤트 구독 완료
3. [DesyncDetector] MessageHandler 등록 완료
4. [DesyncDetector] 첫 해시 계산 - Tick:3, Hash:XXXXXXXX

4번 미출력 → 컴포넌트 비활성
3번 미출력 → 네트워크 메시지 수신 불가
2번 미출력 → 해시 계산 자체 안 됨
```

**Step 2: Verbose 로그 활성화**
```
Inspector에서 _verboseLogging = true
→ 매 틱 [Hash] T{tick} P{player} H:{hash} 출력
→ 정확히 어느 틱에서 해시가 갈라지는지 확인
```

**Step 3: 상세 리포트 분석**
```
Desync 발생 시 자동 출력:
=== DESYNC DIFFERENCES at Tick 150 ===
[Unit 3] *** MISMATCH ***
  Player 0: Grid:(10,20) HP:100 Gather:MovingToResource Node:5
  Player 1: Grid:(12,18) HP:100 Gather:Searching Node:-1
```

**Step 4: 원인 분류**

| 차이 항목 | 가능한 원인 | 조치 |
|----------|-----------|------|
| Grid 위치 | 이동 로직 비결정론 | transform.position 사용 확인 |
| GatherState | 자원 탐색 비결정론 | FindNearest에서 정렬/tie-breaker 확인 |
| HP | 전투 데미지 비결정론 | DeterministicRandom 확인 |
| Faction | 초기화 순서 문제 | 유닛 생성 순서 확인 |
| AttackTarget | 타겟 선택 비결정론 | 최근접 적 탐색 정렬 확인 |

### 13.2 자주 발생하는 Desync 패턴 (우선순위순)

| 순위 | 패턴 | 해결책 |
|:----:|------|-------|
| 1 | Start() 비결정론적 순서 | Singleton 초기화 확인, ResetForNetworkGame() |
| 2 | UI → Lockstep 우회 | 반드시 NetworkGameAdapter 경유 |
| 3 | Update() 비틱 로직 | UpdateTick()으로 이동, 정수 기반 재구성 |
| 4 | ResetForNetworkGame 누락 | 모든 엔티티에서 네트워크 초기화 구현 |
| 5 | Race Condition | 메시지 핸들러 큐잉, SceneReady 동기화 |
| 6 | Null-Safe 무시 | `?.` 대신 명시적 NULL 체크 + LogError |
| 7 | 중복 로직 | 한 곳에서만 초기화 |

---

## 14. 설계 결정 사항

### 14.1 기술 선택

| 항목 | 결정 | 대안 | 선택 이유 |
|------|------|------|----------|
| 네트워크 | LiteNetLib (Reliable UDP) | TCP 직접 구현 | 검증된 라이브러리, NAT Punch 내장 |
| 직렬화 | MessagePack + LZ4 | MemoryPack, BinaryWriter | 안정적, 모든 Unity 버전 지원, LZ4 압축 |
| 틱 레이트 | 20Hz (50ms) | 10Hz, 30Hz | 스타크래프트 LAN(TR24)과 유사, 반응성 양호 |
| 입력 지연 | 3틱 (150ms) | 2틱, 5틱 | 국내 네트워크 커버, 동적 조절 가능 |
| 좌표 인코딩 | float × 1000 → int | 고정소수점 라이브러리 | 단순하고 충분한 정밀도 |
| 동기화 방식 | Lockstep (P2P) | Server Authority | RTS 장르 특성상 입력만 전송 → 대역폭 절약 |

### 14.2 NAT 연결 전략

```
1순위: 직접 연결 (IP 직접 입력)
2순위: NAT Hole Punching (LiteNetLib NatPunchModule)
3순위: 릴레이 서버 (Fallback)
```

- NAT Punch 서버: 별도 C# Console 프로그램 (공인 IP 필요)
- 릴레이 서버: 선택사항 (모든 패킷 중계, 트래픽 비용 발생)

### 14.3 레퍼런스

| 게임 | 틱 레이트 | 입력 지연 | 체감 지연 |
|------|----------|----------|----------|
| 스타크래프트 (LAN) | TR24 (42ms) | 2~6턴 | 125~208ms |
| 스타크래프트 (배틀넷) | TR8 (125ms) | 2~6턴 | 375~625ms |
| 에이지 오브 엠파이어 | 가변 | 가변 | 250ms 이하 권장 |
| **본 프로젝트** | **20Hz (50ms)** | **3틱** | **~150ms** |

---

## 15. 알려진 Desync 패턴과 해결 이력

### 해결된 문제들 (13건)

| # | 문제 | 패턴 | 해결 방법 |
|---|------|------|----------|
| 1 | Scene Loading 전 StartGame 호출 | Start()순서 | SceneReady 동기화 추가 |
| 2 | Null-Safe Operator 미사용 | Null-Safe무시 | 명시적 NULL 체크 + LogError |
| 3 | Message Handler 미등록 | Race Condition | 등록 타이밍 보장 |
| 4 | 중복 Input 제출 | 중복로직 | 중복 체크 추가 |
| 5 | SimState 기본값 | Reset누락 | ResetForNetworkGame() 구현 |
| 6 | Quaternion 드리프트 | Update()비틱 | 틱 기반 회전 처리 |
| 7 | Resource Blocker 초기화 | Start()순서 | 초기화 순서 보장 |
| 8 | Construction FPS | Update()비틱 | 건설 진행을 틱 기반으로 변경 |
| 9 | Building NetworkId | Start()순서+Reset | 네트워크 게임 시 재할당 |
| 10 | UI Train 우회 | UI우회 | NetworkGameAdapter 경유 |
| 11 | 채집 상태 비결정론 | 정렬미적용 | FindNearest에 tie-breaker 추가 |
| 12 | 협공 알림 무한 재귀 | 재귀호출 | skipNotification 파라미터 |
| 13 | 경로탐색 실행 순서 | 실행순서 | LockstepRunner 명시적 순서 보장 |

### 미완성 항목

| 우선순위 | 항목 | 설명 |
|:-------:|------|------|
| 높음 | CommandPanel Stop/Attack 어댑터 경유 | 직접 호출 → Desync |
| 중간 | AttackMove/Patrol/HoldPosition 커맨드 | 네트워크 미지원 |
| 중간 | 오프라인 Move/Attack/Stop 로컬 실행 | 오프라인 기능 불가 |
| 낮음 | TrainCommandHandler 완성 | 생산 시스템 미완성 |

---

## 부록: 파일 위치 요약

### Simulation (Pure C#, 결정론적)

```
Assets/Scripts/Simulation/
├── Network/
│   ├── SYW_LockstepManagerCore.cs    # Lockstep 핵심
│   ├── SYW_LockstepRunnerCore.cs     # 틱 실행 오케스트레이션
│   ├── SYW_InputBuffer.cs            # 입력 버퍼
│   ├── SYW_GameTickCore.cs           # 틱 카운터
│   └── CLAUDE.md
│
├── Commands/
│   ├── SYW_GameCommand.cs            # 커맨드 데이터 클래스
│   ├── SYW_CommandSerializer.cs      # MessagePack 직렬화
│   ├── SYW_CommandCollectorCore.cs   # 커맨드 수집
│   ├── SYW_CommandExecutorCore.cs    # 커맨드 실행
│   ├── ISYWCommandHandler.cs         # 핸들러 인터페이스
│   └── Handlers/
│       ├── SYW_MoveCommandHandler.cs
│       ├── SYW_AttackCommandHandler.cs
│       ├── SYW_StopCommandHandler.cs
│       ├── SYW_BuildCommandHandler.cs
│       ├── SYW_GatherCommandHandler.cs
│       ├── SYW_ReturnResourceCommandHandler.cs
│       └── SYW_TrainCommandHandler.cs
│
├── Deterministic/
│   ├── SYW_DeterministicRandom.cs    # 시드 기반 랜덤
│   └── SYW_SimulationMath.cs         # 정수 기반 수학
│
└── CLAUDE.md                         # 결정론 규칙
```

### Network (Unity 어댑터)

```
Assets/Scripts/Network/
├── Deterministic/
│   ├── SYW_GameSimulation.cs         # 시뮬레이션 관리자
│   └── SYW_GameTick.cs               # Unity 틱 어댑터
│
├── SYW_NetworkGameAdapter.cs         # 오프라인/온라인 전환
├── SYW_LockstepManager.cs            # MonoBehaviour 래퍼
├── SYW_LockstepRunner.cs             # MonoBehaviour 래퍼
├── SYW_CommandCollector.cs           # MonoBehaviour 래퍼
│
├── Debug/
│   └── SYW_DesyncDetector.cs         # Desync 감지
│
└── CLAUDE.md                         # 네트워크 규칙
```
