using MessagePack;
using LockstepKit.Protocol.Messages;

namespace LockstepKit.Replay
{
    /// <summary>
    /// 리플레이 파일 포맷 정의 (Pure C# — MonoBehaviour 의존 없음).
    ///
    /// 설계 근거는 <c>Docs/02_시스템/네트워크/리플레이_시스템_설계.md</c> (v2.0).
    ///
    /// 핵심 아이디어 — 리플레이는 영상이 아니라 <b>악보</b>다:
    ///   결정론적 Lockstep 이라 "시드 + 틱별 커맨드"만 있으면 같은 시뮬레이션이 같은 결과를 재생한다.
    ///   그래서 틱 0 의 월드 스냅샷이 필요 없다 (LockstepRunner.InitializeGameState 가 결정론적으로 리셋).
    ///
    /// ⚠️ 왜 <c>Simulation/Replay/</c> 가 아니라 <c>Network/Replay/</c> 인가:
    ///   이 클래스는 헤더로 <see cref="GameStartMessage"/>(= LockstepKit.Network.Core) 를 품는다.
    ///   Simulation 에 두면 Simulation → Network.Core 참조가 늘어나는데, 그 방향은 이미 순환이다
    ///   (Simulation/Network/MessageHandlerCore ↔ Network/Core/MessageHandler).
    ///   ML 외부참조 계획이 그 순환을 "진짜 장애물"로 지목했으므로 리플레이로 더 얹지 않는다.
    ///   Network 는 이미 전 레이어를 참조하므로 여기 두면 신규 namespace 엣지가 0 이다.
    /// </summary>
    [MessagePackObject]
    public class ReplayData
    {
        // ─────────────────────────────────────────────────────────────
        //  버전 · 신원
        // ─────────────────────────────────────────────────────────────

        /// <summary>
        /// 포맷 구조 버전. 구조가 바뀌면 <see cref="ReplayConst.FORMAT_VERSION"/> 을 올린다.
        /// 불일치 파일은 재생하지 않는다 (차후 마이그레이션 툴이 이 값을 보고 변환).
        /// </summary>
        [Key(0)]
        public int FormatVersion { get; set; }

        /// <summary>
        /// 빌드 식별자. "같은 빌드인가" 판정용.
        ///
        /// 왜 필요한가 — 시뮬레이션 <b>코드</b>가 바뀌면 같은 커맨드가 다른 결과를 낸다.
        /// 데미지 공식 전환(2026-08-04 뺄셈 → 퍼센트 감쇄) 하나로 모든 전투 결과가 바뀐다.
        /// 파일 가공으로 보정할 수 없으므로(입력은 있고 출력이 달라지는 역문제) 거부하는 게 정답이다.
        /// </summary>
        [Key(1)]
        public string BuildId { get; set; }

        /// <summary>
        /// 시뮬 영향 SO 값의 지문(FNV-1a). 빌드가 같아도 데이터가 다르면 잡는다
        /// (에디터에서 SO 수치만 고친 경우가 실제로 흔하다).
        ///
        /// ⚠️ 지문은 "같으면 안전"을 보장하지 <b>않는다</b> — 컴파일 상수(SimulationConst 등)와
        ///   씬 SerializeField(PathfindingQueue.maxPathfindsPerTick 등)는 지문에 들어가지 않는다.
        ///   "다르면 확실히 위험"만 알려주는 장치다.
        /// </summary>
        [Key(2)]
        public string DataFingerprint { get; set; }

        /// <summary>스테이지 식별자 (<c>StageData.StageId</c>). 재생 시 어느 맵을 로드할지.</summary>
        [Key(3)]
        public string StageId { get; set; }

        /// <summary>녹화 시각(Unix 초). 목록 정렬·표시용 — 시뮬레이션과 무관.</summary>
        [Key(4)]
        public long RecordedAtUnixSec { get; set; }

        // ─────────────────────────────────────────────────────────────
        //  초기 상태 권위
        // ─────────────────────────────────────────────────────────────

        /// <summary>
        /// 게임 시작 메시지 <b>구조체째</b>. 시드·틱레이트·InputDelay·배속·전역 템포(Key6~13)·
        /// 참가자 명부(Key14~17)가 전부 여기 있다 = 이게 리플레이 헤더다.
        ///
        /// 필드를 개별로 풀어쓰지 않는 이유: 이 구조체는 계속 커진다.
        ///   템포 6노브+시작일꾼(2026-08-21), 참가자 명부(2026-08-23)가 그렇게 추가됐다.
        ///   통째로 담으면 앞으로 늘어나는 필드가 자동으로 보존된다(MessagePack int 키 = 앞뒤 안전).
        ///
        /// ⚠️ 재생 시 <b>명부·템포 적용은 씬 로드 전</b>이어야 한다 — 시작 일꾼이 씬 로드 중 스폰된다.
        /// </summary>
        [Key(5)]
        public GameStartMessage Start { get; set; }

        // ─────────────────────────────────────────────────────────────
        //  커맨드 스트림 (2개로 분리 — 아래 설명 필독)
        // ─────────────────────────────────────────────────────────────

        /// <summary>
        /// 사람(네트워크) 입력. <b>틱 실행 1단계</b>에서 적용된다.
        /// Tick 오름차순. 빈 입력 틱은 저장하지 않는다(§ 재생 시 합성 필요).
        /// </summary>
        [Key(6)]
        public ReplayTickData[] HumanInputs { get; set; }

        /// <summary>
        /// AI(in-sim) 입력. <b>틱 실행 1.5단계</b>에서 적용된다.
        ///
        /// ★ 왜 사람 입력과 <b>분리</b>하는가 — 적용 단계가 다르기 때문이다:
        /// <code>
        ///   1.    사람 커맨드 적용        ← HumanInputs
        ///   1.2   경로탐색 통행 테이블 갱신
        ///   1.5   AI 판단 + AI 커맨드     ← AIInputs
        ///   2.    경로 탐색 큐 처리
        ///   4.    시뮬레이션 틱 진행
        /// </code>
        /// 하나로 합쳐 1단계에서 전부 적용하면 AI 커맨드가 한 단계 앞당겨진다. 그 사이에
        /// 통행 테이블 갱신(1.2)이 있으므로 AI 이동 커맨드가 <b>낡은 통행성</b>을 보고 즉시 발산한다.
        ///
        /// 형태는 사람 스트림과 완전히 같다 — AIPlayer.UpdateTick 은 AI 하나당 틱당
        /// <c>_issuer.Flush()</c> 를 정확히 1회만 호출한다(early-retarget 분기 / 본 분기 중 하나).
        ///
        /// 이 스트림을 녹화하는 덕에 <b>재생 시 AI 코드를 실행하지 않는다</b> →
        /// AI 로직·난이도 config·전략 프로파일을 아무리 고쳐도 옛 리플레이가 살아남는다.
        ///
        /// 판단 주기가 기본 30틱이라 대부분의 틱은 비어 있다(희소 = 용량 부담 없음).
        /// </summary>
        [Key(7)]
        public ReplayTickData[] AIInputs { get; set; }

        // ─────────────────────────────────────────────────────────────
        //  종료 · 검증
        // ─────────────────────────────────────────────────────────────

