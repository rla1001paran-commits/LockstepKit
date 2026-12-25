using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;
using LockstepKit.Playtest.Audio;
using LockstepKit.Playtest.Rendering;

namespace LockstepKit.Playtest
{
    public sealed class PlaytestLaunchOptions
    {
        public bool StartAiVsAi;
        public string NetHost;
        public int NetPort = 7777;
        public string PlayerName = "Player1";
        public string WindowPos = ""; // "left" | "right" | "tl" | "tr" | "bl" | "br" | ""
        public int InitialSpeed = 1;
        public string LogDir = "";
        public int ExpectedPlayers = 2;
        public bool HeadlessNet;
        public string CaptureDir = "";
        public string RecordBattleDir = "";
        public bool IsNetworkMode => !string.IsNullOrEmpty(NetHost);
    }

    public sealed class PlaytestForm : Form
    {
        private readonly PlaytestLaunchOptions _opt;
        private readonly PlaytestSession _localSession;
        private readonly NetworkPlaytestSession _netSession;

        private readonly OpenGlViewport _glView;
        private readonly Timer _frameTimer;
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private double _lastFrameSec;

        // OpenGL v4.0 미니멀 HUD 상태
        private readonly GlHudState _hud = new GlHudState();
        private readonly HashSet<int> _selectedIds = new HashSet<int>();
        private readonly HashSet<int>[] _customGroups = { new HashSet<int>(), new HashSet<int>(), new HashSet<int>(), new HashSet<int>() };
        private readonly HashSet<Keys> _heldKeys = new HashSet<Keys>();

        // 입력 / 카메라 / 방사형 꼭짓점 드래그 상태
        private bool _isDragging;
        private bool _isMinimapDragging;
        private int _draggedRadialSlot = -1;
        private readonly int[] _lastMix = { 85, 65, 55, 45, 75, 75, 65, 60, 50, 45, 50, 45 };
        private Point _dragStart;
        private Point _dragCurrent;
        private bool _isCameraPanning;
        private Point _panLastMouse;
        private Point _lastMousePos;
        private readonly List<GlClickPulse> _pulses = new List<GlClickPulse>(16);
        private bool _initialAutoPolicySent;
        private int _captureStage;
        private int _recordStage;
        private int _recordFrame;
        private int _recordChapterFrame;
        private int _recordSeekStartTick;
        private int _recordQuietFrames;
        private bool _fogOfWarEnabled = true;

        // 제로 에셋 실시간 프로시저럴 오디오 (BGM + 스테레오 SFX)
        private readonly ProceduralAudioEngine _audio;
        private int _lastAudioTick = -1;
        private int _lastWinnerAudio;
        private float _audioCombatSmooth;
        private readonly Dictionary<int, (UnitKind kind, bool underBuild, int ownerId, int xMm, int yMm)> _prevAudioUnits
            = new Dictionary<int, (UnitKind, bool, int, int, int)>(256);

        private static readonly Keys[] CombatKeysCmd = { Keys.Q, Keys.W, Keys.E, Keys.R, Keys.F, Keys.D };
        private static readonly Keys[] CombatKeysWasd = { Keys.R, Keys.T, Keys.Y, Keys.U, Keys.G, Keys.H };

        private static readonly Keys[] PopKeysCmd = { Keys.Q, Keys.W, Keys.E, Keys.R, Keys.A, Keys.S };
        private static readonly Keys[] PopKeysWasd = { Keys.R, Keys.T, Keys.Y, Keys.U, Keys.G, Keys.H };

