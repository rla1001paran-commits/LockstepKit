# LockstepKit — 엔진 비의존 C# RTS 락스텝 키트

차기 RTS 개발 시 핵심 멀티플레이·결정론·서버·리플레이 기반을 바로 재활용할 수 있도록, 기존 게임 종속 코드와 Unity 의존성을 제거하고 순수 C#(`.NET`) 독립 키트로 재구성한 프로젝트입니다.

## 핵심 특징

- **엔진 비의존 Pure C# 코어 (`netstandard2.1`)**: Unity, Godot(C#), MonoGame, 순수 `.NET` 헤드리스 환경 어디든 그대로 참조 가능
- **결정론적 Lockstep 엔진**: 20Hz 고정 틱, 입력 지연 버퍼(기본 3틱 = 150ms), 드라이버 ID 기반 정족수 판정, 캐치업 상한
- **등록식 시뮬레이션 월드**: `ISimSystem` + `SimulationWorld`로 유닛·건물·길찾기·전투 등 새 RTS 시스템을 등록해 일괄 틱·해시·스냅샷·Desync 리포트 처리
- **범용 RTS 커맨드 + 확장 슬롯**: `MessagePack + LZ4` 직렬화, 기본 RTS 커맨드 17종 + `CustomCommand(subType, payload)`
- **중계 전용 데디 서버 & 방 배정기 (`.NET 10`)**: 시뮬레이션 없이 로비·릴레이 번들·Desync 해시 대조·HMAC-SHA256 입장 토큰(`JoinToken`) 처리
- **리플레이 & 무손실 델타 스냅샷**: 사람/AI 2-스트림 리플레이 녹화·재생, 스냅샷 공유 참조 보존(`SnapshotWriter`/`SnapshotReader`), 델타 압축(`SnapshotDelta`), 누락 필드 감사(`SnapshotCoverage`)
- **오프라인 빌드 지원**: `Libs/`에 `LiteNetLib 1.3.5`와 `MessagePack 3.1.4` DLL 동봉

---

## 폴더 및 솔루션 구성

```text
LockstepKit.sln
├─ src/                                  ★ 순수 C# 라이브러리 (netstandard2.1, Unity 비의존)
│  ├─ LockstepKit.Core/                  Int2/Int3/Vec3/Quat, KitLog, ServiceLocator, Snapshot 직렬화/감사
│  ├─ LockstepKit.Protocol/              메시지 정의/직렬화, MessageHandlerCore, ITransport/LiteNetLib, ServerRoom, JoinToken
│  ├─ LockstepKit.Simulation/            ISimSystem, SimulationWorld, LockstepManagerCore/RunnerCore, InputBuffer, 결정론 수학/난수/해시, 범용 커맨드
│  └─ LockstepKit.Replay/                ReplayData, ReplayRecorderCore, ReplayPlayerCore, SnapshotDelta, ReplaySnapshotFile
├─ Server/                               데디 서버 & 방 배정기 & 서버 테스트 (.NET 10)
│  ├─ LockstepKit.DedicatedServer/       1 프로세스 = 1 방 중계 데디 서버
│  ├─ LockstepKit.RoomAllocator/         HTTP 방 배정기 (포트 풀·프로세스 회수·토큰 발급)
│  └─ Tests/                             LockstepKit.AllocTest · GuardTest · LoadTest
├─ samples/
│  └─ LockstepKit.Playtest/              Windows 2D RTS 렌더뷰 플레이테스트 앱 (WinForms, 2클라 해시 모니터·AI·리플레이)
├─ tests/
│  └─ LockstepKit.Tests/                 헤드리스 검증 스위트 (단위 테스트 + 2클라 미니 RTS 락스텝 & 리플레이 Desync 0)
├─ Optional/
│  └─ Steam/                             선택적 Steamworks.NET 연동 참고 모듈 (솔루션 기본 빌드 제외)
├─ Docs/                                 설계 및 운영 기술문서 (Lockstep 기술문서, Desync 핵심 규칙, 해결 이력)
├─ BuildTools/NightDesync/               야간 무인 Desync 파이프라인 템플릿 스크립트
└─ Libs/                                 오프라인 참조 DLL (LiteNetLib, MessagePack)
```

---

## 빌드 및 실행

### 전체 솔루션 빌드
```powershell
dotnet build LockstepKit.sln
```