        /// <summary>마지막으로 실행된 틱. 재생 종료 판정용.</summary>
        [Key(8)]
        public int FinalTick { get; set; }

        /// <summary>
        /// 검증용 상태 해시 체크포인트 (<see cref="ReplayConst.HASH_CHECKPOINT_INTERVAL"/> 틱 간격).
        ///
        /// 용도 2개:
        ///   ① 재생이 녹화와 동일한지 증명 → desync 조사가 "재현 가능한 버그"가 된다
        ///   ② 차후 재검증·재스탬프 마이그레이션 툴의 판정 근거 (해시 일치 = 코드 변경이 이 판에
        ///      영향을 주지 않았다는 증명. 추측이 아니라 확인이다)
        /// </summary>
        [Key(9)]
        public ReplayHashCheckpoint[] Hashes { get; set; }

        /// <summary>
        /// 재생 불가 표시. 커맨드 스트림 밖에서 시뮬 상태가 바뀐 경우 true.
        ///
        /// 현재 유일한 원인은 치트 — <c>CheatManager</c> 가 커맨드가 아니라
        /// <c>ResourceManager.AddResources()</c> 를 직접 호출하므로 스트림에 흔적이 남지 않는다.
        /// 파일 자체는 남긴다(왜 무효인지 알 수 있는 게 낫다).
        /// </summary>
        [Key(10)]
        public bool Invalidated { get; set; }

        /// <summary>무효 사유(표시용). <see cref="Invalidated"/> 가 false 면 null.</summary>
        [Key(11)]
        public string InvalidatedReason { get; set; }

        // ─────────────────────────────────────────────────────────────
        //  확장 자리 — 지금은 채우지 않는다
        // ─────────────────────────────────────────────────────────────

        /// <summary>
        /// 상태 트레이스 짝 파일 이름. ML 데이터 영구 보존용(후속 기능).
        ///
        /// 배경 — 커맨드-only 저장은 <b>빌드 종속</b>이라 클라 갱신 시 데이터가 하드 무효화된다.
        /// 상태를 직접 저장하면 그 기록은 사실이므로 코드 변경과 무관해진다(라벨 품질만 저하).
        /// 대신 100배 무겁다(30분 ≈ 8~15MB). 그래서 밸런스 동결 후 본격 수집 시점에 켠다.
        /// 그때까지의 대안은 비용 0 인 <b>빌드 아카이빙</b>(리플레이 + 그 빌드 보관).
        /// </summary>
        [Key(12)]
        public string TraceFileName { get; set; }

        /// <summary>
        /// 녹화 당시 게임 데이터 SO 값 (2026-11-17) — 유닛·건물·자원 노드·연구.
        /// 재생 때 이 값으로 SO 를 덮어써서 <b>데이터만 바뀐 패치에도 이전 판이 그대로 재생된다.</b>
        /// 형식·적용·되돌리기는 <c>GameDataSnapshot</c>. 비었으면 현재 데이터로 재생한다(이전 녹화).
        /// </summary>
        [Key(13)]
        public byte[] DataSnapshot { get; set; }

        // ─────────────────────────────────────────────────────────────
        //  입력 드라이버 집합 (재생 필수)
        // ─────────────────────────────────────────────────────────────

        /// <summary>
        /// Lockstep 입력을 제출한 playerId 집합 = <c>StartLockstep(msg, playerIds)</c> 에 넘긴 그 목록.
        ///
        /// ★ 재생에 <b>반드시</b> 필요하다. <c>InputBuffer.PlayerCount</c> 가 이 집합의 크기이고,
        ///   <c>HasAllInputsForTick</c> 은 그 수만큼 항목이 있어야 틱을 진행시킨다.
        ///   재생이 이보다 적게 주입하면 <b>틱 0에서 영구 정지</b>한다.
        ///
        /// 왜 명부(<see cref="Start"/> 의 Key14~17)로 유도할 수 없는가 —
        ///   <c>NetworkSession.GetActivePlayerIds()</c> 는 AI(IsNonPlayer)·관전자를 제외한 사람이고,
        ///   사람이 0명이면 <b>호스트 1명</b>으로 폴백한다 (2026-10-28 ~ 11-23 녹화는 관전 호스트를 항상 더했다).
        ///   명부에는 누가 호스트였는지가 없다 → 관전 호스트가 있는 판(AI 대전 관전 등)에서
        ///   유도가 불가능하다. 그래서 확정값을 그대로 적어 둔다.
        ///
        /// null/빈 배열 = 구버전 파일 → 재생 측이 "명부 − AI 슬롯" 으로 폴백한다(전원 AI 판은 실패).
        /// </summary>
        [Key(14)]
        public int[] InputDriverPlayerIds { get; set; }

        // ─────────────────────────────────────────────────────────────
        //  참가자 이름 (표시 전용, 2026-09-03)
        // ─────────────────────────────────────────────────────────────

        /// <summary>
        /// <see cref="PlayerNames"/> 와 같은 순서·길이의 playerId. 비어 있으면 = 이름 없음(구버전 파일).
        ///
        /// <para><b>왜 명부(<c>Start.RosterPlayerIds</c>)에 병렬로 붙이지 않는가</b> —
        /// 오프라인 녹화는 명부가 <b>비어 있다</b>(호스트가 없으니 브로드캐스트도 없다).
        /// 그런데 이름이 가장 필요한 쪽이 바로 그 싱글 판이다(설문·리포트와 판을 잇는 근거).
        /// 그래서 어느 배열과 병렬인지 파일 안에서 스스로 밝히도록 id 를 함께 적는다.</para>
        /// </summary>
        [Key(15)]
        public int[] NamePlayerIds { get; set; }

        /// <summary>
        /// 참가자 표시용 이름 (<see cref="LockstepKit.Network.Session.PlayerNames"/> 규칙).
        ///
        /// <para>⚠️ <b>표시 전용이다.</b> 재생 코드는 이 값을 읽지 않는다 — 읽으면 클라마다 다른
        /// 문자열이 시뮬레이션에 들어가 즉시 desync 가 된다. 목록 정렬·필터와 상세 표시에만 쓴다.</para>
        ///
        /// <para>녹화 클라가 <b>자기 세션에서</b> 해석한 값이라 호스트 권위가 아니다.
        /// 명부·팀과 달리 이름은 갈려도 시뮬 결과에 영향이 없으므로 브로드캐스트하지 않는다
        /// (<see cref="GameStartMessage"/> 는 sim 권위 헤더로 남긴다).</para>
        ///
        /// <para>구버전 파일은 null 이다. 그때는 에디터 도구가 <b>같은 판의 매치 로그</b>(시드로 조인)에서
        /// 이름을 되찾는다 — 포맷 버전을 올리지 않으므로 옛 파일은 그대로 재생된다.</para>
        /// </summary>
        [Key(16)]
        public string[] PlayerNames { get; set; }