        public PlaytestForm(PlaytestLaunchOptions opt = null)
        {
            _opt = opt ?? new PlaytestLaunchOptions();

            BackColor = Color.FromArgb(13, 18, 27);
            KeyPreview = true;
            MinimumSize = new Size(920, 600);

            if (_opt.IsNetworkMode)
            {
                Text = $"LockstepKit 3D OpenGL HUD v4.0 [{_opt.PlayerName}] — UDP {_opt.NetHost}:{_opt.NetPort}";
                _netSession = new NetworkPlaytestSession(_opt.NetHost, _opt.NetPort, _opt.PlayerName, _opt.StartAiVsAi, _opt.LogDir, _opt.ExpectedPlayers);
                _netSession.SpeedMultiplier = Math.Max(1, _opt.InitialSpeed);
            }
            else
            {
                Text = "LockstepKit 3D OpenGL HUD v4.0 — Minimalist Unit-Control RTS";
                _localSession = new PlaytestSession();
                _localSession.SpeedMultiplier = Math.Max(1, _opt.InitialSpeed);
            }

            ApplyWindowPlacement();

            // ── 전체 창을 채우는 3D OpenGL 뷰포트 + 2D 오소그래픽 플로팅 HUD ──
            _glView = new OpenGlViewport { Dock = DockStyle.Fill };
            _glView.MouseDown += OnViewMouseDown;
            _glView.MouseMove += OnViewMouseMove;
            _glView.MouseUp += OnViewMouseUp;
            _glView.MouseDoubleClick += OnViewDoubleClick;
            _glView.MouseWheel += OnViewMouseWheel;
            Controls.Add(_glView);

            KeyDown += OnFormKeyDown;
            KeyUp += OnFormKeyUp;
            Deactivate += (_, __) =>
            {
                _heldKeys.Clear();
                _draggedRadialSlot = -1;
                _hud.ActiveRadialVertexSlot = -1;
                _isMinimapDragging = false;
            };
            FormClosed += (_, __) =>
            {
                _frameTimer?.Stop();
                _audio?.Dispose();
                _localSession?.Dispose();
                _netSession?.Dispose();
            };

            // 헤드리스/자동캡처가 아닌 일반 플레이 창에서만 제로-에셋 오디오 엔진 가동
            if (string.IsNullOrEmpty(_opt.CaptureDir))
                _audio = new ProceduralAudioEngine();

            if (!_opt.IsNetworkMode && _opt.StartAiVsAi)
                StartAiVsAiMatch();

            _lastFrameSec = _clock.Elapsed.TotalSeconds;
            _frameTimer = new Timer { Interval = 16 };
            _frameTimer.Tick += OnFrameTick;
            _frameTimer.Start();
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if ((keyData & Keys.KeyCode) == Keys.Tab)
            {
                HandleUnitKindTabCycle();
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        private void ApplyWindowPlacement()
        {
            var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
            if (string.Equals(_opt.WindowPos, "left", StringComparison.OrdinalIgnoreCase))
            {
                StartPosition = FormStartPosition.Manual;
                int w = Math.Max(640, area.Width / 2 - 8);
                int h = Math.Min(900, area.Height - 40);
                Bounds = new Rectangle(area.Left + 4, area.Top + (area.Height - h) / 2, w, h);
            }
            else if (string.Equals(_opt.WindowPos, "right", StringComparison.OrdinalIgnoreCase))
            {
                StartPosition = FormStartPosition.Manual;
                int w = Math.Max(640, area.Width / 2 - 8);
                int h = Math.Min(900, area.Height - 40);
                Bounds = new Rectangle(area.Left + area.Width / 2 + 4, area.Top + (area.Height - h) / 2, w, h);
            }
            else if (string.Equals(_opt.WindowPos, "tl", StringComparison.OrdinalIgnoreCase)
                  || string.Equals(_opt.WindowPos, "tr", StringComparison.OrdinalIgnoreCase)
                  || string.Equals(_opt.WindowPos, "bl", StringComparison.OrdinalIgnoreCase)
                  || string.Equals(_opt.WindowPos, "br", StringComparison.OrdinalIgnoreCase))
            {
                StartPosition = FormStartPosition.Manual;
                int hw = Math.Max(520, area.Width / 2 - 4);
                int hh = Math.Max(380, area.Height / 2 - 4);
                bool isRight = _opt.WindowPos.EndsWith("r", StringComparison.OrdinalIgnoreCase);
                bool isBottom = _opt.WindowPos.StartsWith("b", StringComparison.OrdinalIgnoreCase);
                Bounds = new Rectangle(area.Left + (isRight ? hw + 4 : 2), area.Top + (isBottom ? hh + 4 : 2), hw, hh);
            }
            else
            {
                Width = Math.Min(1600, area.Width - 40);
                Height = Math.Min(940, area.Height - 40);
                StartPosition = FormStartPosition.CenterScreen;
            }
        }

        #region 세션 통합 접근자

        private SessionMode CurrentMode => _opt.IsNetworkMode ? _netSession.Mode : _localSession.Mode;
        private PlaytestRtsSystem ActiveSystem => _opt.IsNetworkMode ? _netSession.ActiveSystem : _localSession.ActiveSystem;
        private float InterpFactor => _opt.IsNetworkMode ? _netSession.InterpolationFactor : _localSession.InterpolationFactor;
        private int ControlledPlayerId => _opt.IsNetworkMode ? Math.Max(1, _netSession.LocalPlayerId) : _localSession.ViewedPlayerId;
        private int CurrentTick => _opt.IsNetworkMode ? _netSession.CurrentTick : _localSession.CurrentTick;
        private int DesyncCount => _opt.IsNetworkMode ? _netSession.DesyncCount : _localSession.DesyncCount;

        private void IssueMove(int[] ids, int x, int y, bool attackMove) { if (_opt.IsNetworkMode) _netSession.IssueMove(ids, x, y, attackMove); else _localSession.IssueMove(ids, x, y, attackMove); }
        private void IssueAttack(int[] ids, int targetId) { if (_opt.IsNetworkMode) _netSession.IssueAttack(ids, targetId); else _localSession.IssueAttack(ids, targetId); }
        private void IssueHoldPosition(int[] ids) { if (_opt.IsNetworkMode) _netSession.IssueHoldPosition(ids); else _localSession.IssueHoldPosition(ids); }
        private void IssueFormationOrRetreat(int[] ids, byte mode) { if (_opt.IsNetworkMode) _netSession.IssueFormationOrRetreat(ids, mode); else _localSession.IssueFormationOrRetreat(ids, mode); }
        private void IssueSetRally(int x, int y) { if (_opt.IsNetworkMode) _netSession.IssueSetRally(x, y); else _localSession.IssueSetRally(x, y); }
        private void IssueGather(int[] ids, int nodeId) { if (_opt.IsNetworkMode) _netSession.IssueGather(ids, nodeId); else _localSession.IssueGather(ids, nodeId); }
        private void IssueBuild(int[] ids, UnitKind kind, int x, int y) { if (_opt.IsNetworkMode) _netSession.IssueBuild(ids, kind, x, y); else _localSession.IssueBuild(ids, kind, x, y); }
        private void IssueConstructAssist(int[] ids, int bldgId) { if (_opt.IsNetworkMode) _netSession.IssueConstructAssist(ids, bldgId); else _localSession.IssueConstructAssist(ids, bldgId); }
        private void IssueAutoConstructAssist(int bldgId) { if (_opt.IsNetworkMode) _netSession.IssueAutoConstructAssist(bldgId); else _localSession.IssueAutoConstructAssist(bldgId); }
        private void IssueHeal(int[] ids) { if (_opt.IsNetworkMode) _netSession.IssueHeal(ids); else _localSession.IssueHeal(ids); }
        private void IssueCancelOrDestroyBuilding(int bldgId) { if (_opt.IsNetworkMode) _netSession.IssueCancelOrDestroyBuilding(bldgId); else _localSession.IssueCancelOrDestroyBuilding(bldgId); }
        private void IssueRepairBuilding(int bldgId) { if (_opt.IsNetworkMode) _netSession.IssueRepairBuilding(bldgId); else _localSession.IssueRepairBuilding(bldgId); }
        private void IssueResearchAction(byte action, byte kind) { if (_opt.IsNetworkMode) _netSession.IssueResearchAction(action, kind); else _localSession.IssueResearchAction(action, kind); }
        private void IssueToggleBuildingAutoProd(int bldgId) { if (_opt.IsNetworkMode) _netSession.IssueToggleBuildingAutoProd(bldgId); else _localSession.IssueToggleBuildingAutoProd(bldgId); }
        private void IssueTrainAtBuilding(int bldgId) { if (_opt.IsNetworkMode) _netSession.IssueTrainAtBuilding(bldgId); else _localSession.IssueTrainAtBuilding(bldgId); }
        private void IssueSetRadialMix(bool autoOps, int[] mixPcts, bool autoJoin = true)
        {
            if (_opt.IsNetworkMode) _netSession.IssueSetRadialMix(autoOps, mixPcts, autoJoin);
            else _localSession.IssueSetRadialMix(autoOps, mixPcts, autoJoin);
        }
        private void IssueCancelPlannedBuild(byte index)
        {
            if (_opt.IsNetworkMode) _netSession.IssueCancelPlannedBuild(index);
            else _localSession.IssueCancelPlannedBuild(index);
        }

        #endregion

        #region v4.0 HUD 액션 & 커맨드 실행

        private void ShowToast(string msg)
        {
            _hud.ToastText = msg;
            _hud.ToastTimer = 2.4f;
        }

        private void ClosePopRow()
        {
            _hud.PopRow = HudPopRow.None;
            _hud.SelectedBuildingId = -1;
        }

        private void TogglePopRow(HudPopRow target)
        {
            if (_hud.PopRow == target)
            {
                ClosePopRow();
                return;
            }
            _hud.PopRow = target;
            if (target != HudPopRow.BuildingInspector)
                _hud.SelectedBuildingId = -1;
            if (target != HudPopRow.Build && _hud.TargetMode == HudTargetMode.Build)
                ClearTargetMode();
        }

        private void EnterTargetMode(HudTargetMode mode, UnitKind? buildKind = null)
        {
            if (CurrentMode != SessionMode.Live) return;
            _hud.TargetMode = mode;
            _hud.BuildPlacementKind = buildKind;
            _glView.Cursor = Cursors.Cross;
        }

        private void ClearTargetMode()
        {
            _hud.TargetMode = HudTargetMode.None;
            _hud.BuildPlacementKind = null;
            _glView.Cursor = Cursors.Default;
        }

        private int[] GetActiveCombatSelectionOrAll()
        {
            if (_selectedIds.Count > 0) return ToArray(_selectedIds);
            var rts = ActiveSystem;
            if (rts == null) return Array.Empty<int>();
            int me = ControlledPlayerId;
            var all = new List<int>(32);
            for (int i = 0; i < rts.Units.Count; i++)
            {
                var u = rts.Units[i];
                if (u.OwnerId == me && u.Hp > 0 && PlaytestRtsSystem.IsCombatUnit(u.Kind))
                    all.Add(u.Id);
            }
            return all.ToArray();
        }

        private void ApplyRadialVertexDrag(int slot, int val, bool forceSend)
        {
            if (CurrentMode != SessionMode.Live || slot < 0 || slot >= StarCraftSpecs.MaxMixSlots) return;
            int prev = _lastMix[slot];
            if (!forceSend && Math.Abs(val - prev) < 2) return;
            if (forceSend && val == prev) return;
            _lastMix[slot] = val;
            IssueSetRadialMix(true, _lastMix, true);
        }

        private void ApplyTrianglePreset(int preset)
        {
            if (CurrentMode != SessionMode.Live) return;
            var rts = ActiveSystem;
            if (rts == null) return;

            int me = ControlledPlayerId;
            var race = rts.GetPlayerRace(me);
            var roster = StarCraftSpecs.GetRaceCombatUnits(race);
            int mask = rts.GetUnlockedCombatMask(me);
            int unlockedCount = 0;
            for (int i = 0; i < roster.Length; i++)
                if ((mask & (1 << i)) != 0) unlockedCount++;

            if (unlockedCount < 2)
            {
                ShowToast("생산 건물 완공 후 N각형 비율 프리셋을 사용할 수 있습니다");
                return;
            }

            string name;
            for (int i = 0; i < roster.Length; i++)
            {
                var prod = StarCraftSpecs.GetSpec(roster[i]).ProducerBuilding;
                if (preset == 0) _lastMix[i] = prod == UnitKind.Barracks ? 95 : 25;
                else if (preset == 1) _lastMix[i] = prod == UnitKind.Factory ? 95 : 30;
                else if (preset == 2) _lastMix[i] = prod == UnitKind.Starport ? 95 : 25;
                else _lastMix[i] = 75;
            }
            name = preset == 0 ? "초반 주력 집중" : (preset == 1 ? "중반 기갑·고급 집중" : (preset == 2 ? "공중 함대 집중" : "전 병종 균형"));
            IssueSetRadialMix(true, _lastMix, true);
            ShowToast($"목표 조합 → {name}");
        }

        private void HandleHudAction(HudActionKind action, int param)
        {
            switch (action)
            {
                case HudActionKind.TrianglePreset:
                    ApplyTrianglePreset(param);
                    break;
                case HudActionKind.SelectBucket:
                    SelectRoleBucket(param);
                    break;
                case HudActionKind.CombatCmd:
                    ExecuteCombatCmd(param);
                    break;
                case HudActionKind.TogglePopRow:
                    TogglePopRow((HudPopRow)param);
                    break;
                case HudActionKind.ClosePopRow:
                    ClosePopRow();
                    break;
                case HudActionKind.StartBuildKind:
                    StartBuildPlacement(param);
                    break;
                case HudActionKind.QueueResearch:
                    ExecuteQueueResearch(param);
                    break;
                case HudActionKind.CancelPlannedBuild:
                    if (CurrentMode == SessionMode.Live)
                    {
                        IssueCancelPlannedBuild((byte)Math.Max(0, Math.Min(255, param)));
                        ShowToast("예약 건설 청사진 취소 → 자동 생산 재개");
                    }
                    break;
                case HudActionKind.CancelResearchQueue:
                    if (CurrentMode == SessionMode.Live)
                    {
                        IssueResearchAction(1, 0);
                        ShowToast("연구 예약 취소");
                    }
                    break;
                case HudActionKind.EnterRallyMode:
                    EnterTargetMode(HudTargetMode.Rally);
                    ShowToast("전선 집결지 지점을 좌클릭하세요");
                    break;
                case HudActionKind.InspectBuilding:
                    _hud.SelectedBuildingId = param;
                    _hud.PopRow = HudPopRow.BuildingInspector;
                    FocusCameraOnUnit(param);
                    break;
                case HudActionKind.BuildingAction:
                    ExecuteBuildingAction(param);
                    break;
                case HudActionKind.ToggleSessionPopup:
                    _hud.SessionPopupOpen = !_hud.SessionPopupOpen;
                    break;
                case HudActionKind.SetPreset:
                    _hud.Preset = (HudControlPreset)param;
                    ShowToast(_hud.Preset == HudControlPreset.WasdCamera
                        ? "프리셋: WASD 카메라 (전투 RTYUGH · 건설 B · 연구 I)"
                        : "프리셋: 명령 중심 (전투 QWERFD · 건설 B · 연구 T)");
                    break;
                case HudActionKind.ToggleSpeed:
                    ToggleSpeed();
                    break;
                case HudActionKind.TogglePause:
                    TogglePause();
                    break;
                case HudActionKind.StartReplay:
                    StartReplay();
                    _hud.SessionPopupOpen = false;
                    break;
                case HudActionKind.ToggleFlowField:
                    _glView.ShowFlowFieldDebug = !_glView.ShowFlowFieldDebug;
                    break;
                case HudActionKind.ToggleView:
                    if (!_opt.IsNetworkMode)
                    {
                        _localSession.ViewedPlayerId = _localSession.ViewedPlayerId == 1 ? 2 : 1;
                        _selectedIds.Clear();
                        ClosePopRow();
                        ShowToast($"조작 시점 전환: P{_localSession.ViewedPlayerId}");
                    }
                    break;
                case HudActionKind.ToggleP1Ai:
                    if (!_opt.IsNetworkMode) _localSession.P1AiEnabled = !_localSession.P1AiEnabled;
                    break;
                case HudActionKind.ToggleP2Ai:
                    if (!_opt.IsNetworkMode) _localSession.P2AiEnabled = !_localSession.P2AiEnabled;
                    break;
                case HudActionKind.ToggleNetAi:
                    if (_opt.IsNetworkMode) _netSession.AiEnabled = !_netSession.AiEnabled;
                    break;
                case HudActionKind.StartAiVsAi:
                    StartAiVsAiMatch();
                    _hud.SessionPopupOpen = false;
                    break;
                case HudActionKind.StartNewMatch:
                    StartNewMatch();
                    _hud.SessionPopupOpen = false;
                    break;
                case HudActionKind.SetPlayerRace:
                    if (!_opt.IsNetworkMode)
                    {
                        _localSession.Player1Race = (RaceKind)Math.Max(0, Math.Min(2, param));
                        StartNewMatch();
                        ShowToast($"종족 변경 → {StarCraftSpecs.GetRaceKoreanName(_localSession.Player1Race)}");
                    }
                    break;
                case HudActionKind.SetPlayerCount:
                    if (!_opt.IsNetworkMode)
                    {
                        _localSession.ConfiguredPlayerCount = param;
                        StartNewMatch();
                        ShowToast($"헌터 맵 인원 → {param}인 FFA");
                    }
                    break;
                case HudActionKind.ToggleBgm:
                    if (_audio != null)
                    {
                        _audio.ToggleBgm();
                        _audio.PlaySfx(SfxKind.UiClick, 0.55f);
                        ShowToast(_audio.BgmEnabled ? "합성 BGM 켜짐" : "합성 BGM 꺼짐");
                    }
                    break;
                case HudActionKind.ToggleSfx:
                    if (_audio != null)
                    {
                        _audio.ToggleSfx();
                        if (_audio.SfxEnabled) _audio.PlaySfx(SfxKind.UiClick, 0.65f);
                        ShowToast(_audio.SfxEnabled ? "효과음(SFX) 켜짐" : "효과음(SFX) 꺼짐");
                    }
                    break;
                case HudActionKind.ToggleFogOfWar:
                    _fogOfWarEnabled = !_fogOfWarEnabled;
                    _audio?.PlaySfx(SfxKind.UiClick, 0.55f);
                    ShowToast(_fogOfWarEnabled ? "전장의 안개(Fog of War) 켜짐 (F8)" : "전장의 안개 꺼짐 — 관전 전체 시야 (F8)");
                    break;
                case HudActionKind.ToggleMiniatureShader:
                    _glView.MiniatureShaderEnabled = !_glView.MiniatureShaderEnabled;
                    _audio?.PlaySfx(SfxKind.UiClick, 0.55f);
                    ShowToast(_glView.MiniatureShaderEnabled
                        ? (_glView.IsMiniatureShaderSupported ? "미니어쳐 셰이더 켜짐 (틸트시프트 + 2048 그림자 · F7)" : $"미니어쳐 셰이더 미지원 ({_glView.MiniatureShaderStatus})")
                        : "미니어쳐 셰이더 꺼짐 — 클래식 렌더 (F7)");
                    break;
            }
        }

        private void ExecuteCombatCmd(int idx)
        {
            if (CurrentMode != SessionMode.Live) return;
            var ids = GetActiveCombatSelectionOrAll();
            switch (idx)
            {
                case 0: EnterTargetMode(HudTargetMode.Move); break;
                case 1: EnterTargetMode(HudTargetMode.Attack); break;
                case 2:
                    if (ids.Length > 0) { IssueFormationOrRetreat(ids, 0); _audio?.PlaySfx(SfxKind.CmdMove, 0.55f); ShowToast($"산개 전개 ({ids.Length}기)"); }
                    break;
                case 3:
                    if (ids.Length > 0) { IssueHoldPosition(ids); _audio?.PlaySfx(SfxKind.UiClick, 0.55f); ShowToast($"위치 사수 ({ids.Length}기)"); }
                    break;
                case 4:
                    if (ids.Length > 0) { IssueFormationOrRetreat(ids, 2); _audio?.PlaySfx(SfxKind.CmdMove, 0.6f); ShowToast($"본진 긴급 후퇴 ({ids.Length}기)"); }
                    break;
                case 5:
                    if (ids.Length > 0)
                    {
                        IssueHeal(ids);
                        PlaySmartGimmickSfx(ids);
                        ShowToast("특수 기믹 발동 (스팀·시즈·버로우·마인·스킬/회복)");
                    }
                    break;
            }
        }

        private void StartBuildPlacement(int param)
        {
            if (CurrentMode != SessionMode.Live) return;
            if (param < 0)
            {
                EnterTargetMode(HudTargetMode.Demolish);
                ClosePopRow();
                ShowToast("철거할 아군 건물을 좌클릭하세요");
                return;
            }
            var kind = (UnitKind)param;
            EnterTargetMode(HudTargetMode.Build, kind);
            ClosePopRow();
            var rts = ActiveSystem;
            bool canAfford = rts != null && rts.CanAfford(ControlledPlayerId, kind);
            string name = GlHudRenderer.GetBuildingKoreanName(kind);
            ShowToast(canAfford
                ? $"{name} 배치 위치를 좌클릭하세요"
                : $"{name} 예약 청사진 배치 (자원 자동 선점 후 착공)");
        }

        private void ExecuteQueueResearch(int researchKindIdx)
        {
            if (CurrentMode != SessionMode.Live || researchKindIdx < 0 || researchKindIdx > 3) return;
            IssueResearchAction(0, (byte)researchKindIdx);
            ShowToast($"연구 요청: {GlHudRenderer.GetResearchKoreanName((ResearchKind)researchKindIdx)} (자원 부족 시 자동 예약)");
            ClosePopRow();
        }

        private void ExecuteBuildingAction(int actionIdx)
        {
            if (CurrentMode != SessionMode.Live) return;
            var rts = ActiveSystem;
            var b = rts?.FindUnit(_hud.SelectedBuildingId);
            if (b == null || b.Hp <= 0) { ClosePopRow(); return; }

            switch (actionIdx)
            {
                case 0:
                    IssueRepairBuilding(b.Id);
                    ShowToast($"{GlHudRenderer.GetBuildingKoreanName(b.Kind)} 긴급 수리 (-30A)");
                    break;
                case 1:
                    IssueAutoConstructAssist(b.Id);
                    ShowToast("가장 가까운 여유 일꾼 협동 건설 파견");
                    break;
                case 2:
                    if (b.Kind == UnitKind.Turret)
                    {
                        IssueToggleBuildingAutoProd(b.Id);
                        ShowToast("포탑 사격 상태 전환");
                    }
                    else
                    {
                        IssueTrainAtBuilding(b.Id);
                        ShowToast($"{GlHudRenderer.GetBuildingKoreanName(b.Kind)} 수동 1기 생산 요청");
                    }
                    break;
                case 3:
                    IssueCancelOrDestroyBuilding(b.Id);
                    ClosePopRow();
                    ShowToast(b.IsUnderConstruction ? "건설 취소 (자원 75% 환급)" : "건물 철거");
                    break;
            }
        }

        private bool TryExecutePopRowSlot(int idx)
        {
            if (_hud.PopRow == HudPopRow.Build)
            {
                if (idx < 0 || idx > 5) return false;
                int[] buildParams =
                {
                    (int)UnitKind.Barracks,
                    (int)UnitKind.Factory,
                    (int)UnitKind.Starport,
                    (int)UnitKind.Turret,
                    (int)UnitKind.Base,
                    -1
                };
                StartBuildPlacement(buildParams[idx]);
                return true;
            }
            if (_hud.PopRow == HudPopRow.Research)
            {
                if (idx < 0 || idx > 3) return false;
                ExecuteQueueResearch(idx);
                return true;
            }
            if (_hud.PopRow == HudPopRow.BuildingInspector)
            {
                var b = ActiveSystem?.FindUnit(_hud.SelectedBuildingId);
                if (b == null || b.Hp <= 0) { ClosePopRow(); return false; }
                if (b.IsUnderConstruction)
                {
                    if (idx == 0) { ExecuteBuildingAction(1); return true; }
                    if (idx == 1) { ExecuteBuildingAction(3); return true; }
                    return false;
                }
                if (idx == 0) { ExecuteBuildingAction(0); return true; }
                if (idx == 1) { ExecuteBuildingAction(2); return true; }
                if (idx == 2) { ExecuteBuildingAction(3); return true; }
                return false;
            }
            return false;
        }

        private void HandleUnitKindTabCycle()
        {
            var rts = ActiveSystem;
            if (rts == null) return;
            var order = StarCraftSpecs.GetRaceCombatUnits(rts.GetPlayerRace(ControlledPlayerId));
            var alive = new List<UnitKind>(8);
            for (int i = 0; i < order.Length; i++)
                if (rts.CountUnitsOfKind(ControlledPlayerId, order[i]) > 0) alive.Add(order[i]);
            if (alive.Count == 0) return;

            UnitKind? single = GetSingleSelectedKind(rts);
            if (!single.HasValue) FilterByUnitKind(alive[0]);
            else
            {
                int next = alive.IndexOf(single.Value) + 1;
                if (next >= alive.Count) SelectRoleBucket(0);
                else FilterByUnitKind(alive[next]);
            }
        }

        private UnitKind? GetSingleSelectedKind(PlaytestRtsSystem rts)
        {
            UnitKind? found = null;
            foreach (int id in _selectedIds)
            {
                var u = rts.FindUnit(id);
                if (u == null || u.Hp <= 0 || PlaytestRtsSystem.IsBuilding(u.Kind)) continue;
                if (!found.HasValue) found = u.Kind;
                else if (found.Value != u.Kind) return null;
            }
            return found;
        }

        private void SelectRoleBucket(int bucket)
        {
            var rts = ActiveSystem;
            if (rts == null) return;
            _selectedIds.Clear();
            int me = ControlledPlayerId;
            for (int i = 0; i < rts.Units.Count; i++)
            {
                var u = rts.Units[i];
                if (u.OwnerId != me || u.Hp <= 0 || !PlaytestRtsSystem.IsCombatUnit(u.Kind)) continue;
                var role = StarCraftSpecs.GetSpec(u.Kind).Role;
                bool match = bucket == 0
                    || (bucket == 1 && role == RoleBucket.Frontline)
                    || (bucket == 2 && role == RoleBucket.Ranged)
                    || (bucket == 3 && role == RoleBucket.AirSpecial);
                if (match) _selectedIds.Add(u.Id);
            }
            if (_hud.PopRow == HudPopRow.BuildingInspector) ClosePopRow();
        }

        private void FilterByUnitKind(UnitKind kind)
        {
            var rts = ActiveSystem;
            if (rts == null) return;
            _selectedIds.Clear();
            int me = ControlledPlayerId;
            for (int i = 0; i < rts.Units.Count; i++)
            {
                var u = rts.Units[i];
                if (u.OwnerId == me && u.Hp > 0 && u.Kind == kind)
                    _selectedIds.Add(u.Id);
            }
            if (_hud.PopRow == HudPopRow.BuildingInspector) ClosePopRow();
        }

        private void SaveCustomGroup(int slot)
        {
            if (slot < 0 || slot >= 4) return;
            _customGroups[slot].Clear();
            foreach (int id in _selectedIds) _customGroups[slot].Add(id);
            ShowToast($"부대 {slot + 4} 저장 ({_customGroups[slot].Count}기)");
        }

        private void SelectCustomGroup(int slot)
        {
            if (slot < 0 || slot >= 4 || _customGroups[slot].Count == 0) return;
            var rts = ActiveSystem;
            if (rts == null) return;
            _selectedIds.Clear();
            foreach (int id in _customGroups[slot])
            {
                var u = rts.FindUnit(id);
                if (u != null && u.Hp > 0) _selectedIds.Add(id);
            }
            if (_hud.PopRow == HudPopRow.BuildingInspector) ClosePopRow();
        }

        private void FocusCameraOnBase()
        {
            var rts = ActiveSystem;
            var b = rts?.FindBase(ControlledPlayerId);
            if (b != null)
            {
                _glView.CamX = b.Xmm / 1000f;
                _glView.CamZ = b.Ymm / 1000f;
                _glView.CamDist = 95f;
                _glView.UpdateCameraMatrices();
            }
            else _glView.ResetCamera();
        }

        private void FocusCameraOnUnit(int unitId)
        {
            var u = ActiveSystem?.FindUnit(unitId);
            if (u == null) return;
            _glView.CamX = u.Xmm / 1000f;
            _glView.CamZ = u.Ymm / 1000f;
            _glView.UpdateCameraMatrices();
        }

        private void FocusCameraOnSelectionOrBase()
        {
            var rts = ActiveSystem;
            if (rts != null && _selectedIds.Count > 0)
            {
                long sx = 0, sy = 0; int cnt = 0;
                foreach (int id in _selectedIds)
                {
                    var u = rts.FindUnit(id);
                    if (u != null && u.Hp > 0) { sx += u.Xmm; sy += u.Ymm; cnt++; }
                }
                if (cnt > 0)
                {
                    _glView.CamX = (sx / cnt) / 1000f;
                    _glView.CamZ = (sy / cnt) / 1000f;
                    _glView.UpdateCameraMatrices();
                    return;
                }
            }
            FocusCameraOnBase();
        }

        private void CancelOrReturn(bool clearSelection)
        {
            if (_hud.SessionPopupOpen) { _hud.SessionPopupOpen = false; return; }
            if (_hud.TargetMode != HudTargetMode.None) { ClearTargetMode(); return; }
            if (_hud.PopRow != HudPopRow.None) { ClosePopRow(); return; }
            if (clearSelection) _selectedIds.Clear();
        }

        private void ToggleSpeed()
        {
            int cur = _opt.IsNetworkMode ? _netSession.SpeedMultiplier : _localSession.SpeedMultiplier;
            int next = cur == 1 ? 2 : (cur == 2 ? 4 : (cur == 4 ? 8 : 1));
            if (_opt.IsNetworkMode) _netSession.SpeedMultiplier = next;
            else _localSession.SpeedMultiplier = next;
        }

        private void TogglePause()
        {
            if (_opt.IsNetworkMode) _netSession.IsPaused = !_netSession.IsPaused;
            else _localSession.IsPaused = !_localSession.IsPaused;
        }

        private void StartReplay()
        {
            bool ok = _opt.IsNetworkMode
                ? _netSession.StartReplayFromCurrentMatch()
                : _localSession.StartReplayFromCurrentMatch();
            if (ok)
            {
                _selectedIds.Clear();
                ClearTargetMode();
                ClosePopRow();
                ResetAudioTracking();
            }
        }

        private void StartAiVsAiMatch()
        {
            if (_opt.IsNetworkMode) return;
            _localSession.P1AiEnabled = true;
            _localSession.P2AiEnabled = true;
            if (_localSession.SpeedMultiplier < 2) _localSession.SpeedMultiplier = 2;
            StartNewMatch();
        }

        private void StartNewMatch()
        {
            if (_opt.IsNetworkMode) return;
            _localSession.StartNewLiveMatch();
            _selectedIds.Clear();
            for (int i = 0; i < 4; i++) _customGroups[i].Clear();
            _pulses.Clear();
            ClearTargetMode();
            ClosePopRow();
            _initialAutoPolicySent = false;
            _draggedRadialSlot = -1;
            _hud.ActiveRadialVertexSlot = -1;
            int[] defMix = { 85, 65, 55, 45, 75, 75, 65, 60, 50, 45, 50, 45 };
            Array.Copy(defMix, _lastMix, defMix.Length);
            ResetAudioTracking();
        }

        #endregion

        #region 키보드 입력 (v4.0 듀얼 프리셋 1:1 동등)

        private void OnFormKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Control && e.KeyCode == Keys.A)
            {
                SelectRoleBucket(0);
                e.SuppressKeyPress = true;
                return;
            }

            _heldKeys.Add(e.KeyCode);

            // 시스템 & 세션 팝업
            if (e.KeyCode == Keys.F12) { _hud.SessionPopupOpen = !_hud.SessionPopupOpen; e.SuppressKeyPress = true; return; }
            if (e.KeyCode == Keys.Escape) { CancelOrReturn(clearSelection: true); e.SuppressKeyPress = true; return; }
            if (e.KeyCode == Keys.F7)
            {
                _glView.MiniatureShaderEnabled = !_glView.MiniatureShaderEnabled;
                _audio?.PlaySfx(SfxKind.UiClick, 0.55f);
                ShowToast(_glView.MiniatureShaderEnabled
                    ? (_glView.IsMiniatureShaderSupported ? "미니어쳐 셰이더 켜짐 (틸트시프트 + 2048 그림자 · F7)" : $"미니어쳐 셰이더 미지원 ({_glView.MiniatureShaderStatus})")
                    : "미니어쳐 셰이더 꺼짐 — 클래식 렌더 (F7)");
                e.SuppressKeyPress = true;
                return;
            }
            if (e.KeyCode == Keys.F8)
            {
                _fogOfWarEnabled = !_fogOfWarEnabled;
                _audio?.PlaySfx(SfxKind.UiClick, 0.55f);
                ShowToast(_fogOfWarEnabled ? "전장의 안개(Fog of War) 켜짐 (F8)" : "전장의 안개 꺼짐 — 관전 전체 시야 (F8)");
                e.SuppressKeyPress = true;
                return;
            }
            if (e.KeyCode == Keys.F9) { ToggleSpeed(); e.SuppressKeyPress = true; return; }
            if (e.KeyCode == Keys.F10) { StartReplay(); e.SuppressKeyPress = true; return; }
            if (e.KeyCode == Keys.F11) { _glView.ShowFlowFieldDebug = !_glView.ShowFlowFieldDebug; e.SuppressKeyPress = true; return; }
            if (e.KeyCode == Keys.P) { TogglePause(); return; }
            if (e.KeyCode == Keys.M)
            {
                if (_audio != null)
                {
                    if (e.Shift)
                    {
                        _audio.ToggleBgm();
                        ShowToast(_audio.BgmEnabled ? "합성 BGM 켜짐 (Shift+M)" : "합성 BGM 꺼짐 (Shift+M)");
                    }
                    else
                    {
                        _audio.ToggleMuteAll();
                        ShowToast(_audio.IsMuted ? "전체 오디오 음소거 (M)" : "오디오 음소거 해제 (M)");
                    }
                    if (_audio.SfxEnabled) _audio.PlaySfx(SfxKind.UiClick, 0.55f);
                }
                e.SuppressKeyPress = true;
                return;
            }
            if (_hud.SessionPopupOpen) return;

            // 정삼각형 병력 조합 퀵 점프 (F1~F4)
            if (e.KeyCode == Keys.F1) { ApplyTrianglePreset(0); e.SuppressKeyPress = true; return; }
            if (e.KeyCode == Keys.F2) { ApplyTrianglePreset(1); e.SuppressKeyPress = true; return; }
            if (e.KeyCode == Keys.F3) { ApplyTrianglePreset(2); e.SuppressKeyPress = true; return; }
            if (e.KeyCode == Keys.F4) { ApplyTrianglePreset(3); e.SuppressKeyPress = true; return; }

            // 카메라 포커스
            if (e.KeyCode == Keys.Space) { FocusCameraOnSelectionOrBase(); e.SuppressKeyPress = true; return; }
            if (e.KeyCode == Keys.Home) { FocusCameraOnBase(); return; }

            // 역할군 선택 (` 1 2 3) + 숨은 커스텀 부대 (4~7)
            if (e.KeyCode == Keys.Oemtilde) { SelectRoleBucket(0); return; }
            if (e.KeyCode == Keys.D1) { SelectRoleBucket(1); return; }
            if (e.KeyCode == Keys.D2) { SelectRoleBucket(2); return; }
            if (e.KeyCode == Keys.D3) { SelectRoleBucket(3); return; }
            if (e.KeyCode >= Keys.D4 && e.KeyCode <= Keys.D7)
            {
                int slot = (int)(e.KeyCode - Keys.D4);
                if (e.Control) SaveCustomGroup(slot);
                else SelectCustomGroup(slot);
                return;
            }

            // 1줄 팝오버 토글 & 집결지 (B = 건설, T/I = 연구, V = 집결지)
            if (e.KeyCode == Keys.B) { TogglePopRow(HudPopRow.Build); return; }
            if (e.KeyCode == Keys.V) { EnterTargetMode(HudTargetMode.Rally); ShowToast("전선 집결지 지점을 좌클릭하세요"); return; }
            Keys researchKey = _hud.Preset == HudControlPreset.WasdCamera ? Keys.I : Keys.T;
            if (e.KeyCode == researchKey) { TogglePopRow(HudPopRow.Research); return; }

            // 컨텍스트 팝오버가 열려 있으면 팝오버 1줄 단축키 우선 처리
            if (_hud.PopRow != HudPopRow.None)
            {
                Keys[] popKeys = _hud.Preset == HudControlPreset.WasdCamera ? PopKeysWasd : PopKeysCmd;
                for (int i = 0; i < popKeys.Length; i++)
                {
                    if (popKeys[i] == e.KeyCode && TryExecutePopRowSlot(i))
                        return;
                }
            }

            // 하단 영구 고정 1줄 전투 바 단축키 (명령 중심: QWERFD / WASD 카메라: RTYUGH)
            Keys[] combatKeys = _hud.Preset == HudControlPreset.WasdCamera ? CombatKeysWasd : CombatKeysCmd;
            for (int i = 0; i < combatKeys.Length; i++)
            {
                if (combatKeys[i] == e.KeyCode)
                {
                    ExecuteCombatCmd(i);
                    return;
                }
            }
        }

