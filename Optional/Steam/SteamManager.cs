using System;
using UnityEngine;
using Steamworks;
using LockstepKit.Core;

namespace LockstepKit.Optional.Steam
{
    /// <summary>
    /// Steamworks 초기화 · 콜백 펌프 래퍼.
    ///
    /// ── 이 클래스의 위치 ────────────────────────────────────────────────
    /// ThirdParty 수정 가드 대상이므로 <c>Packages/com.rlabrecque.steamworks.net/</c> 원본은
    /// 손대지 않고 여기서 감싼다. 프로젝트 코드는 <c>Steamworks</c> 를 직접 부르지 말고
    /// 이 래퍼(또는 앞으로 추가될 트랜스포트/로비 어댑터)를 경유한다.
    ///
    /// ── 결정론 ──────────────────────────────────────────────────────────
    /// 여기는 Unity 어댑터 영역이다. Steam 상태(빌드 ID·베타명·persona)는 클라마다 다를 수 있으므로
    /// <b>시뮬레이션 분기·수치·순서에 절대 넣지 않는다.</b> 소비처는 버전 게이트 · 진단 · 표시뿐이다.
    ///
    /// ── 로그 ────────────────────────────────────────────────────────────
    /// 출력은 전부 <see cref="lk_DebugLogger"/> 경유(<see cref="lk_LogCat.Network"/>).
    /// 기본값 OFF 라 아무것도 켜지 않은 빌드는 조용하다. 초기화 실패만 LogError(항상 출력)로 남긴다.
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class lk_SteamManager : MonoBehaviour
    {
        // ──────────────────────────────────────────────────────────────
        // 스팀웍스 App ID. 프로젝트 루트 steam_appid.txt 와 반드시 같은 값이어야 한다.
        // 두 값이 어긋나면 에디터는 txt 를, 배포 빌드는 여기를 따라가므로 환경별로 다른 앱에 붙는다.
        //
        // 🔴 steam_appid.txt 는 depot 제외 대상 — 배포 빌드에 딸려가면 App ID 검사를 우회한다.
        //    (txt 가 있으면 스팀 경유 실행이 아니어도 Init 이 통과해 버린다)
        //
        // 0 을 넣으면 초기화를 통째로 건너뛴다 — 스팀 없이 돌려야 할 때의 탈출구.
        // const 가 아닌 것은 의도 — const 0 이면 컴파일러가 아래를 "도달 불가" 로 보고 CS0162 를 낸다.
        // ──────────────────────────────────────────────────────────────
        public static readonly uint APP_ID = 480; // Spacewar 테스트 AppId — 실제 프로젝트 AppId로 교체하세요

        private static lk_SteamManager _instance;
        private static bool _everInitialized;

        /// <summary>SteamAPI 가 살아 있는가. 모든 Steam 호출은 이걸 먼저 확인한다.</summary>
        public static bool IsInitialized { get; private set; }

        /// <summary>초기화 실패 사유. 성공이면 빈 문자열.</summary>
        public static string InitError { get; private set; } = string.Empty;

        /// <summary>
        /// 스팀 오버레이가 게임 위에 떠 있는가. 스팀 미초기화·에디터면 항상 false
        /// (에디터에는 오버레이가 훅되지 않으므로 콜백 자체가 오지 않는다).
        /// </summary>
        public static bool IsOverlayActive { get; private set; }

        private Callback<GameOverlayActivated_t> _overlayActivated;

        private static void OnGameOverlayActivated(GameOverlayActivated_t cb)
        {
            IsOverlayActive = cb.m_bActive != 0;
            lk_DebugLogger.Log(lk_LogCat.Network,
                $"[Steam] 오버레이 {(IsOverlayActive ? "열림" : "닫힘")}");
        }

        // ──────────────────────────────────────────────────────────────
        // 부트스트랩
        // ──────────────────────────────────────────────────────────────

        /// <summary>
        /// 스팀을 거치지 않고 exe 를 직접 실행한 경우 스팀 경유로 재실행시킨다.
        /// <b>Init 보다 먼저</b> 불려야 하므로 스플래시 전 진입점을 쓴다.
        /// 에디터에서는 호출하면 안 된다(재실행 대상이 없다).
        /// </summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSplashScreen)]
        private static void Bootstrap()
        {
            // 🔑 이 진입점은 BeforeSplashScreen 이라 lk_DebugFlags 의 BeforeSceneLoad 초기화보다 앞선다
            // (실측 2026-09-11: 배포 빌드 로그에 "[Steam] 초기화 성공" 이 통째로 빠져 있었다).
            // 먼저 부르지 않으면 여기서 내는 로그가 전부 코드 기본값(꺼짐)에 걸려 조용히 사라진다.
            // 에디터에서는 다른 경로가 이미 로드해둬서 멀쩡히 보이므로 더 헷갈린다.
            lk_DebugFlags.EnsureLoaded();

            // ── -nosteam ────────────────────────────────────────────────
            // 로컬 빌드로 멀티 클라이언트 테스트를 할 때 쓴다.
            //
            // 🔑 이게 없으면 로컬 빌드를 직접 실행할 방법이 없다 — RestartAppIfNecessary 가
            // 스팀으로 튕겨내고, 스팀은 한 계정당 한 인스턴스만 띄우므로 2클라가 성립하지 않는다.
            // steam_appid.txt 를 빌드 옆에 두는 우회는 스팀에 붙어버려서
            // ①2번째 인스턴스 Init 실패 로그 ②스팀 설치본과 충돌 이 따라온다.
            //
            // 스팀이 실행하는 배포 빌드에는 이 인자가 절대 붙지 않으므로 배포에 영향이 없다.
            // (실행 옵션의 '인수' 칸은 비어 있다.)
            foreach (string arg in System.Environment.GetCommandLineArgs())
            {
                if (!string.Equals(arg, "-nosteam", System.StringComparison.OrdinalIgnoreCase)) continue;

                lk_DebugLogger.LogWarning(lk_LogCat.Network,
                    "[Steam] -nosteam 인자로 스팀을 사용하지 않는다. " +
                    "로비 매칭·오버레이 등 스팀 기능은 동작하지 않는다 (로컬 멀티 클라이언트 테스트용).");
                return;
            }

            if (APP_ID == 0)
            {
                lk_DebugLogger.LogWarning(lk_LogCat.Network,
                    "[Steam] APP_ID 가 0 이라 초기화를 건너뛴다. lk_SteamManager.APP_ID 를 실제 App ID 로 교체할 것.");
                return;
            }

#if UNITY_EDITOR
            // 에디터에서 어느 앱으로 붙을지는 프로젝트 루트 steam_appid.txt 가 정한다(여기 APP_ID 가 아니다).
            // 파일이 없으면 "스팀 없이 작업 중" 이라는 뜻으로 보고 조용히 건너뛴다.
            //
            // 🔑 이게 필요한 이유 — 한 PC·한 계정으로 같은 App ID 를 두 군데서 주장할 수 없다.
            //   · 에디터 Play 중이면 스팀이 "실행 중" 으로 보고 그 앱의 설치·업데이트를 막는다
            //   · ParrelSync 2클라 desync 검증은 LiteNetLib 로 도는데, 두 인스턴스가 각자
            //     스팀에 붙으려다 두 번째가 실패해 에러 로그만 남는다
            // 전환은 Steam 에디터 설정에서 변경하세요.
            if (!System.IO.File.Exists(
                    System.IO.Path.Combine(System.IO.Directory.GetCurrentDirectory(), "steam_appid.txt")))
            {
                lk_DebugLogger.Log(lk_LogCat.Network,
                    "[Steam] steam_appid.txt 가 없어 초기화를 건너뛴다 (에디터 스팀 비활성). " +
                    "필요하면 Steam 에디터 설정에서 켤 것.");
                return;
            }
#endif

#if !UNITY_EDITOR
            try
            {
                if (SteamAPI.RestartAppIfNecessary(new AppId_t(APP_ID)))
                {
                    // 스팀을 거치지 않고 exe 를 직접 실행했다. 스팀 클라이언트가 우리를 다시 띄우므로
                    // 이 프로세스는 즉시 종료한다 — 정상 동작이다.
                    //
                    // 🔑 이 로그가 없으면 진단이 불가능하다 (실측 2026-09-11).
                    // 씬 로드 전(BeforeSplashScreen)에 Quit 하므로 Player.log 에는
                    // 엔진 초기화 직후 바로 Shutdown 만 남아 <b>크래시와 구분되지 않는다.</b>
                    // 게다가 스팀 쪽 실행 옵션이 잘못돼 있으면 재실행도 실패해서
                    // ("잘못된 게임 구성") 게임이 영영 안 뜨는 것처럼 보인다.
                    lk_DebugLogger.LogWarning(lk_LogCat.Network,
                        $"[Steam] 스팀을 거치지 않은 실행이라 종료한다. 스팀이 App {APP_ID} 를 다시 띄운다. " +
                        "여기서 게임이 안 뜨면 스팀웍스의 실행 옵션(설치 > 일반 설치)을 확인할 것.");

                    Application.Quit();
                    return;
                }
            }
            catch (DllNotFoundException e)
            {
                lk_DebugLogger.LogError(lk_LogCat.Network,
                    $"[Steam] steam_api64.dll 을 찾지 못했다. 빌드 산출물 옆에 있는지 확인할 것 — {e.Message}");
                return;
            }
#endif

            var go = new GameObject("lk_SteamManager");
            DontDestroyOnLoad(go);
            go.AddComponent<lk_SteamManager>();
        }

        private void Awake()
        {
            if (_instance != null)
            {
                Destroy(gameObject);
                return;
            }
            _instance = this;

            // 도메인 리로드로 static 이 날아가도 네이티브 쪽은 살아 있을 수 있다.
            if (_everInitialized)
            {
                lk_DebugLogger.LogWarning(lk_LogCat.Network,
                    "[Steam] 이미 한 번 초기화된 세션이다. 에디터라면 Play 를 다시 눌러 볼 것.");
                return;
            }

            // 네이티브 구조체 정렬이 어긋나면 콜백이 조용히 쓰레기값을 돌려준다. 먼저 걸러낸다.
            if (!Packsize.Test())
            {
                InitError = "Packsize.Test 실패 — steam_api 바이너리와 플랫폼 조합이 어긋났다.";
                lk_DebugLogger.LogError(lk_LogCat.Network, $"[Steam] {InitError}");
                return;
            }

            // InitEx 는 실패 사유를 문자열로 준다. Init() 은 bool 만 줘서 원인 추적이 안 된다.
            ESteamAPIInitResult result = SteamAPI.InitEx(out string errMsg);
            IsInitialized = result == ESteamAPIInitResult.k_ESteamAPIInitResult_OK;

            // 성공했을 때만 세운다. 실패까지 기록하면 원인을 고친 뒤에도 Unity 를 재시작해야
            // 다시 시도할 수 있어 진단이 느려진다. 초기화에 성공한 적이 없으면 네이티브 쪽에
            // 정리할 상태도 없으므로 재시도가 안전하다.
            if (IsInitialized) _everInitialized = true;

            if (!IsInitialized)
            {
                InitError = $"{result} — {errMsg}";
                lk_DebugLogger.LogError(lk_LogCat.Network,
                    $"[Steam] 초기화 실패: {InitError}\n" +
                    $"  · 로그인한 계정이 App {APP_ID} 라이선스를 갖고 있는가 — 스팀 라이브러리에 보이는지 확인\n" +
                    "  · 스팀 클라이언트가 실행 중이고 로그인돼 있는가 (오프라인 모드 아닌가)\n" +
                    "  · Unity 와 스팀의 권한 수준이 같은가 (한쪽만 관리자로 실행하면 붙지 못한다)\n" +
                    "  · 프로젝트 루트 steam_appid.txt 가 APP_ID 와 같은가 (에디터 실행 시 필요)");
                return;
            }

            // 오버레이 열림/닫힘 통지. 1인 플레이 자동 일시정지(게임 쪽 일시정지 게이트)가
            // "도움말 오버레이가 닫힌 순간" 을 아는 유일하게 확실한 신호다.
            // ⚠️ 콜백은 아래 Update 의 RunCallbacks 로만 들어온다 — 펌프가 멈추면 이 값도 멈춘다.
            _overlayActivated = Callback<GameOverlayActivated_t>.Create(OnGameOverlayActivated);

            // 🔑 수집 데이터의 실명 게이트(R-16)에 채널을 밀어넣는다.
            // 여기가 유일한 주입 지점이다 — 초기화 실패 시 null 로 남아 익명이 되는 것이 의도다.
            lk_PrivacyMode.SteamBetaBranch = GetCurrentBetaName();

            // [JU7-5] 기본 언어는 스팀 게임 언어가 아니라 OS 시스템 언어 — lk_Loc 이 설정을 읽을 때 정한다.

            // 🔑 버전 게이트 소스(R-7). 스팀에서 받은 빌드가 아니면 0 이라
            //   Core 쪽에서 "dev" 로 떨어진다 — 에디터+로컬 빌드 혼합 테스트가 그대로 산다.
            lk_BuildVersion.SteamBuildId = GetAppBuildId();

            // 제보 코드를 계정 단위로 맞춘다 — 로컬 파일만 쓰면 PC 를 바꾸는 순간
            //   다른 코드가 되어 같은 사람의 제보가 두 사람으로 갈린다.
            lk_CloudStorage.Backend = new lk_SteamCloudStorage();
            lk_ReporterCode.SyncWithCloud();
            lk_UserSettings.SyncWithCloud();

            // 유실되지 않는 카운터 — 드라이브 업로드가 실패해도 분모가 남는다.
            lk_Telemetry.Sink = new lk_SteamStats();

            // 부팅 직후 쓰기가 거부될 수 있어 재시도 타이머를 켠다 (아래 Update).
            _nextCloudRetryTime = Time.unscaledTime + CLOUD_RETRY_INTERVAL;

            // buildId / beta 를 여기서 같이 찍는다 — 이 둘이 "스팀이 배포한 빌드인가" 의 판별자다.
            //   · 로컬 빌드·에디터        → buildId=0, beta=''
            //   · 스팀 배포본(default)    → buildId=<빌드번호>, beta=''
            //   · 스팀 배포본(베타 브랜치) → buildId=<빌드번호>, beta='internal-qa'
            // 제보를 받았을 때 "어느 빌드인가" 를 되묻지 않아도 되는 최소 정보다.
            lk_DebugLogger.Log(lk_LogCat.Network,
                $"[Steam] 초기화 성공 · appId={SteamUtils.GetAppID()} persona={SteamFriends.GetPersonaName()} " +
                $"buildId={GetAppBuildId()} beta='{GetCurrentBetaName()}' " +
                $"수집={lk_PrivacyMode.Describe()} " +
                $"코드클라우드={lk_SteamCloudStorage.DescribeAvailability()}");
        }

        // ── 클라우드 쓰기 재시도 ──────────────────────────────────────
        //   🔑 부팅 직후 <b>IsCloudEnabled 가 참인데도 FileWrite 가 거부</b>되는
        //   사례를 실측했다(2026-09-14). 한 번 실패하고 끝내면 그 PC 의
        //   제보 코드·유저명이 <b>영영 안 올라간다.</b>
        private const float CLOUD_RETRY_INTERVAL = 5f;
        private float _nextCloudRetryTime;

        private void Update()
        {
            if (!IsInitialized) return;

            // 콜백/콜리절트 디스패치. 메인 스레드에서 매 프레임 펌프해야 한다.
            // 틱이 아니라 프레임 단위인 것은 의도 — Steam 상태는 sim 에 들어가지 않는다.
            SteamAPI.RunCallbacks();

            if (!lk_CloudStorage.HasPendingWrites) return;
            if (Time.unscaledTime < _nextCloudRetryTime) return;

            _nextCloudRetryTime = Time.unscaledTime + CLOUD_RETRY_INTERVAL;
            lk_CloudStorage.RetryPendingWrites();
        }

        private void OnDestroy()
        {
            if (_instance != this) return;
            _instance = null;

            if (!IsInitialized) return;
            IsInitialized = false;
            IsOverlayActive = false;   // static 이라 다음 Play 로 새지 않게 내려놓는다
            _overlayActivated?.Dispose();
            _overlayActivated = null;
            SteamAPI.Shutdown();
        }

        // ──────────────────────────────────────────────────────────────
        // 빌드 식별 — §8-4 _gameVersion 스탬프 / §5.4 빌드 채널 분기의 입력
        // ──────────────────────────────────────────────────────────────

        /// <summary>
        /// 스팀이 관리하는 빌드 ID. 패치마다 자동으로 바뀌므로 버전 게이트 소스로 그대로 쓸 수 있다.
        /// <b>스팀에서 내려받은 빌드가 아니면 0</b> — 에디터·로컬 빌드는 SVN 리비전으로 폴백한다.
        /// </summary>
        public static int GetAppBuildId()
        {
            return IsInitialized ? SteamApps.GetAppBuildId() : 0;
        }

        // ──────────────────────────────────────────────────────────────
        // 오버레이 — 게임 위에 스팀 브라우저를 띄운다 (유저 매뉴얼 · 외부 링크)
        // ──────────────────────────────────────────────────────────────

        /// <summary>
        /// 스팀 오버레이 브라우저로 웹 페이지를 연다. 열었으면 true.
        ///
        /// <b>false 를 돌려주면 호출부가 외부 브라우저로 폴백해야 한다</b> —
        /// 스팀 미실행 · 오버레이 비활성 · 에디터가 전부 여기로 떨어진다.
        ///
        /// ⚠️ 오버레이는 <b>http/https 만</b> 연다. <c>file://</c> 로컬 파일은 열지 못한다.
        /// ⚠️ 에디터 프로세스에는 오버레이가 훅되지 않는다 — 부르면 아무 일도 일어나지 않고
        ///    실패 통보도 없다. 그래서 여기서 미리 걸러 낸다(검증은 빌드에서만 가능).
        /// </summary>
        public static bool TryOpenOverlayWebPage(string url)
        {
            if (string.IsNullOrEmpty(url)) return false;
            if (!IsInitialized) return false;

#if UNITY_EDITOR
            // 에디터에서는 오버레이가 뜨지 않는다. true 를 주면 클릭이 통째로 먹통이 된다.
            return false;
#else
            // 오버레이를 꺼 둔 사용자가 있다. ActivateGameOverlayToWebPage 는 실패해도
            // 아무것도 돌려주지 않으므로, 이 검사를 빼면 폴백이 영영 걸리지 않는다.
            if (!SteamUtils.IsOverlayEnabled()) return false;

            SteamFriends.ActivateGameOverlayToWebPage(url);
            return true;
#endif
        }

        /// <summary>
        /// 현재 베타 브랜치명. public 브랜치면 false 를 돌려주고 빈 문자열이 된다.
        /// "internal-qa" 판별로 실명/익명 분기를 런타임에 처리 → 빌드를 하나만 만들면 된다.
        /// </summary>
        public static string GetCurrentBetaName()
        {
            if (!IsInitialized) return string.Empty;
            return SteamApps.GetCurrentBetaName(out string name, 128) ? name : string.Empty;
        }
    }
}