        /// <summary>
        /// 녹화한 PC 의 제보 코드 (<see cref="LockstepKit.Core.ReporterCode"/>, 2026-09-27).
        ///
        /// <para><b>왜 필요한가</b> — 사외(익명) 빌드는 이름이 전부 <c>PlayerN</c> 이라 플레이어 필터로
        /// 판을 가를 수 없다. 옵션 UI 에 보이는 이 코드가 <b>사람(PC)을 가르는 유일한 값</b>이고,
        /// 매치 로그의 <c>reporterCode</c> 와 같은 값이다. 녹화 클라 하나의 코드이지 참가자 전원 것이 아니다.</para>
        ///
        /// <para>⚠️ 표시·필터 전용. 재생 코드는 읽지 않는다. 구버전 파일은 null —
        /// 에디터 도구가 짝 매치 로그(<c>replayFileName</c>)에서 되찾는다.</para>
        /// </summary>
        [Key(17)]
        public string RecorderCode { get; set; }

        /// <summary>
        /// 참가자별 제보 코드 (2026-09-30). <see cref="NamePlayerIds"/> 와 같은 순서·길이. AI 는 빈 문자열.
        ///
        /// <para><see cref="RecorderCode"/> 는 녹화자 한 명 것뿐이라, 이 파일만 남은 판에서는 나머지
        /// 참가자를 가를 수 없었다. 로비 명부로 교환한 코드를 전원에 대해 적는다(매치 로그 스키마 v4 와 같은 값).</para>
        ///
        /// <para>⚠️ 표시·필터 전용. 재생 코드는 읽지 않는다. 구버전 파일은 null.
        /// 🔑 <b>키 번호는 <see cref="ReplayHeader"/> 와 반드시 같아야 한다.</b></para>
        /// </summary>
        [Key(18)]
        public string[] PlayerCodes { get; set; }

        /// <summary>
        /// 리플레이 호환 버전 (2026-11-13, H3-REPLAYVER). 녹화 시점의 <see cref="ReplayConst.REPLAY_VERSION"/>.
        ///
        /// <para>지금 값과 다르면 "이전 판이 다르게 돌아가는 변경이 있었다" 고 <b>선언된</b> 것이라 관전 불가다.
        /// 이 필드가 생기기 전 파일은 0 → 유저 목록에서 아예 숨긴다.</para>
        /// </summary>
        [Key(19)]
        public int ReplayVersion { get; set; }

        /// <summary>
        /// 녹화한 빌드의 시뮬 코드·데이터 지문 (2026-11-13, H3-REPLAYVER). <see cref="ReplayFingerprint.GetSimCodeHash"/>.
        ///
        /// <para>빌드 ID 는 빌드마다 새로 생겨 UI 만 고친 패치에도 달라진다. 이 지문이 같으면
        /// 시뮬에 닿는 파일이 하나도 안 바뀐 것이라 빌드가 달라도 '재생 가능'(초록)으로 본다.
        /// 다르면 '다른 버전'(노랑) — 어긋날 수도, 아닐 수도 있다. 에디터 녹화·구버전 파일은 빈 값.</para>
        /// </summary>
        [Key(20)]
        public string SimCodeHash { get; set; }

        /// <summary>
        /// <see cref="DataSnapshot"/> 형식 (0 = 동봉 없음). 헤더만 읽는 목록이 Key13 을 열지 않고
        /// '데이터 동봉 판' 을 가리기 위한 칸 — 동봉 판은 SO 데이터가 달라도 재생 가능으로 본다.
        /// </summary>
        [Key(21)]
        public int DataSnapshotFormat { get; set; }

        /// <summary>
        /// [H3-SAVE] 승패가 나서 끝난 판인가 (녹화 종료 시점의 <c>VictoryManager.IsGameEnded</c>).
        /// true 면 이어가기 대상이 아니다 — 리플레이 보기·구간 이동에는 영향 없다. 이전 파일은 false(= 중간에 나간 판으로 본다).
        /// </summary>
        [Key(22)]
        public bool GameEnded { get; set; }
    }

    /// <summary>
    /// 리플레이 <b>헤더만</b> 읽는 축소 타입. 목록 정렬·필터용.
    ///
    /// <para><b>왜 필요한가</b> — 목록에 스테이지·길이·참가자를 띄우려면 파일 안을 봐야 하는데,
    /// <see cref="ReplayData"/> 로 열면 판당 최대 2MB 인 커맨드·해시 스트림까지 전부
    /// 객체로 만든다. 수십 판을 목록 표시만으로 그렇게 여는 건 낭비다(에디터가 눈에 띄게 멈춘다).</para>
    ///
    /// <para><b>어떻게 가벼워지나</b> — MessagePack int 키는 배열로 직렬화되고, 선언하지 않은
    /// 인덱스는 역직렬화 시 <c>Skip</c> 된다. 즉 큰 스트림(Key 6·7·9·12·13)은
    /// <b>바이트를 지나가기만 하고 객체를 만들지 않는다</b>. 키 번호는 <see cref="ReplayData"/> 와
    /// 반드시 같아야 한다 — 어긋나면 조용히 다른 필드를 읽는다.</para>
    ///
    /// <para>재생·검증에는 쓰지 않는다 (그쪽은 스트림이 필요하므로 언제나 전체 로드다).</para>
    /// </summary>
    [MessagePackObject]
    public class ReplayHeader
    {
        [Key(0)] public int FormatVersion { get; set; }
        [Key(1)] public string BuildId { get; set; }
        [Key(2)] public string DataFingerprint { get; set; }
        [Key(3)] public string StageId { get; set; }
        [Key(4)] public long RecordedAtUnixSec { get; set; }
        [Key(5)] public GameStartMessage Start { get; set; }

        // Key 6·7 = 사람/AI 커맨드 스트림, Key 9 = 해시 체크포인트, Key 12·13 = 트레이스/스냅샷
        //   → 선언하지 않는다(= Skip). 이게 이 타입의 존재 이유다.

        [Key(8)] public int FinalTick { get; set; }
        [Key(10)] public bool Invalidated { get; set; }
        [Key(11)] public string InvalidatedReason { get; set; }
        [Key(14)] public int[] InputDriverPlayerIds { get; set; }
        [Key(15)] public int[] NamePlayerIds { get; set; }
        [Key(16)] public string[] PlayerNames { get; set; }
        [Key(17)] public string RecorderCode { get; set; }
        [Key(18)] public string[] PlayerCodes { get; set; }
        [Key(19)] public int ReplayVersion { get; set; }
        [Key(20)] public string SimCodeHash { get; set; }
        [Key(21)] public int DataSnapshotFormat { get; set; }
        [Key(22)] public bool GameEnded { get; set; }
    }

    /// <summary>
    /// 한 틱의 입력 묶음. 사람/AI 스트림이 같은 타입을 공유한다.
    /// </summary>
    [MessagePackObject]
    public class ReplayTickData
    {
        [Key(0)]
        public int Tick { get; set; }

        /// <summary>
        /// PlayerId 오름차순. 정렬 근거: 커맨드 적용 순서가 결정론에 영향을 주고
        /// (LockstepRunnerCore.ApplyCommands 가 playerId 정렬 후 순회한다) 재생도 같은 순서여야 한다.
        /// </summary>
        [Key(1)]
        public ReplayPlayerInput[] Inputs { get; set; }
    }

    /// <summary>
    /// 한 플레이어의 한 틱 커맨드 바이트.
    /// </summary>
    [MessagePackObject]
    public class ReplayPlayerInput
    {
        [Key(0)]
        public int PlayerId { get; set; }