        private void OnFormKeyUp(object sender, KeyEventArgs e)
        {
            _heldKeys.Remove(e.KeyCode);
        }

        #endregion

        #region 마우스 입력 (HUD 히트테스트 우선 → 3D 레이캐스트)

        private void OnViewMouseWheel(object sender, MouseEventArgs e)
        {
            if (_hud.SessionPopupOpen) return;
            float step = Math.Max(3.5f, _glView.CamDist * 0.12f);
            _glView.Zoom(e.Delta > 0 ? -step : step);
        }

        private void OnViewMouseDown(object sender, MouseEventArgs e)
        {
            _glView.Focus();
            _lastMousePos = e.Location;
            _hud.MousePos = e.Location;

            if (e.Button == MouseButtons.Middle)
            {
                _isCameraPanning = true;
                _panLastMouse = e.Location;
                _glView.Cursor = Cursors.SizeAll;
                return;
            }

            // 1) OpenGL HUD 히트테스트 우선 처리 (전장으로 클릭 관통 방지!)
            if (_glView.HitTestHud(e.Location, out var hit))
            {
                if (hit.Action == HudActionKind.Minimap)
                {
                    if (_glView.MinimapScreenToWorldMm(e.Location, out int mx, out int my))
                    {
                        if (e.Button == MouseButtons.Right || _hud.TargetMode != HudTargetMode.None)
                        {
                            ExecuteWorldPointTarget(mx, my, isRightClick: e.Button == MouseButtons.Right);
                        }
                        else
                        {
                            _isMinimapDragging = true;
                            _glView.CamX = mx / 1000f;
                            _glView.CamZ = my / 1000f;
                            _glView.UpdateCameraMatrices();
                        }
                    }
                    return;
                }
                if (hit.Action == HudActionKind.TrianglePad)
                {
                    if (e.Button == MouseButtons.Left && _glView.TryPickRadialVertex(e.Location, out int slot, out int val))
                    {
                        var auto = ActiveSystem?.GetPlayerAuto(ControlledPlayerId);
                        if (auto != null)
                            Array.Copy(auto.TargetMixPct, _lastMix, StarCraftSpecs.MaxMixSlots);
                        _draggedRadialSlot = slot;
                        _hud.ActiveRadialVertexSlot = slot;
                        ApplyRadialVertexDrag(slot, val, forceSend: true);
                    }
                    return;
                }
                if (e.Button == MouseButtons.Left && hit.Action != HudActionKind.BlockOnly)
                    HandleHudAction(hit.Action, hit.Param);
                return;
            }

            if (CurrentMode != SessionMode.Live) return;

            if (e.Button == MouseButtons.Left)
            {
                if (_hud.TargetMode != HudTargetMode.None)
                {
                    if (_glView.ScreenToWorldMm(e.Location, out int wx, out int wy))
                        ExecuteWorldPointTarget(wx, wy, isRightClick: false);
                    return;
                }

                _isDragging = true;
                _dragStart = e.Location;
                _dragCurrent = e.Location;
            }
            else if (e.Button == MouseButtons.Right)
            {
                if (_hud.TargetMode != HudTargetMode.None)
                {
                    ClearTargetMode();
                    return;
                }

                if (_hud.PopRow != HudPopRow.None)
                    ClosePopRow();

                if (!_glView.ScreenToWorldMm(e.Location, out int wx, out int wy)) return;
                ExecuteWorldPointTarget(wx, wy, isRightClick: true);
            }
        }