### Windows 2D 렌더뷰 플레이테스트 실행
```powershell
dotnet run --project samples/LockstepKit.Playtest/LockstepKit.Playtest.csproj
```
- 좌클릭/드래그로 유닛 선택, 우클릭 이동/공격, `A`+클릭 어택땅, `1/2/3` 유닛 생산, `H` 회복, 상단에서 실시간 `P1 Hash == P2 Hash (Desync 0)` 확인 및 즉시 **리플레이 재생** 가능

### 헤드리스 통합 검증 실행 (Unity 불필요)
```powershell
dotnet run --project tests/LockstepKit.Tests/LockstepKit.Tests.csproj
```
검증 항목 (7종):
1. 결정론 정수 수학(`SimulationMath`, `Int2`) & FNV-1a 해시(`DeterministicHash`)
2. `DeterministicRandom` 재현성 & 스냅샷 복원/시드 불일치 차단
3. 범용 RTS 커맨드 18종(확장 `CustomCommand` 포함) MessagePack+LZ4 왕복 직렬화
4. `SnapshotWriter`/`SnapshotReader` 공유 리스트 참조 보존 & `SnapshotCoverage` 누락 감사
5. `SnapshotDelta` 무손실 인코딩/디코딩 & `ReplaySnapshotFile` 파일 꼬리 왕복
6. `JoinToken` HMAC-SHA256 발급·검증(만료·위조·방 불일치)
7. `ServerRoom` + 2개 헤드리스 RTS 클라이언트 120틱(6초) 락스텝 실행 → **매 틱 상태 해시 100% 일치(Desync 0)** + 리플레이 녹화/오프라인 재생 완전 일치

### 데디 서버 & 방 배정기 실행
```powershell
# 데디 서버 단독 실행
dotnet run --project Server/LockstepKit.DedicatedServer/LockstepKit.DedicatedServer.csproj -- -port 7777

# 방 배정기 실행 (로컬 dev 인증 모드)
dotnet run --project Server/LockstepKit.RoomAllocator/LockstepKit.RoomAllocator.csproj -- -listen http://0.0.0.0:7700 -ports 7800-7899 -auth dev
```

> **타겟 프레임워크 참고**: 코어 라이브러리(`src/*`)는 `netstandard2.1`, 실행/서버/테스트 프로젝트는 로컬 SDK에 맞춰 `net10.0`으로 설정되어 있습니다. `.NET 8` 배포 환경에 올릴 경우 실행 프로젝트의 `<TargetFramework>`만 `net8.0`으로 변경해 빌드하면 됩니다.

---

## 새 RTS 조립 가이드

`tests/LockstepKit.Tests/MiniRtsSimulation.cs`가 최소 구현 예시입니다.

1. **시뮬레이션 시스템 등록**: 유닛·건물·자원·길찾기·전투 등 각 시스템을 `ISimSystem`으로 구현하고 `SimulationWorld.RegisterSystem()`에 등록합니다. (`Order` 오름차순으로 틱 실행, 상태 해시, 스냅샷, Desync 리포트 자동 통합)
2. **커맨드 핸들러 등록**: `CommandHandlerBase<T>`를 구현해 `CommandExecutorCore.RegisterHandler()`에 등록합니다. 기본 RTS 커맨드 외의 고유 명령은 `CustomCommand`로 바로 확장할 수 있습니다.
3. **전송 계층 연결**: `LiteNetLibTransport`(IP/데디 서버), `Optional/Steam/SteamTransport`(Steam SDR), 또는 테스트용 `InMemoryTransport` 중 원하는 `ITransport` 구현을 주입합니다.
4. **렌더러 분리 원칙**: 시뮬레이션은 `Int2`/`Int3`(정수·mm 단위)와 `DeterministicRandom`만 사용하고, Unity/Godot 등의 렌더 계층은 `SimulationWorld` 상태를 읽기 전용으로 보간 표시합니다.

---

## 참고 문서 (`Docs/`)

- [Lockstep_시스템_기술문서.md](Docs/Lockstep_시스템_기술문서.md) — 틱 파이프라인, 입력 동기화, GC 최적화, 설계 원칙
- [Desync_핵심_규칙.md](Docs/Desync_핵심_규칙.md) — Desync 패턴 우선순위 체크리스트 및 호스트 권위 규칙
- [Desync_패턴_상세_및_해결_이력.md](Docs/Desync_패턴_상세_및_해결_이력.md) — 실전 Desync 사례별 원인 및 해결 이력