        /// <summary>
        /// <c>CommandSerializer</c> 출력 그대로(MessagePack + LZ4). 재해석하지 않는다.
        /// 재생 시에도 이 바이트를 그대로 커맨드 실행 진입점에 넣으므로,
        /// 커맨드 스키마가 바뀌지 않는 한 손댈 이유가 없다.
        /// </summary>
        [Key(1)]
        public byte[] CommandData { get; set; }
    }

    /// <summary>
    /// 상태 해시 체크포인트. <c>DesyncDetector.CalculateStateHash()</c> 결과.
    /// </summary>
    [MessagePackObject]
    public class ReplayHashCheckpoint
    {
        [Key(0)]
        public int Tick { get; set; }

        [Key(1)]
        public uint StateHash { get; set; }

        /// <summary>
        /// 항목별 진단 스칼라. null = 구버전 파일(진단 비교 생략).
        ///
        /// ★ 왜 필요한가 — 합산 해시만 있으면 "갈렸다" 는 알지만 <b>무엇이</b> 갈렸는지 모른다.
        ///   해시는 유닛(<c>&lt;&lt;5</c>)·노드(<c>&lt;&lt;3</c>)·건물(<c>&lt;&lt;4</c>) 블록에 비트 회전이 섞여
        ///   차이값 역산도 불가능하다(실측: XOR 0x040E0000 으로 단일 항 후보 0개).
        ///   그래서 원인 특정에 매번 추측+재테스트 왕복이 필요했다.
        ///
        ///   Network CLAUDE.md 이력 #22 가 남긴 교훈과 같다 —
        ///   *"이번엔 이게 없어서 해시 차이를 수치로 역산해야 했다"*.
        /// </summary>
        [Key(2)]
        public ReplayProbe Probe { get; set; }
    }

    /// <summary>
    /// 체크포인트 진단 스칼라. <b>해시가 아니라 값</b>이라 불일치 시 사람이 바로 읽을 수 있다
    /// ("식량 900 vs 1000" 이 두 개의 불투명한 해시보다 낫다).
    ///
    /// 전부 이미 계산되거나 즉시 얻을 수 있는 값이라 추가 비용이 사실상 없다
    /// (체크포인트 간격 = 20틱 마다 1회).
    /// </summary>
    [MessagePackObject]
    public class ReplayProbe
    {
        /// <summary>결정론 랜덤 상태. 소비 횟수가 갈리면 여기서 먼저 드러난다.</summary>
        [Key(0)] public uint RandomState { get; set; }

        /// <summary>영웅 영속 상태 해시. 17 = 딕셔너리 비어 있음(무영웅).</summary>
        [Key(1)] public int HeroHash { get; set; }

        /// <summary>환경(날씨/계절 등) 상태 해시.</summary>
        [Key(2)] public uint EnvHash { get; set; }

        // ── 집합 크기 — 월드 구성이 갈렸는지 (가장 흔한 원인) ──
        [Key(3)] public int UnitCount { get; set; }
        [Key(4)] public int BuildingCount { get; set; }
        [Key(5)] public int NodeCount { get; set; }

        // ── 합계 — 같은 개수인데 내용이 갈렸는지 ──
        /// <summary>살아있는 유닛 수.</summary>
        [Key(6)] public int AliveUnitCount { get; set; }
        /// <summary>유닛 HP 총합.</summary>
        [Key(7)] public long UnitHpSum { get; set; }
        /// <summary>유닛 서브타일 위치(mm) x+z 총합. 1mm 차이도 드러난다.</summary>
        [Key(8)] public long UnitPosMMSum { get; set; }
        /// <summary>건물 HP 총합.</summary>
        [Key(9)] public long BuildingHpSum { get; set; }
        /// <summary>건물 작업 진행 틱 총합 (생산·건설·연구가 1틱 어긋나도 드러난다).</summary>
        [Key(10)] public long BuildingTaskTickSum { get; set; }
        /// <summary>자원 노드 잔량 총합.</summary>
        [Key(11)] public long NodeAmountSum { get; set; }

        /// <summary>
        /// 플레이어별 식량 (인덱스 = playerId, 0~<see cref="PLAYER_SLOTS"/>-1).
        /// 자원은 '생산 개시 여부' 를 가르는 입력이라 어긋나면 수백 틱 뒤 엉뚱한 곳에서 드러난다.
        /// </summary>
        [Key(12)] public int[] Food { get; set; }

        /// <summary>플레이어별 목재.</summary>
        [Key(13)] public int[] Wood { get; set; }

        // ── 추가 합계 (합계만으로 부분 특정) ──
        /// <summary>유닛 적재 자원 총합 (식량+목재). 채집 진행이 어긋나면 여기서 드러난다.</summary>
        [Key(14)] public long UnitCarrySum { get; set; }
        /// <summary>이동 상태 합계. 누가 멈춰/움직이는지가 갈리면 드러난다.</summary>
        [Key(15)] public long UnitMoveStateSum { get; set; }
        /// <summary>이동 목표 그리드 합계 (x+y).</summary>
        [Key(16)] public long UnitTargetGridSum { get; set; }
        /// <summary>공격 타겟 id 합계. 타겟 선택이 갈리면 드러난다.</summary>
        [Key(17)] public long UnitAttackTargetSum { get; set; }
        /// <summary>마지막 공격 틱 합계. 공격 타이밍이 1틱 어긋나도 드러난다.</summary>
        [Key(18)] public long UnitLastAttackTickSum { get; set; }
        /// <summary>노드별 채집 작업자 수 합계.</summary>
        [Key(19)] public long NodeWorkerCountSum { get; set; }
        /// <summary>고갈된 노드 수.</summary>
        [Key(20)] public int NodeDepletedCount { get; set; }
        /// <summary>건물 생산 큐 길이 합계.</summary>
        [Key(21)] public long BuildingQueueSum { get; set; }

        /// <summary>
        /// 마지막 타겟 탐색 틱 합계.
        /// ⚠️ 이 값은 <b>메인 desync 해시에 없다</b> — 탐색 스케줄이 어긋나도 결과(타겟)가
        /// 달라질 때까지 보이지 않는다. 그 사각지대를 메우기 위한 진단 항목.
        /// </summary>
        [Key(26)] public long UnitLastSearchTickSum { get; set; }

        // ── 엔티티별 해시 (정확한 특정) ──
        /// <summary>
        /// 유닛 NetworkId 오름차순. <see cref="UnitHashes"/> 와 같은 순서·길이.
        ///
        /// ★ 합계가 전부 일치하는데 해시가 다른 경우(= 총량 같고 배분만 다름)를 잡기 위한 것.
        ///   실측으로 그 상황이 발생했다 — "진단 항목은 전부 일치" 로 더 좁힐 수 없었다.
        ///   이게 있으면 diff 가 <b>어느 유닛</b>인지 짚어 준다.
        /// </summary>
        [Key(22)] public int[] UnitIds { get; set; }

        /// <summary>유닛별 상태 해시 (<c>ReplayProbeBuilder.HashUnit</c>).</summary>
        [Key(23)] public uint[] UnitHashes { get; set; }

        /// <summary>건물 NetworkId 오름차순.</summary>
        [Key(24)] public int[] BuildingIds { get; set; }

        /// <summary>건물별 상태 해시.</summary>
        [Key(25)] public uint[] BuildingHashes { get; set; }