        private void ExecuteWorldPointTarget(int wx, int wy, bool isRightClick)
        {
            var rts = ActiveSystem;
            if (rts == null) return;

            // 건설 배치 (자원 충분 = 즉시 착공, 자원 부족 = 자동 예약 청사진 배치!)
            if (!isRightClick && _hud.TargetMode == HudTargetMode.Build && _hud.BuildPlacementKind.HasValue)
            {
                var kind = _hud.BuildPlacementKind.Value;
                if (rts.CanPlaceBuilding(kind, wx, wy))
                {
                    bool canAfford = rts.CanAfford(ControlledPlayerId, kind);
                    IssueBuild(ToArray(_selectedIds), kind, wx, wy);
                    if (canAfford)
                    {
                        AddPulse(wx, wy, 0.98f, 0.78f, 0.22f);
                        _audio?.PlaySfx(SfxKind.BuildPlace, 0.75f);
                        ShowToast($"{GlHudRenderer.GetBuildingKoreanName(kind)} 건설 착수 (여유 일꾼 자동 파견)");
                    }
                    else
                    {
                        AddPulse(wx, wy, 0.25f, 0.88f, 1.0f);
                        _audio?.PlaySfx(SfxKind.UiClick, 0.65f);
                        ShowToast($"{GlHudRenderer.GetBuildingKoreanName(kind)} 예약 청사진 배치 (자원 선점 후 자동 착공)");
                    }
                    if ((ModifierKeys & Keys.Shift) == 0)
                        ClearTargetMode();
                }
                else
                {
                    AddPulse(wx, wy, 0.98f, 0.28f, 0.28f);
                    _audio?.PlaySfx(SfxKind.BuildError, 0.65f);
                    ShowToast("배치 불가 지형입니다");
                }
                return;
            }

            if (!isRightClick && _hud.TargetMode == HudTargetMode.Rally)
            {
                IssueSetRally(wx, wy);
                AddPulse(wx, wy, 0.25f, 0.84f, 1.0f);
                ClearTargetMode();
                ShowToast("전선 집결지 설정 완료");
                return;
            }

            if (!isRightClick && _hud.TargetMode == HudTargetMode.Demolish)
            {
                var hitBldg = FindUnitAt(wx, wy, ControlledPlayerId);
                if (hitBldg != null && PlaytestRtsSystem.IsBuilding(hitBldg.Kind))
                {
                    IssueCancelOrDestroyBuilding(hitBldg.Id);
                    AddPulse(hitBldg.Xmm, hitBldg.Ymm, 0.98f, 0.32f, 0.42f);
                    ShowToast($"{GlHudRenderer.GetBuildingKoreanName(hitBldg.Kind)} 철거/취소");
                }
                ClearTargetMode();
                return;
            }

            var ids = GetActiveCombatSelectionOrAll();
            if (ids.Length == 0) return;

            if (!isRightClick && _hud.TargetMode == HudTargetMode.Move)
            {
                IssueMove(ids, wx, wy, attackMove: false);
                AddPulse(wx, wy, 0.29f, 0.87f, 0.50f);
                _audio?.PlaySfx(SfxKind.CmdMove, 0.55f);
                ClearTargetMode();
                return;
            }

            // 통합 [공격]: 적 클릭 = 집중 공격, 땅 클릭 = 공격 이동
            if (!isRightClick && _hud.TargetMode == HudTargetMode.Attack)
            {
                var enemy = FindEnemyUnitAt(wx, wy, ControlledPlayerId);
                if (enemy != null)
                {
                    IssueAttack(ids, enemy.Id);
                    AddPulse(enemy.Xmm, enemy.Ymm, 0.97f, 0.44f, 0.44f);
                }
                else
                {
                    IssueMove(ids, wx, wy, attackMove: true);
                    AddPulse(wx, wy, 0.98f, 0.57f, 0.24f);
                }
                _audio?.PlaySfx(SfxKind.CmdAttack, 0.62f);
                ClearTargetMode();
                return;
            }

            // 스마트 우클릭 보조
            bool forceAttackMove = (ModifierKeys & Keys.Shift) != 0;
            var hitEnemy = FindEnemyUnitAt(wx, wy, ControlledPlayerId);
            if (hitEnemy != null)
            {
                IssueAttack(ids, hitEnemy.Id);
                AddPulse(hitEnemy.Xmm, hitEnemy.Ymm, 0.97f, 0.44f, 0.44f);
                _audio?.PlaySfx(SfxKind.CmdAttack, 0.60f);
                return;
            }
            var hitRes = FindResourceNodeAt(wx, wy);
            if (hitRes != null && HasSelectedWorker())
            {
                IssueGather(ToArray(_selectedIds), hitRes.Id);
                AddPulse(hitRes.Xmm, hitRes.Ymm, 0.25f, 0.90f, 1.0f);
                _audio?.PlaySfx(SfxKind.UiClick, 0.55f);
                return;
            }
            var hitFriendly = FindUnitAt(wx, wy, ControlledPlayerId);
            if (hitFriendly != null && hitFriendly.IsUnderConstruction && HasSelectedWorker())
            {
                IssueConstructAssist(ToArray(_selectedIds), hitFriendly.Id);
                AddPulse(hitFriendly.Xmm, hitFriendly.Ymm, 1.0f, 0.78f, 0.25f);
                _audio?.PlaySfx(SfxKind.BuildPlace, 0.55f);
                return;
            }

            IssueMove(ids, wx, wy, attackMove: forceAttackMove);
            if (forceAttackMove) { AddPulse(wx, wy, 0.98f, 0.57f, 0.24f); _audio?.PlaySfx(SfxKind.CmdAttack, 0.58f); }
            else { AddPulse(wx, wy, 0.29f, 0.87f, 0.50f); _audio?.PlaySfx(SfxKind.CmdMove, 0.52f); }
        }