        /// <summary>
        /// 유닛별 <b>필드값</b> (NetworkId 오름차순). null = 구버전 파일.
        ///
        /// ★ 왜 해시가 아니라 값인가 — 해시는 "다르다" 까지만 알려준다.
        ///   실측(T8380)에서 `Unit 150 상태 다름` 은 나왔지만 <b>어느 필드</b>인지 몰라
        ///   또 한 사이클이 필요했다. 한 판 녹화가 비싸므로 한 번에 끝내야 한다.
        ///
        /// 비용: 유닛 수 × 약 70바이트 × 체크포인트 수 (95유닛 × 420 ≈ 2.8MB).
        /// 진단용으로는 충분히 감당 가능하다.
        /// </summary>
        [Key(27)] public ReplayUnitDetail[] UnitDetails { get; set; }

        /// <summary>
        /// '접근 불가' 로 학습된 자원 노드 수. <b>선택을 가르는 상태</b>인데 오래 해시 밖에 있었다 —
        /// 갈리면 일꾼이 다른 노드를 고르고, 그 결과만 한참 뒤에 위치 차이로 드러난다.
        /// </summary>
        [Key(28)] public int NodeInaccessibleCount { get; set; }

        /// <summary>학습된 노드들의 (id + 만료틱) 합 — 개수가 같고 <b>대상만 다른</b> 경우를 가른다.</summary>
        [Key(29)] public long NodeInaccessibleSum { get; set; }

        /// <summary>진단이 훑는 playerId 개수. DesyncDetector 의 MaxHashPlayerId 와 같은 취지.</summary>
        public const int PLAYER_SLOTS = 8;
    }

    /// <summary>
    /// 유닛 1기의 진단 필드값. <b>해시가 아니라 값</b>이라 불일치 시 어느 필드인지 바로 나온다.
    ///
    /// 필드 집합은 메인 desync 해시가 보는 것 + <b>메인 해시에 없는 <c>LastSearchTick</c></b>.
    /// (탐색 스케줄이 어긋나도 결과가 달라질 때까지 안 보이던 사각지대)
    /// </summary>
    [MessagePackObject]
    public class ReplayUnitDetail
    {
        [Key(0)]  public int Id { get; set; }
        [Key(1)]  public int GridX { get; set; }
        [Key(2)]  public int GridY { get; set; }
        [Key(3)]  public int Hp { get; set; }
        [Key(4)]  public int Flags { get; set; }          // bit0 = Alive, bit1 = Dying
        [Key(5)]  public int MoveState { get; set; }
        [Key(6)]  public int PathIndex { get; set; }
        [Key(7)]  public int TargetGridX { get; set; }
        [Key(8)]  public int TargetGridY { get; set; }
        [Key(9)]  public int PosMMX { get; set; }
        [Key(10)] public int PosMMZ { get; set; }
        [Key(11)] public int AttackTargetId { get; set; }
        [Key(12)] public int LastAttackTick { get; set; }
        [Key(13)] public int LastSearchTick { get; set; }
        [Key(14)] public int GatherState { get; set; }
        [Key(15)] public int CarryFood { get; set; }
        [Key(16)] public int CarryWood { get; set; }
        [Key(17)] public int GatherNodeId { get; set; }
        [Key(18)] public int EncourageAtk { get; set; }
        [Key(19)] public int EncourageDef { get; set; }

        // ── 권위 vs 캐시 (2026-08-25 추가) ──
        /// <summary>
        /// 시뮬레이터가 관리하는 <b>권위</b> 그리드 위치 (<c>simState.gridPosition</c>).
        ///
        /// ★ 왜 별도로 담는가 — <c>unit.GridPosition</c>(위 <see cref="GridX"/>)은
        ///   <b>마지막 도착 이벤트 시점의 캐시</b>이고 이동 중 stale 할 수 있다
        ///   (<c>UnitMovementController:2072</c> 주석이 그렇게 적어 놓았다).
        ///   실측(T9060)에서 <c>simPositionMM</c> 은 같은데 <c>unit.GridPosition</c> 만 1타일 달랐다.
        ///   권위값이 있으면 "시뮬레이터가 갈렸나 / 캐시만 갈렸나" 가 즉시 갈린다.
        /// </summary>
        [Key(20)] public int SimGridX { get; set; }
        [Key(21)] public int SimGridY { get; set; }

        /// <summary>내부 추적 점유 타일 (<c>currentOccupiedTile</c>). 점유/해제가 어긋나면 여기서 드러난다.</summary>
        [Key(22)] public int OccupiedX { get; set; }
        [Key(23)] public int OccupiedY { get; set; }

        /// <summary>대기 시작 틱 (-1 = 대기 아님). 타일 점유 대기가 이동 타이밍을 가른다.</summary>
        [Key(24)] public int WaitStartTick { get; set; }
        /// <summary>대기 중인 타일 (진입하려는 칸).</summary>
        [Key(25)] public int WaitTileX { get; set; }
        [Key(26)] public int WaitTileY { get; set; }

        /// <summary>
        /// 그리드 캐시가 써진 누적 횟수 + 마지막 호출 지점(<c>Unit.GridSetSource</c>).
        /// 캐시만 갈렸을 때 <b>어느 코드가 썼는지</b>를 확정한다 — 호출부가 8곳이라 읽기로는 특정이 안 된다.
        /// </summary>
        [Key(27)] public int GridSetCount { get; set; }

        /// <summary>마지막으로 캐시를 쓴 호출 지점 (0=Unknown … 8=시뮬레이터 도착, 9=Reset).</summary>
        [Key(28)] public int GridSetSource { get; set; }
    }

    /// <summary>
    /// 리플레이 관련 상수 단일 정의.
    /// </summary>
    public static class ReplayConst
    {
        /// <summary>
        /// 포맷 구조 버전. <b>구조를 바꿀 때마다 올린다.</b>
        /// 필드 추가는 MessagePack int 키라 앞뒤 안전하지만, 의미가 바뀌면 반드시 올려야 한다.
        /// </summary>
        public const int FORMAT_VERSION = 1;

        /// <summary>
        /// 리플레이 호환 버전 (2026-11-13, H3-REPLAYVER). <b>이전 리플레이가 다르게 재생되는 변경을 넣으면 올린다.</b>
        ///
        /// <para><see cref="FORMAT_VERSION"/> 은 파일 <b>구조</b>, 이 값은 시뮬레이션 <b>결과</b>의 호환이다.
        /// 올리면 그 전 버전 리플레이는 목록에서 '관전 불가'(빨강)로 바뀐다.</para>
        ///
        /// <para>올려야 하는 변경 (확실히 갈리는 것):
        /// <code>
        ///   · 커맨드 직렬화 · 의미 변경 (필드 순서, 같은 커맨드가 다른 일을 함)
        ///   · GameStartMessage · 시작 배정(진형·시드 사용 순서) · 맵 로드 순서 변경
        ///   · 전투 공식 · 이동/경로탐색 규칙 · 결정론 랜덤 호출 순서처럼 모든 판에 닿는 sim 변경
        ///   · 한 판의 결과를 바꾸는 SO 수치 일괄 변경 (밸런스 패치)
        /// </code>
        /// 확실하지 않은 sim 변경은 올리지 않아도 된다 — 빌드 때 굽는 시뮬 코드 지문
        /// (<see cref="ReplayFingerprint.GetSimCodeHash"/>)이 달라져 자동으로 '다른 버전'(노랑)이 된다.</para>
        ///
        /// <para>규칙·이력: <c>Assets/Scripts/Network/CLAUDE.md</c> § 리플레이 버전.
        /// 0 = 이 값이 생기기 전 파일 (유저 목록에서 숨김).</para>
        ///
        /// <para>이력:
        /// <code>
        ///   1  2026-11-13  첫 도입. 이전 녹화 파일은 전부 0 → 숨김
        ///   2  2026-11-16  무리 갈래 공유 + 직선 이동 (USE_GROUP_ROUTE · USE_STRAIGHT_COMMAND_PATH) — 이동 경로 선택 규칙 변경
        ///                  + 조선 느린 유닛 이동속도 상향 (r83014 — 승병·장수 3명 24, 천자총통·황소 농부 20, 화차·대장군포 16)
        ///   3  2026-11-16  전투 참여 규칙 — 어택땅 추격 한도(잡은 거리+4) · 도움 요청 2홉 · 걷는 아군도 요청 수신
        ///   4  2026-11-20  라이브 맵 6종 지형 교체 (H3-MAPLIVE — 모래시계 · 섬토끼 · 삼성랜드 · 바다에내린비 ·
        ///                  돌지않는수레바퀴 · 전주비빔밥, 스테이지 ID 유지) — 이전 판이 같은 ID 로 새 지형에서 재생된다
        ///   5  2026-11-23  환경 진행을 전 클라 틱 계산으로 (H3-DSa) — 호스트 환경 커맨드 폐지. 이전 판은 낮밤·비·침수·풍향이
        ///                  커맨드 지연(입력 지연 틱)만큼 늦게 바뀐 기록이라 새 코드에서 갈린다
        ///   6  2026-11-24  이동 재시도 규칙 (H3-RETRYCAP) — 이동 재시도 상한 5회 복원(연속 실패) · 안전망이 '도달 불가 +
        ///                  진전 없음' 이면 즉시 명령 해제. 못 가는 목적지로 걷던 유닛의 재시도 시점이 바뀐다
        ///   7  2026-11-25  얕은 물 통행 규칙 — 얕은 바다(TidalFlat) 지상 통행 기본 불가 · 눈으로 얼면 가능(환경 상태 IsFrozen),
        ///                  얕은 강(새 빌드 레이어) 기본 가능 · 비로 침수되면 불가. 얕은 물이 있는 맵은 이전 판이 틱 0 부터 갈린다
        ///                  + 같은 날: 얼어붙은 얕은 물 = 평지 속도(이동 · 경로 비용 · 도착 예상, TileData.ResolveMoveCostType).
        ///                  + 같은 날: 비 · 눈 = 강수 하나, 종류는 맵 배경 테마(눈배경) — sim 상태에 Snowy 를 두지 않음(NormalizeWeather),
        ///                  눈 이동 감속 제거 → 눈 시야 85%(밤과 곱함, TimeOfDayConfig.snowViewRangePercent). 결빙 규칙과 같은 날이라 버전을 따로 올리지 않았다 — 그 사이 녹화된 눈 판만 갈린다
        ///   8  2026-11-26  공격이동 재개 무진척 스로틀 (H3-PATHAUDIT) — 직전 재개 칸에서 한 칸도 못 갔으면 다음 재개를 40틱 미룸(포기 없음).
        ///                  아군에 막힌 공격이동·렐리 유닛의 재출발 시점이 바뀐다 (예전엔 2틱마다)
        ///   9  2026-11-26  건설 접근 칸 = 둘레의 변 칸만, 모서리 제외 (H3-STUCKBUILDER) — 일꾼이 고르는 건설 시작 칸이 바뀐다.
        ///                  예전엔 양옆이 막힌 '죽은 모서리' 로 가 재시도 3회 후 취소되던 판이 이제 변 칸으로 돌아가 짓는다
        ///  10  2026-11-26  자원 · 황소 원작 정합 (JU7-10) — '자원 가치 향상' +25% 는 방앗간 반납만(본영 반납 보너스 없음) ·
        ///                  황소 농부 전환 시 체력 비율 유지. 연구를 마친 판은 본영 반납 수입이, 다친 농부를 바꾼 판은 황소 체력이 갈린다
        ///                  (황소 채집 시간 2배는 SO 수치라 데이터 동봉으로 이전 판에 영향 없음)
        ///  11  2026-11-26  건설 체력 = 진행만큼 (JU5-7) — 일꾼 건설은 HP 1 에서 시작해 진행에 비례해 차오르고, 완공 때 만피로
        ///                  되돌리지 않는다(건설 중 피해 유지). 건설 중 건물이 맞은 판은 파괴 시점 · 남은 HP 가 갈린다
        ///  12  2026-11-30  최소 사거리 (H3-SPLASH) — 새 SO 칸 CombatData.minAttackRangeX100(대장군포 200). 이보다 가까운 적은
        ///                  자동 획득 · 반격 · 명령 모두 거르고, 잡은 타겟이 들어오면 놓는다. 옛 녹화 데이터엔 이 칸이 없어
        ///                  재생 때 현재 값(200)이 남는다 → 대장군포에 적이 붙은 판은 갈린다
        ///                  (같은 날 천자총통 단일 대상 · 대장군포 경로 피해 제거 · 망루 단일 대상은 SO 값이라 동봉으로 옛 판 영향 없음)
        ///  13  2026-11-30  비행 맵 가장자리 (FlightMover) — 회전 반경 호가 가장자리 칸 중심선 밖으로 나가는 축의 전진을 지운다
        ///                  (벽을 따라 돌며 미끄러짐). 비행체가 맵 가장자리 근처에서 선회한 판은 위치가 갈린다
        ///  14  2026-11-30  광역 정리 커밋 (H3-SPLASH) — 12 번의 최소 사거리 코드가 이 커밋에 실제로 들어간다(12 는 이력만 먼저 올라감).
        ///                  + 아군 광역 피해(SimulationConst.FRIENDLY_SPLASH_DAMAGE — 유닛이 쏜 착탄 광역이 같은 팀 · 자기 자신도 맞힘)
        ///                  + 화차 발당 폭발 반경 1 → 2(코드 상수) + Cannon aoeRadius 0 = 착탄 칸만. 광역 교전이 있던 판은 전부 갈린다
        ///  15  2026-12-01  못 가는 목표 대체 (A1 · UNREACHABLE_REDIRECT) — 연결 영역이 다른 목표는 같은 영역의 가장 가까운 칸으로 처음부터 간다,
        ///                  이미 근처면 정지('도달 불가'). 블록 계획 대체 목표도 근처면 정지. 침수 · 섬 · 강으로 못 가는 이동이 있던 판은 갈린다
        ///  16  2026-12-01  유닛별 아군 광역 피해 칸 (H3-SPLASH, CombatData.aoeHitsAllies) — 천자총통 1칸 광역 · 아군 피해 없음, 화포망루 다시 1칸 광역.
        ///                  새 칸은 그 전 녹화본의 데이터 동봉에 없어 현재 값(천자총통 = 적만)으로 재생된다 → 천자총통 착탄의 아군 피해가 갈린다
        ///  17  2026-12-01  화차 점화 (UnitCombatController.ROCKET_VOLLEY_IGNITION_TICKS = 10) — 유닛 대상 화차 볼리의 발당 피해가
        ///                  0.5초(10틱) 늦게 들어간다(로켓이 발사 자리에서 불 · 연기를 뿜다가 날아가는 연출과 맞춤). 화차가 유닛을 쏜 판은 전부 갈린다
        ///  18  2026-12-02  일꾼 자동 자원 선택 영역 거르기 (H3-GATHERREGION · GATHER_REGION_FILTER) — 지금 물 상태로 걸어서 닿는
        ///                  채집 칸이 없는 노드(강 건너 · 섬)는 재탐색 · 빈 노드 알림 · 대기 자리 후보에서 빠진다. 침수 · 결빙이 있었거나
        ///                  다른 영역 노드가 가장 가까웠던 판은 갈린다
        ///  19  2026-12-02  무리 이동 못 가는 목표 대체 (A1-G · UNREACHABLE_REDIRECT_GROUP) — 공유 경로 · 차선으로 움직이는 팔로워도
        ///                  목표가 다른 연결 영역이면 같은 영역의 가장 가까운 칸으로 간다(최근접 탐색 대신). 강 건너 · 섬으로 무리 이동한 판은 갈린다
        ///  20  2026-12-03  줄 세우기 도착 방향 (JU7-24 4차 · UnitSimState.arrivalFacing) — 우클릭 드래그 줄 세우기로 간 지상 유닛이
        ///                  도착하면 대열 앞쪽(8방향)으로 돌아선다. 줄 세우기 명령(사람 · 야간 AI 이동 섞기)이 있던 판은 회전 · 해시가 갈린다
        ///  21  2026-12-03  김덕령 호랑이 복귀 완주 (H3-HERO · Unit.WildReturnAttempts) — 장수와 멀어져 복귀를 시작하면 길이 막혀도
        ///                  다시 출발해 장수 곁(따라가기 거리, 막히면 +2)에 닿은 뒤에야 다시 싸운다(최대 3번 재출발 후 포기). 호랑이가 복귀한 판은 갈린다
        ///  22  2026-12-03  배 측면 사격 (UnitData.broadsideAttack · 판옥선 · 거북선) — 사거리 안에서 적을 옆구리(덜 도는 쪽)에 두도록
        ///                  SO 회전 속도로 돈 뒤(오차 15°)에만 쏜다. 쿨다운 동안에도 따라 돈다 · 쏠 때 뱃머리를 적에게 돌리지 않는다. 배가 쏜 판은 갈린다
        ///  23  2026-12-03  수송 정원 = 크기별 칸 (JU6-7 · Unit.CargoSlotsOf) — 1×1 = 1칸 · 2×2 = 2칸 · 3×3 = 3칸, 정원은 SO 칸 수
        ///                  (수송선 12 · 수송기 6 — 같은 날 2차: 16 · 8칸 · 3×3 4칸에서 대장군포 4기 기준으로, 배포 전이라 버전 그대로). 예전엔 아무 유닛이나 1기 = 1칸이었다. 수송선 · 수송기에 태운 판은 갈린다
        ///  24  2026-12-04  망루 인구 되살림 (H3-TOWERPOP · PopulationManager.GetBuildingPopulationCost) — 공격 가능 건물(canAttack)만
        ///                  SO populationCost 를 차지한다(짓으러 가는 중이면 예약). 인구가 꽉 차면 망루 건설 명령을 거부한다. 망루를 지은 판은 인구 · 생산이 갈린다
        ///  25  2026-12-07  유닛 → 건물 착탄 지연 (JU6-9 · UnitCombatController.EnqueueBuildingHit) — 화살 · 천자총통 · 대장군포의 건물 피해가
        ///                  비행 틱만큼, 화차는 점화 + 비행 틱만큼 늦게 들어간다(예전엔 발사 틱에 즉시). 총 · 마법 · 근접은 그대로. 원거리로 건물을 친 판은 갈린다
        ///  26  2026-12-08  찍은 노드 근처에서 다시 찾기 (JU5-27 · GatheringContext.SearchOriginGrid) — 채집 명령 · 자원 집결지로 찍은
        ///                  나무에 이미 일꾼이 있으면 일꾼 자리가 아니라 그 나무 근처에서 빈 나무를 찾고, 없으면 그 근처에서 기다린다.
        ///                  집결지 나무가 바빴던 판(생산 직후 일꾼)은 갈 나무가 갈린다
        ///                  (같은 날 · 배포 전이라 버전 그대로) 장비 구입 즉시 자동 장착 + 장수 간 장비 옮기기 (H3-EQUIP 장비 편의 ·
        ///                  HeroEquipment.AutoEquipFromStock / Transfer) — 장비를 사면 그 칸이 빈 장수 중 레벨(→ 등용 비용 → 등록 순)
        ///                  최고에게 바로 끼운다(예전엔 재고). EquipItem 커맨드 UnitIds[1] = 옮겨 올 장수(맞바꾸기). 사람이 장비를 산 판은 갈린다
        ///                  (같은 날 · 배포 전이라 버전 그대로) 완성 건물 해체 환급 = 건설비 × 환불률 × 해체 비율(BuildingData.demolishRefundPercent,
        ///                  기본 90) × 현재 체력/최대 체력 (BuildingData.GetDemolishRefund). 예전엔 전액. 건설 취소도 공사 중 피해만큼 줄어든다
        ///                  (현재 체력/진행도상 피해 없는 체력 · Building.GetCancelRefund) — 맞은 공사를 취소한 판도 자원이 갈린다.
        ///                  새 칸은 그 전 녹화본 동봉에 없어 현재 값(90)으로 재생된다 → 해체가 있던 판(사람 D · AI 비상 해체 · 망루 옮기기)은 자원이 갈린다
        ///  27  2026-12-09  풍속 주기 · 무풍 땅불 번짐 없음 (EnvironmentManager.PickNextWindSpeed · GroundFireSystem.Spread) —
        ///                  풍향이 바뀔 때 풍속(무풍 · 미풍 · 보통 · 강풍)도 판 시드 해시로 새로 정한다(TimeOfDayConfig 비중, 예전엔 늘 무풍).
        ///                  무풍이면 땅불이 번지지 않는다(원작 "바람이 없어도 안 번진다"). 환경 해시(WindSpeed)는 모든 판이 갈리고,
        ///                  땅불(사명대사 번개 등)이 있던 판은 번짐이 갈린다
        ///  28  2026-12-10  공중탄 (AirShellSystem · ShopItemId.AirShell · 능력 14) — 조선 + 완성 병기창고면 상인이 공중탄 1묶음(10발)을
        ///                  늘 가져오고, 컴퓨터는 1발을 바로 받는다. 상인 재고 · 해시가 갈려 조선 판에 병기창고와 상인이 있던 판은 전부 갈린다.
        ///                  (같은 날) 장수 소모품 · 폭뢰격 · 분신(H3-EQUIP E-4)도 이 버전에 함께 든다
        /// </code></para>
        /// </summary>
        public const int REPLAY_VERSION = 28;