        private void OnViewMouseMove(object sender, MouseEventArgs e)
        {
            _lastMousePos = e.Location;
            _hud.MousePos = e.Location;

            if (_draggedRadialSlot >= 0)
            {
                if (_glView.TryComputeRadialDragValue(e.Location, _draggedRadialSlot, out int val))
                    ApplyRadialVertexDrag(_draggedRadialSlot, val, forceSend: false);
                return;
            }

            if (_isMinimapDragging)
            {
                if (_glView.MinimapScreenToWorldMm(e.Location, out int mx, out int my))
                {
                    _glView.CamX = mx / 1000f;
                    _glView.CamZ = my / 1000f;
                    _glView.UpdateCameraMatrices();
                }
                return;
            }

            if (_isCameraPanning)
            {
                float scale = _glView.CamDist * 0.0022f;
                int dx = e.X - _panLastMouse.X;
                int dy = e.Y - _panLastMouse.Y;
                _panLastMouse = e.Location;
                _glView.Pan(-dx * scale, dy * scale);
                return;
            }
            if (_isDragging) _dragCurrent = e.Location;
        }

        private void OnViewMouseUp(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left && _draggedRadialSlot >= 0)
            {
                if (_glView.TryComputeRadialDragValue(e.Location, _draggedRadialSlot, out int val))
                    ApplyRadialVertexDrag(_draggedRadialSlot, val, forceSend: true);
                _draggedRadialSlot = -1;
                _hud.ActiveRadialVertexSlot = -1;
                return;
            }
            if (e.Button == MouseButtons.Left && _isMinimapDragging)
            {
                _isMinimapDragging = false;
                return;
            }
            if (e.Button == MouseButtons.Middle && _isCameraPanning)
            {
                _isCameraPanning = false;
                _glView.Cursor = Cursors.Default;
                return;
            }

            if (e.Button != MouseButtons.Left || !_isDragging) return;
            _isDragging = false;

            var rts = ActiveSystem;
            if (rts == null) return;

            int dx = Math.Abs(e.X - _dragStart.X);
            int dy = Math.Abs(e.Y - _dragStart.Y);
            bool additive = (ModifierKeys & Keys.Shift) != 0;
            int me = ControlledPlayerId;

            if (dx < 6 && dy < 6)
            {
                if (_glView.ScreenToWorldMm(e.Location, out int wx, out int wy))
                {
                    var hit = FindUnitAt(wx, wy, ownerFilter: me);
                    if (hit != null && PlaytestRtsSystem.IsBuilding(hit.Kind))
                    {
                        // 아군 건물 좌클릭 → 하단 전투 바 위에 1줄 건물 인스펙터 팝오버!
                        _hud.SelectedBuildingId = hit.Id;
                        _hud.PopRow = HudPopRow.BuildingInspector;
                        AddPulse(hit.Xmm, hit.Ymm, 0.96f, 0.45f, 0.72f);
                        return;
                    }
                    if (!additive) _selectedIds.Clear();
                    if (hit != null) _selectedIds.Add(hit.Id);
                    if (_hud.PopRow != HudPopRow.None) ClosePopRow();
                }
            }
            else
            {
                if (!additive) _selectedIds.Clear();
                var rect = NormalizeRect(_dragStart, e.Location);
                float alpha = InterpFactor;
                for (int i = 0; i < rts.Units.Count; i++)
                {
                    var u = rts.Units[i];
                    if (u.OwnerId != me || u.Hp <= 0 || PlaytestRtsSystem.IsBuilding(u.Kind)) continue;
                    float ux = Lerp(u.PrevXmm, u.Xmm, alpha) / 1000f;
                    float uz = Lerp(u.PrevYmm, u.Ymm, alpha) / 1000f;
                    float uy = rts.Terrain.GetVisualHeightM(ux, uz) + 0.6f;
                    if (_glView.WorldToScreen(ux, uy, uz, out var sp) && rect.Contains(Point.Round(sp)))
                        _selectedIds.Add(u.Id);
                }
                if (_hud.PopRow == HudPopRow.BuildingInspector) ClosePopRow();
            }
        }

        private void OnViewDoubleClick(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left || CurrentMode != SessionMode.Live) return;
            if (_glView.HitTestHud(e.Location, out _)) return;
            var rts = ActiveSystem;
            if (rts == null || !_glView.ScreenToWorldMm(e.Location, out int wx, out int wy)) return;