        /// <summary>
        /// 빌드 때 굽는 시뮬 코드 지문 파일 (StreamingAssets 기준). 쓰는 곳 = 에디터 빌드 후처리
        /// <c>ReplaySimCodeStamp</c>, 읽는 곳 = <see cref="ReplayFingerprint.GetSimCodeHash"/>.
        /// </summary>
        public const string SIM_CODE_FILE = "replay_simcode.txt";

        /// <summary>
        /// 해시 체크포인트 간격(틱). 20틱 = 1초 해상도.
        ///
        /// 왜 매 틱이 아닌가 — 용량은 문제없지만(30분 = 144KB) <c>CalculateStateHash()</c> 가
        /// 전 유닛 순회라 성능 부담이 있다.
        /// 왜 100틱(5초)이 아닌가 — 재검증 툴의 truncate 정밀도와 desync 조사에서
        /// "어디서 갈렸는지" 좁히기 불편하다.
        /// </summary>
        public const int HASH_CHECKPOINT_INTERVAL = 1;

        /// <summary>
        /// 엔티티별 <b>상세</b> 기록 간격(틱). 해시 간격과 분리한 이유 —
        /// 해시는 8바이트라 매 틱 남겨도 12,000틱에 96KB 뿐이지만, 상세는 유닛수×70B 라
        /// 매 틱 남기면 수십 MB 가 된다.
        ///
        /// 매 틱 해시가 필요한 이유: 실측(T2600)에서 <b>최초 불일치의 실제 원인이 체크포인트
        /// 20틱 창 안쪽</b>(2581~2591)에 있었다. 정확한 틱을 알면 "그 틱에 무슨 판정이 돌았나"로
        /// 바로 좁혀진다.
        /// </summary>
        public const int DETAIL_INTERVAL = 20;