            int me = ControlledPlayerId;
            var hit = FindUnitAt(wx, wy, ownerFilter: me);
            if (hit == null || PlaytestRtsSystem.IsBuilding(hit.Kind)) return;
            FilterByUnitKind(hit.Kind);
        }

        private bool HasSelectedWorker()
        {
            var rts = ActiveSystem;
            if (rts == null) return false;
            foreach (int id in _selectedIds)
            {
                var u = rts.FindUnit(id);
                if (u != null && u.Hp > 0 && u.Kind == UnitKind.Worker) return true;
            }
            return false;
        }

        private PlaytestRtsSystem.ResourceNode FindResourceNodeAt(int wx, int wy)
        {
            var rts = ActiveSystem;
            if (rts == null) return null;
            PlaytestRtsSystem.ResourceNode best = null;
            long bestD2 = 2_400L * 2_400L;
            for (int i = 0; i < rts.ResourceNodes.Count; i++)
            {
                var n = rts.ResourceNodes[i];
                if (n.Remaining <= 0) continue;
                long dx = n.Xmm - wx, dy = n.Ymm - wy;
                long d2 = dx * dx + dy * dy;
                if (d2 <= bestD2) { bestD2 = d2; best = n; }
            }
            return best;
        }

        private PlaytestRtsSystem.UnitState FindEnemyUnitAt(int wx, int wy, int myPlayerId)
        {
            var rts = ActiveSystem;
            if (rts == null) return null;
            PlaytestRtsSystem.UnitState best = null;
            long bestDistSq = long.MaxValue;
            for (int i = 0; i < rts.Units.Count; i++)
            {
                var u = rts.Units[i];
                if (u.Hp <= 0 || !PlaytestRtsSystem.IsEnemy(myPlayerId, u.OwnerId)) continue;
                if (_fogOfWarEnabled && (!rts.FogOfWar.IsUnitVisibleTo(myPlayerId, u) || !rts.IsUnitDetectedBy(u, myPlayerId))) continue;
                int hitR = u.RadiusMm + 1_100;
                long dx = u.Xmm - wx, dy = u.Ymm - wy;
                long d2 = dx * dx + dy * dy;
                if (d2 <= (long)hitR * hitR && d2 < bestDistSq) { bestDistSq = d2; best = u; }
            }
            return best;
        }

        private PlaytestRtsSystem.UnitState FindUnitAt(int wx, int wy, int ownerFilter)
        {
            var rts = ActiveSystem;
            if (rts == null) return null;
            PlaytestRtsSystem.UnitState best = null;
            long bestDistSq = long.MaxValue;
            for (int i = 0; i < rts.Units.Count; i++)
            {
                var u = rts.Units[i];
                if (u.Hp <= 0 || u.OwnerId != ownerFilter) continue;
                int hitR = u.RadiusMm + 1_100;
                long dx = u.Xmm - wx, dy = u.Ymm - wy;
                long d2 = dx * dx + dy * dy;
                if (d2 <= (long)hitR * hitR && d2 < bestDistSq) { bestDistSq = d2; best = u; }
            }
            return best;
        }

        #endregion

        #region 프레임 루프 & HUD 동기화

        private void OnFrameTick(object sender, EventArgs e)
        {
            double now = _clock.Elapsed.TotalSeconds;
            float dt = (float)Math.Min(0.1, Math.Max(0.0, now - _lastFrameSec));
            _lastFrameSec = now;

            UpdateCameraFromKeyboard(dt);

            if (_hud.ToastTimer > 0f) _hud.ToastTimer = Math.Max(0f, _hud.ToastTimer - dt);

            if (_opt.IsNetworkMode) _netSession.Update(dt);
            else _localSession.Update(dt);

            // 인간 플레이어 v4.0 자동 운영(정삼각형 조합 + 무상 일꾼 + 자동 채집·생산) 기본 활성화 (Lockstep 1회 전송)
            if (!_initialAutoPolicySent && CurrentMode == SessionMode.Live && ActiveSystem != null && CurrentTick >= 1)
            {
                bool humanControlled = _opt.IsNetworkMode ? !_netSession.AiEnabled : !_localSession.P1AiEnabled;
                if (humanControlled)
                {
                    int[] defMix = { 85, 65, 55, 45, 75, 75, 65, 60, 50, 45, 50, 45 };
                    Array.Copy(defMix, _lastMix, defMix.Length);
                    IssueSetRadialMix(true, _lastMix, true);
                    FocusCameraOnBase();
                }
                _initialAutoPolicySent = true;
            }

            for (int i = _pulses.Count - 1; i >= 0; i--)
            {
                var p = _pulses[i];
                p.Age += dt;
                if (p.Age >= 0.45f) _pulses.RemoveAt(i);
                else _pulses[i] = p;
            }

            var rts = ActiveSystem;
            if (rts != null)
            {
                if (_selectedIds.Count > 0)
                    _selectedIds.RemoveWhere(id => { var u = rts.FindUnit(id); return u == null || u.Hp <= 0; });
                if (_hud.PopRow == HudPopRow.BuildingInspector)
                {
                    var b = rts.FindUnit(_hud.SelectedBuildingId);
                    if (b == null || b.Hp <= 0) ClosePopRow();
                }
            }

            SyncHudState(rts);
            UpdateAudioFromSimulation(rts, dt);

            // 마우스 오버 유닛/건물 3D 투영 픽킹 (HUD 위·드래그 중·팝업 중 제외, 공중 유닛 포함 · 워포그 미공개 적 제외)
            if (rts != null && !_hud.SessionPopupOpen && !_isDragging && !_isCameraPanning && !_isMinimapDragging && _draggedRadialSlot < 0 && !_glView.HitTestHud(_lastMousePos, out _))
                _hud.HoveredUnitId = _glView.PickHoveredUnitId(rts, InterpFactor, _lastMousePos, _fogOfWarEnabled, ControlledPlayerId);
            else
                _hud.HoveredUnitId = -1;

            GlBuildGhost? ghost = null;
            if (_hud.TargetMode == HudTargetMode.Build && _hud.BuildPlacementKind.HasValue && rts != null && CurrentMode == SessionMode.Live &&
                _glView.ScreenToWorldMm(_lastMousePos, out int gx, out int gy))
            {
                ghost = new GlBuildGhost
                {
                    Kind = _hud.BuildPlacementKind.Value,
                    Xmm = gx,
                    Ymm = gy,
                    CanPlace = rts.CanPlaceBuilding(_hud.BuildPlacementKind.Value, gx, gy)
                };
            }

            _glView.RenderFrame(
                (_opt.IsNetworkMode && !_netSession.GameStarted) ? null : rts,
                InterpFactor,
                dt,
                _selectedIds,
                _pulses,
                _isDragging,
                NormalizeRect(_dragStart, _dragCurrent),
                ghost,
                _hud);

            if (!string.IsNullOrEmpty(_opt.CaptureDir) && rts != null)
                StepAutoCapture(rts);
            else if (!string.IsNullOrEmpty(_opt.RecordBattleDir) && rts != null)
                StepRecordBattle(rts);
        }

        private void SyncHudState(PlaytestRtsSystem rts)
        {
            _hud.ControlledPlayerId = ControlledPlayerId;
            _hud.CurrentTick = CurrentTick;
            _hud.SpeedMultiplier = _opt.IsNetworkMode ? _netSession.SpeedMultiplier : _localSession.SpeedMultiplier;
            _hud.IsPaused = _opt.IsNetworkMode ? _netSession.IsPaused : _localSession.IsPaused;
            _hud.ShowFlowField = _glView.ShowFlowFieldDebug;
            _hud.FogOfWarEnabled = _fogOfWarEnabled;
            _hud.MiniatureShaderEnabled = _glView.MiniatureShaderEnabled && _glView.IsMiniatureShaderSupported;
            _hud.BgmEnabled = _audio != null && _audio.BgmEnabled;
            _hud.SfxEnabled = _audio != null && _audio.SfxEnabled;
            _hud.IsNetworkMode = _opt.IsNetworkMode;
            _hud.IsReplay = CurrentMode == SessionMode.Replay;
            _hud.ReplayFinalTick = _opt.IsNetworkMode ? _netSession.ReplayFinalTick : _localSession.ReplayFinalTick;
            _hud.HasRecordedReplay = _opt.IsNetworkMode ? _netSession.HasRecordedReplay : _localSession.HasRecordedReplay;
            _hud.DesyncCount = DesyncCount;
            _hud.PingMs = _opt.IsNetworkMode ? _netSession.PingMs : -1;

            if (_opt.IsNetworkMode)
            {
                _hud.NetAiEnabled = _netSession.AiEnabled;
                if (!_netSession.GameStarted)
                {
                    _hud.BannerText = _netSession.ConnectionState;
                    _hud.SyncOk = true;
                    _hud.SyncText = $"UDP {_opt.NetHost}:{_opt.NetPort} · Ping:{(_netSession.PingMs >= 0 ? _netSession.PingMs + "ms" : "-")}";
                    return;
                }
                _hud.SyncOk = _netSession.DesyncCount == 0 && !_netSession.ServerReportedDesync;
                _hud.SyncText = _hud.IsReplay
                    ? $"REPLAY 0x{_netSession.ReplayHash:X8} · 일치:{_netSession.ReplayHashMatches}"
                    : (_hud.SyncOk
                        ? $"NET SYNC OK (Desync:0 · {_netSession.VerifiedHashChecks}회) Ping:{_netSession.PingMs}ms"
                        : $"DESYNC ({_netSession.DesyncCount})! L:0x{_netSession.LocalHash:X8} R:0x{_netSession.RemoteHash:X8}");
            }
            else
            {
                _hud.ViewedPlayerId = _localSession.ViewedPlayerId;
                _hud.SelectedRace = _localSession.Player1Race;
                _hud.ConfiguredPlayerCount = _localSession.ConfiguredPlayerCount;
                _hud.P1AiEnabled = _localSession.P1AiEnabled;
                _hud.P2AiEnabled = _localSession.P2AiEnabled;
                _hud.SyncOk = _hud.IsReplay ? _localSession.ReplayHashMismatches == 0 : _localSession.DesyncCount == 0;
                _hud.SyncText = _hud.IsReplay
                    ? $"REPLAY 0x{_localSession.ReplayHash:X8} · 일치:{_localSession.ReplayHashMatches} 불일치:{_localSession.ReplayHashMismatches}"
                    : (_hud.SyncOk
                        ? $"SYNC OK (Desync:0 · {_localSession.VerifiedTicks}t) 0x{_localSession.P1Hash:X8}"
                        : $"DESYNC ({_localSession.DesyncCount})! P1:0x{_localSession.P1Hash:X8} != P2:0x{_localSession.P2Hash:X8}");
            }

            if (rts != null && rts.WinnerPlayerId != 0)
            {
                string winner = rts.WinnerPlayerId > 0 ? $"PLAYER {rts.WinnerPlayerId} 최후 승리!" : "무승부!";
                _hud.BannerText = $"{winner}  |  틱 {CurrentTick}  |  Desync:{DesyncCount}  |  F10 리플레이";
            }
            else
            {
                _hud.BannerText = null;
            }
        }

        private void UpdateCameraFromKeyboard(float dt)
        {
            if (_heldKeys.Count == 0 || _hud.SessionPopupOpen) return;
            float moveSpeed = _glView.CamDist * 0.65f * dt;
            float right = 0f, forward = 0f;

            if (_heldKeys.Contains(Keys.Right)) right += moveSpeed;
            if (_heldKeys.Contains(Keys.Left)) right -= moveSpeed;
            if (_heldKeys.Contains(Keys.Up)) forward += moveSpeed;
            if (_heldKeys.Contains(Keys.Down)) forward -= moveSpeed;

            if (_hud.Preset == HudControlPreset.WasdCamera)
            {
                if (_heldKeys.Contains(Keys.D)) right += moveSpeed;
                if (_heldKeys.Contains(Keys.A)) right -= moveSpeed;
                if (_heldKeys.Contains(Keys.W)) forward += moveSpeed;
                if (_heldKeys.Contains(Keys.S)) forward -= moveSpeed;
                if (_heldKeys.Contains(Keys.Q)) _glView.RotateYaw(-55f * dt);
                if (_heldKeys.Contains(Keys.E)) _glView.RotateYaw(55f * dt);
            }

            if (_heldKeys.Contains(Keys.Oemcomma)) _glView.RotateYaw(-55f * dt);
            if (_heldKeys.Contains(Keys.OemPeriod)) _glView.RotateYaw(55f * dt);

            if (right != 0f || forward != 0f)
                _glView.Pan(right, forward);
        }

        private void StepRecordBattle(PlaytestRtsSystem rts)
        {
            // 전체 경기 12개 하이라이트 챕터 × 300프레임 = 3,600프레임 (20fps = 정확히 3분!)
            const int targetFrames = 3600;
            const int chapterFrames = 300;
            int tick = CurrentTick;

            if (_recordFrame >= targetFrames)
            {
                Close();
                return;
            }

            if (_recordStage == 0)
            {
                // 첫 진입 시 1280×720 HD 해상도 & 전장의 안개 해제
                if (_recordFrame == 0 && _recordSeekStartTick == 0)
                {
                    ClientSize = new Size(1280, 720);
                    _fogOfWarEnabled = false;
                    _glView.CamDist = 38f;
                    _glView.CamPitchDeg = 48f;
                    _recordSeekStartTick = Math.Max(1, tick);
                }
                if (!_opt.IsNetworkMode) _localSession.SpeedMultiplier = 16;

                int minWait = _recordFrame == 0 ? 2200 : 650;
                int waited = tick - _recordSeekStartTick;
                int cluster = TryGetHottestCombatCluster(rts, out float cx, out float cz);
                if ((waited >= minWait && cluster >= 6) || (waited >= minWait + 1600 && cluster >= 2) || waited >= minWait + 3000)
                {
                    if (cluster > 0)
                    {
                        _glView.CamX = cx;
                        _glView.CamZ = cz;
                        _glView.UpdateCameraMatrices();
                    }
                    if (!_opt.IsNetworkMode) _localSession.SpeedMultiplier = 1;
                    _recordChapterFrame = 0;
                    _recordQuietFrames = 0;
                    _recordStage = 1;
                }
                return;
            }

            // 고정 관전 카메라: 현재 반경 26m 안의 전투만 데드존(3.5m)+저속 감쇠로 부드럽게 추적!
            if (TryGetLocalCombatCenter(rts, _glView.CamX, _glView.CamZ, 26f, out float tx, out float tz) > 0)
            {
                _recordQuietFrames = 0;
                float ddx = tx - _glView.CamX, ddz = tz - _glView.CamZ;
                float dist = (float)Math.Sqrt(ddx * ddx + ddz * ddz);
                if (dist > 3.5f)
                {
                    float step = Math.Min(0.32f, (dist - 3.5f) * 0.03f);
                    _glView.CamX += (ddx / dist) * step;
                    _glView.CamZ += (ddz / dist) * step;
                    _glView.UpdateCameraMatrices();
                }
            }
            else
            {
                _recordQuietFrames++;
                // 현재 보고 있던 교전이 2.5초(50프레임) 이상 완전히 끝났을 때만 다음 교전으로 깔끔하게 컷 전환!
                if (_recordQuietFrames >= 50 && TryGetHottestCombatCluster(rts, out float nx, out float nz) >= 4)
                {
                    _glView.CamX = nx;
                    _glView.CamZ = nz;
                    _glView.UpdateCameraMatrices();
                    _recordQuietFrames = 0;
                }
            }

            _glView.RequestScreenshot(System.IO.Path.Combine(_opt.RecordBattleDir, $"frame_{_recordFrame:D5}.jpg"));
            _recordFrame++;
            _recordChapterFrame++;

            if (_recordChapterFrame >= chapterFrames && _recordFrame < targetFrames)
            {
                // 다음 하이라이트 챕터를 향해 고속 탐색
                _recordSeekStartTick = tick;
                _recordQuietFrames = 0;
                _recordStage = 0;
            }
        }

        private static int TryGetLocalCombatCenter(PlaytestRtsSystem rts, float camX, float camZ, float radiusM, out float cx, out float cz)
        {
            float r2 = radiusM * radiusM;
            double sx = 0, sz = 0;
            int cnt = 0;
            var fx = rts.RecentEffects;
            for (int i = 0; i < fx.Count; i++)
            {
                if (fx[i].EffectStyle == 2) continue;
                float x = fx[i].ToXmm / 1000f, z = fx[i].ToYmm / 1000f;
                float dx = x - camX, dz = z - camZ;
                if (dx * dx + dz * dz <= r2) { sx += x; sz += z; cnt++; }
            }
            var pr = rts.Projectiles;
            for (int i = 0; i < pr.Count; i++)
            {
                float x = pr[i].Xmm / 1000f, z = pr[i].Ymm / 1000f;
                float dx = x - camX, dz = z - camZ;
                if (dx * dx + dz * dz <= r2) { sx += x; sz += z; cnt++; }
            }
            if (cnt == 0) { cx = camX; cz = camZ; return 0; }
            cx = (float)(sx / cnt);
            cz = (float)(sz / cnt);
            return cnt;
        }

        private static int TryGetHottestCombatCluster(PlaytestRtsSystem rts, out float cx, out float cz)
        {
            var pts = new List<(float x, float z)>(64);
            var fx = rts.RecentEffects;
            for (int i = 0; i < fx.Count; i++)
            {
                if (fx[i].EffectStyle == 2) continue;
                pts.Add((fx[i].ToXmm / 1000f, fx[i].ToYmm / 1000f));
            }
            var pr = rts.Projectiles;
            for (int i = 0; i < pr.Count; i++)
                pts.Add((pr[i].Xmm / 1000f, pr[i].Ymm / 1000f));

            if (pts.Count == 0) { cx = 0; cz = 0; return 0; }

            int bestScore = 0;
            float bestX = pts[0].x, bestZ = pts[0].z;
            for (int i = 0; i < pts.Count; i++)
            {
                int score = 0;
                double sx = 0, sz = 0;
                for (int j = 0; j < pts.Count; j++)
                {
                    float dx = pts[j].x - pts[i].x, dz = pts[j].z - pts[i].z;
                    if (dx * dx + dz * dz <= 20f * 20f) { score++; sx += pts[j].x; sz += pts[j].z; }
                }
                if (score > bestScore)
                {
                    bestScore = score;
                    bestX = (float)(sx / score);
                    bestZ = (float)(sz / score);
                }
            }
            cx = bestX; cz = bestZ;
            return bestScore;
        }

        private void StepAutoCapture(PlaytestRtsSystem rts)
        {
            int tick = CurrentTick;
            if (tick >= 2400) { Close(); return; }

            var b = rts.FindBase(ControlledPlayerId);
            int mask = rts.GetUnlockedCombatMask(ControlledPlayerId);

            if (_captureStage == 0 && tick >= 70 && b != null)
            {
                if (!_opt.IsNetworkMode) _localSession.P2AiEnabled = false;
                _glView.CamX = b.Xmm / 1000f; _glView.CamZ = b.Ymm / 1000f + 2f; _glView.CamDist = 38f; _glView.CamPitchDeg = 50f;
                _glView.UpdateCameraMatrices();
                _glView.RequestScreenshot(System.IO.Path.Combine(_opt.CaptureDir, "hud_v4_1_empty.png"));
                _captureStage = 1;
            }
            else if (_captureStage == 1 && tick >= 85 && b != null)
            {
                // 1단계: 병영 예약 배치 → 완공 시 '점'으로 진화
                TryQueueCaptureBuild(rts, UnitKind.Barracks, b.Xmm + 14_000, b.Ymm + 2_000);
                _captureStage = 2;
            }
            else if (_captureStage == 2 && (mask & 1) != 0)
            {
                _glView.RequestScreenshot(System.IO.Path.Combine(_opt.CaptureDir, "hud_v4_2_point.png"));
                _captureStage = 3;
            }
            else if (_captureStage == 3 && tick >= 220 && b != null)
            {
                TryQueueCaptureBuild(rts, UnitKind.Factory, b.Xmm + 10_000, b.Ymm + 8_000);
                _captureStage = 4;
            }
            else if (_captureStage == 4 && mask != 0)
            {
                _lastMix[0] = 95; _lastMix[1] = 45; _lastMix[2] = 60;
                IssueSetRadialMix(true, _lastMix, true);
                _captureStage = 5;
            }
            else if (_captureStage == 5 && rts.GetPlayerAuto(ControlledPlayerId).TargetMixPct[0] == 95)
            {
                _glView.RequestScreenshot(System.IO.Path.Combine(_opt.CaptureDir, "hud_v4_3_line.png"));
                _captureStage = 6;
            }
            else if (_captureStage == 6 && b != null)
            {
                TryQueueCaptureBuild(rts, UnitKind.Starport, b.Xmm - 8_000, b.Ymm + 8_000);
                _captureStage = 7;
            }
            else if (_captureStage == 7 && tick >= 400)
            {
                _lastMix[0] = 95; _lastMix[1] = 50; _lastMix[2] = 85;
                IssueSetRadialMix(true, _lastMix, true);
                _captureStage = 8;
            }
            else if (_captureStage == 8 && rts.GetPlayerAuto(ControlledPlayerId).TargetMixPct[2] == 85)
            {
                _glView.RequestScreenshot(System.IO.Path.Combine(_opt.CaptureDir, "hud_v4_4_triangle.png"));
                _captureStage = 9;
            }
            else if (_captureStage == 9)
            {
                _hud.PopRow = HudPopRow.Build;
                _glView.RequestScreenshot(System.IO.Path.Combine(_opt.CaptureDir, "hud_v4_5_build_overlap.png"));
                _captureStage = 10;
            }
            else if (_captureStage == 10)
            {
                _hud.PopRow = HudPopRow.Research;
                _glView.RequestScreenshot(System.IO.Path.Combine(_opt.CaptureDir, "hud_v4_6_research_overlap.png"));
                _captureStage = 11;
            }
            else if (_captureStage == 11)
            {
                _captureStage = 12;
                Close();
            }
        }

        private void TryQueueCaptureBuild(PlaytestRtsSystem rts, UnitKind kind, int prefX, int prefY)
        {
            int[] offsets = { 0, 3_000, -3_000, 6_000, -6_000, 9_000, -9_000 };
            for (int dy = 0; dy < offsets.Length; dy++)
            {
                for (int dx = 0; dx < offsets.Length; dx++)
                {
                    int x = prefX + offsets[dx];
                    int y = prefY + offsets[dy];
                    if (rts.CanPlaceBuilding(kind, x, y))
                    {
                        IssueBuild(Array.Empty<int>(), kind, x, y);
                        return;
                    }
                }
            }
        }

        private void ResetAudioTracking()
        {
            _lastAudioTick = -1;
            _lastWinnerAudio = 0;
            _audioCombatSmooth = 0f;
            _prevAudioUnits.Clear();
            _glView?.ClearParticles();
        }

        private void PlaySmartGimmickSfx(int[] ids)
        {
            if (_audio == null) return;
            var rts = ActiveSystem;
            if (rts == null || ids == null) return;
            bool hasStim = false, hasMorph = false, hasCast = false;
            for (int i = 0; i < ids.Length; i++)
            {
                var u = rts.FindUnit(ids[i]);
                if (u == null || u.Hp <= 0) continue;
                if (u.Kind == UnitKind.Marine || u.Kind == UnitKind.Firebat) hasStim = true;
                else if (u.Kind == UnitKind.SiegeTank || u.Kind == UnitKind.Lurker || u.Kind == UnitKind.Vulture) hasMorph = true;
                else if (u.Kind == UnitKind.HighTemplar || u.Kind == UnitKind.Defiler || u.Kind == UnitKind.Battlecruiser ||
                         u.Kind == UnitKind.Wraith || u.Kind == UnitKind.Ghost || u.Kind == UnitKind.ScienceVessel ||
                         u.Kind == UnitKind.DarkArchon || u.Kind == UnitKind.Arbiter || u.Kind == UnitKind.Queen) hasCast = true;
            }
            if (hasStim) _audio.PlaySfx(SfxKind.Stimpack, 0.72f);
            else if (hasMorph) _audio.PlaySfx(SfxKind.SiegeMorph, 0.72f);
            else if (hasCast) _audio.PlaySfx(SfxKind.Storm, 0.68f);
            else _audio.PlaySfx(SfxKind.Heal, 0.60f);
        }

        private void PlayWorldSfx(SfxKind kind, int xMm, int yMm, float baseVol = 0.72f)
        {
            if (_audio == null) return;
            float wx = xMm / 1000f;
            float wz = yMm / 1000f;
            float dx = wx - _glView.CamX;
            float dz = wz - _glView.CamZ;
            float dist = (float)Math.Sqrt(dx * dx + dz * dz);
            float maxHear = Math.Max(68f, _glView.CamDist * 1.15f);
            if (dist > maxHear) return;

            float atten = 1f - dist / maxHear;
            float vol = baseVol * (0.15f + 0.85f * atten * atten);
            float panScale = Math.Max(22f, _glView.CamDist * 0.42f);
            float pan = Math.Max(-0.85f, Math.Min(0.85f, dx / panScale));
            _audio.PlaySfx(kind, vol, pan);
        }

        private void UpdateAudioFromSimulation(PlaytestRtsSystem rts, float dt)
        {
            if (_audio == null || rts == null) return;

            int me = ControlledPlayerId;
            _audio.SetRaceTheme(rts.GetPlayerRace(me));
            _audio.SetPaused(_hud.IsPaused);

            // 승패 팡파르 (1회)
            if (rts.WinnerPlayerId != 0 && _lastWinnerAudio == 0)
            {
                _lastWinnerAudio = rts.WinnerPlayerId;
                _audio.PlaySfx(rts.WinnerPlayerId == me ? SfxKind.Victory : SfxKind.Defeat, 0.85f);
            }

            int tick = CurrentTick;
            if (tick <= _lastAudioTick)
            {
                _audioCombatSmooth = Math.Max(0f, _audioCombatSmooth - dt * 0.35f);
                _audio.SetCombatIntensity(_audioCombatSmooth);
                return;
            }

            // 1) 신규 전투 이펙트(공격/스플래시/힐/시즈/러커/스톰) 스테레오 효과음
            int nearCombatFx = 0;
            var effects = rts.RecentEffects;
            for (int i = 0; i < effects.Count; i++)
            {
                var fx = effects[i];
                if (fx.SpawnTick <= _lastAudioTick) continue;
                if (_fogOfWarEnabled && fx.OwnerId != me && !rts.FogOfWar.IsVisibleAtMm(me, fx.ToXmm, fx.ToYmm)) continue;

                SfxKind sfx;
                float vol = 0.52f;
                switch (fx.EffectStyle)
                {
                    case 1: sfx = SfxKind.Flame; vol = 0.56f; break;
                    case 2: sfx = SfxKind.Heal; vol = 0.38f; break;
                    case 3: sfx = SfxKind.Explosion; vol = 0.74f; break;
                    case 4: sfx = SfxKind.Spine; vol = 0.58f; break;
                    case 5: sfx = SfxKind.Storm; vol = 0.70f; break;
                    default:
                        var race = rts.GetPlayerRace(fx.OwnerId);
                        sfx = (race == RaceKind.Protoss || fx.FromAir) ? SfxKind.Laser : SfxKind.Gunfire;
                        vol = 0.44f;
                        break;
                }
                PlayWorldSfx(sfx, fx.ToXmm, fx.ToYmm, vol);
                nearCombatFx++;
            }

            float targetIntensity = Math.Min(1f, nearCombatFx / 8f);
            _audioCombatSmooth += (targetIntensity - _audioCombatSmooth) * Math.Min(1f, dt * 3.5f);
            _audio.SetCombatIntensity(_audioCombatSmooth);

            // 2) 유닛 사망 · 건물 파괴 · 아군 건물 완공 감지
            var aliveNow = new HashSet<int>();
            for (int i = 0; i < rts.Units.Count; i++)
            {
                var u = rts.Units[i];
                if (u.Hp <= 0) continue;
                aliveNow.Add(u.Id);
                if (_prevAudioUnits.TryGetValue(u.Id, out var prev))
                {
                    if (prev.underBuild && !u.IsUnderConstruction && u.OwnerId == me)
                        _audio.PlaySfx(SfxKind.BuildComplete, 0.72f);
                }
                _prevAudioUnits[u.Id] = (u.Kind, u.IsUnderConstruction, u.OwnerId, u.Xmm, u.Ymm);
            }

            if (_lastAudioTick >= 0)
            {
                List<int> deadIds = null;
                foreach (var kv in _prevAudioUnits)
                {
                    if (!aliveNow.Contains(kv.Key))
                    {
                        deadIds ??= new List<int>(8);
                        deadIds.Add(kv.Key);
                        var info = kv.Value;
                        if (_fogOfWarEnabled && info.ownerId != me && !rts.FogOfWar.IsVisibleAtMm(me, info.xMm, info.yMm)) continue;
                        if (PlaytestRtsSystem.IsBuilding(info.kind))
                            PlayWorldSfx(SfxKind.BuildingExplosion, info.xMm, info.yMm, 0.85f);
                        else if (!StarCraftSpecs.IsSubEntity(info.kind))
                            PlayWorldSfx(SfxKind.UnitDeath, info.xMm, info.yMm, 0.46f);
                    }
                }
                if (deadIds != null)
                {
                    for (int i = 0; i < deadIds.Count; i++)
                        _prevAudioUnits.Remove(deadIds[i]);
                }
            }

            _lastAudioTick = tick;
        }

        private void AddPulse(int wx, int wy, float r, float g, float b)
            => _pulses.Add(new GlClickPulse { Xmm = wx, Ymm = wy, R = r, G = g, B = b, Age = 0f });

        private static float Lerp(int a, int b, float t) => a + (b - a) * t;

        private static Rectangle NormalizeRect(Point a, Point b)
            => new Rectangle(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y));

        private static int[] ToArray(HashSet<int> set)
        {
            var arr = new int[set.Count];
            set.CopyTo(arr);
            return arr;
        }

        #endregion
    }
}