        /// <summary>리플레이 파일 확장자(점 포함).</summary>
        public const string FILE_EXTENSION = ".sywreplay";

        /// <summary><c>Application.persistentDataPath</c> 하위 저장 폴더명.</summary>
        public const string FOLDER_NAME = "Replays";

        /// <summary>
        /// 받은 리플레이 폴더명 — 게임 설치 폴더(exe 옆) 하위 (2026-11-27). 다른 사람에게 받은 파일을 여기 복사하면 목록에 뜬다.
        /// 녹화 저장 · 자동 정리 · 이어가기는 이 폴더를 보지 않는다 → <c>ReplayManager.GetSharedFolderPath</c>.
        /// </summary>
        public const string SHARED_FOLDER_NAME = "Replays";

        /// <summary>
        /// 녹화 버퍼 pre-size 기준 시간(분). 30분 * 60초 * TICK_RATE 만큼 미리 잡아 재할당을 없앤다.
        /// </summary>
        public const int PRESIZE_MINUTES = 30;
    }

    /// <summary>
    /// 재생 가능 여부 판정 결과.
    /// </summary>
    public enum ReplayCompat
    {
        /// <summary>재생 가능.</summary>
        Ok = 0,

        /// <summary>파일이 비었거나 역직렬화 실패.</summary>
        Corrupt = 1,

        /// <summary>포맷 구조 버전 불일치 → 마이그레이션 필요.</summary>
        FormatMismatch = 2,

        /// <summary>다른 빌드에서 녹화됨 → 시뮬 코드가 다를 수 있다. <b>재생 거부</b>(배포 빌드용).</summary>
        BuildMismatch = 3,

        /// <summary>빌드는 같지만 SO 데이터가 다르다 (에디터에서 수치만 고친 경우 등).</summary>
        DataMismatch = 4,

        /// <summary>녹화 중 커맨드 밖 상태 변경이 있었다 (치트 등).</summary>
        Invalidated = 5,

        /// <summary>커맨드 스트림이 비어 있다 (녹화 실패).</summary>
        NoInput = 6,

        /// <summary>
        /// 다른 검사는 통과했지만 <b>데이터 지문을 비교할 수 없었다</b> (게임 데이터 미로드).
        ///
        /// 왜 별도 결과인가 — 이걸 <see cref="Ok"/> 로 뭉치면 "검사를 못 했는데 통과"가 된다.
        /// 실제로 Play 모드 밖(에디터 점검 도구)에서는 <c>GameDataManager</c> 가 null 이라
        /// 항상 이 경로를 탄다. 조용히 Ok 로 보고하면 지문 장치 자체가 무의미해진다.
        ///
        /// 재생 진입은 Play 모드에서 일어나므로 실제 재생 시에는 정상 판정된다.
        /// </summary>
        DataUnknown = 7,

        /// <summary>
        /// 다른 빌드에서 녹화됐지만 <b>에디터에서 열었다</b> → 경고 후 재생 허용.
        ///
        /// <para>왜 <see cref="BuildMismatch"/> 와 등급을 나눴나 (2026-08-29):
        /// 에디터에서 만든 빌드로 녹화한 파일이 <b>어디서도 열리지 않았다</b> —
        /// 에디터는 BuildId 가 항상 <c>"editor"</c> 라 불일치로 거부하고,
        /// 빌드에는 재생 진입점 자체가 없다(<c>ReplayBoot</c> 는 EditorPrefs 로 경로를 받는다).
        /// 즉 빌드 녹화 파일이 생산만 되고 아무 데서도 검증되지 않는 상태였다.</para>
        ///
        /// <para><c>ReplayFingerprint.GetBuildId</c> 의 판단 근거를 그대로 적용한 결과다 —
        /// <b>"거부는 배포 빌드용 장치, 해시 비교는 개발용 장치"</b>.
        /// 코드가 달라 발산하면 그 사실이 <b>발산 리포트로 드러나는 것이 거부보다 쓸모 있다</b>
        /// (어느 틱에서 갈렸는지 알려주는 게 목적이므로).</para>
        ///
        /// <para>2026-11-13 (H3-REPLAYVER): 배포 빌드에서도 같은 <see cref="ReplayConst.REPLAY_VERSION"/> 이면
        /// 이 등급(경고 후 재생 = 목록 노랑)이다. 확실히 갈리는 변경은 버전으로 <see cref="VersionMismatch"/> 가 막는다.
        /// 그래서 <see cref="BuildMismatch"/> 는 더 이상 나오지 않는다.</para>
        /// </summary>
        BuildDiffers = 8,

        /// <summary>
        /// 리플레이 호환 버전이 다르다 (2026-11-13, H3-REPLAYVER) — 재생 결과가 갈리는 변경이 선언됐다. <b>관전 불가.</b>
        /// 에디터에서만 경고 후 재생을 허용한다 (desync 조사용 — 발산 리포트가 쓸모 있다).
        /// </summary>
        VersionMismatch = 9
    }

    /// <summary>
    /// 유저 목록 표시 단계 (2026-11-13, H3-REPLAYVER). 판정은 <see cref="ReplayManager.GetTier"/> 한 곳.
    /// </summary>
    public enum ReplayTier
    {
        /// <summary>초록 — 같은 빌드이거나 시뮬 코드 지문이 같다.</summary>
        Playable = 0,

        /// <summary>노랑 — 버전 번호는 같지만 빌드·시뮬 코드가 다르다. 재생은 되지만 어긋날 수 있다.</summary>
        Uncertain = 1,

        /// <summary>빨강 — 관전 불가 (버전 다름 · 데이터 다름 · 포맷 다름 등).</summary>
        Blocked = 2
    }
}
