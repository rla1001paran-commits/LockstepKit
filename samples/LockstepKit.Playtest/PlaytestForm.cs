using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;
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

        // OpenGL v3.1 HUD 상태
        private readonly GlHudState _hud = new GlHudState();
        private readonly HashSet<int> _selectedIds = new HashSet<int>();
        private readonly HashSet<int>[] _customGroups = { new HashSet<int>(), new HashSet<int>(), new HashSet<int>(), new HashSet<int>() };
        private readonly HashSet<Keys> _heldKeys = new HashSet<Keys>();

        // 입력 / 카메라 상태
        private bool _isDragging;
        private bool _isMinimapDragging;
        private Point _dragStart;
        private Point _dragCurrent;
        private bool _isCameraPanning;
        private Point _panLastMouse;
        private Point _lastMousePos;
        private readonly List<GlClickPulse> _pulses = new List<GlClickPulse>(16);
        private bool _initialAutoPolicySent;
        private int _prodPresetIdx;
        private int _captureStage;

        private static readonly Keys[] GridKeysCmd =
        {
            Keys.Q, Keys.W, Keys.E, Keys.R,
            Keys.A, Keys.S, Keys.D, Keys.F,
            Keys.Z, Keys.X, Keys.C, Keys.V
        };

        private static readonly Keys[] GridKeysWasd =
        {
            Keys.R, Keys.T, Keys.Y, Keys.U,
            Keys.F, Keys.G, Keys.H, Keys.J,
            Keys.Z, Keys.X, Keys.C, Keys.V
        };

        public PlaytestForm(PlaytestLaunchOptions opt = null)
        {
            _opt = opt ?? new PlaytestLaunchOptions();

            BackColor = Color.FromArgb(13, 18, 27);
            KeyPreview = true;
            MinimumSize = new Size(920, 600);

            if (_opt.IsNetworkMode)
            {
                Text = $"LockstepKit 3D OpenGL HUD v3.1 [{_opt.PlayerName}] — UDP {_opt.NetHost}:{_opt.NetPort}";
                _netSession = new NetworkPlaytestSession(_opt.NetHost, _opt.NetPort, _opt.PlayerName, _opt.StartAiVsAi, _opt.LogDir, _opt.ExpectedPlayers);
                _netSession.SpeedMultiplier = Math.Max(1, _opt.InitialSpeed);
            }
            else
            {
                Text = "LockstepKit 3D OpenGL HUD v3.1 — Unit-Control & Auto-Ops RTS";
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
            Deactivate += (_, __) => _heldKeys.Clear();
            FormClosed += (_, __) =>
            {
                _frameTimer?.Stop();
                _localSession?.Dispose();
                _netSession?.Dispose();
            };

            if (!_opt.IsNetworkMode && _opt.StartAiVsAi)
                StartAiVsAiMatch();

            _lastFrameSec = _clock.Elapsed.TotalSeconds;
            _frameTimer = new Timer { Interval = 16 };
            _frameTimer.Tick += OnFrameTick;
            _frameTimer.Start();
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            // Tab 키가 포커스 이동으로 먹히지 않고 HUD 컨텍스트 순환으로 직접 들어오도록 가로챔
            if ((keyData & Keys.KeyCode) == Keys.Tab)
            {
                HandleContextTabCycle();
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
        private void IssueStop(int[] ids) { if (_opt.IsNetworkMode) _netSession.IssueStop(ids); else _localSession.IssueStop(ids); }
        private void IssueHoldPosition(int[] ids) { if (_opt.IsNetworkMode) _netSession.IssueHoldPosition(ids); else _localSession.IssueHoldPosition(ids); }
        private void IssuePatrol(int[] ids, int x, int y) { if (_opt.IsNetworkMode) _netSession.IssuePatrol(ids, x, y); else _localSession.IssuePatrol(ids, x, y); }
        private void IssueFormationOrRetreat(int[] ids, byte mode) { if (_opt.IsNetworkMode) _netSession.IssueFormationOrRetreat(ids, mode); else _localSession.IssueFormationOrRetreat(ids, mode); }
        private void IssueSetRally(int x, int y) { if (_opt.IsNetworkMode) _netSession.IssueSetRally(x, y); else _localSession.IssueSetRally(x, y); }
        private void IssueGather(int[] ids, int nodeId) { if (_opt.IsNetworkMode) _netSession.IssueGather(ids, nodeId); else _localSession.IssueGather(ids, nodeId); }
        private void IssueBuild(int[] ids, UnitKind kind, int x, int y) { if (_opt.IsNetworkMode) _netSession.IssueBuild(ids, kind, x, y); else _localSession.IssueBuild(ids, kind, x, y); }
        private void IssueConstructAssist(int[] ids, int bldgId) { if (_opt.IsNetworkMode) _netSession.IssueConstructAssist(ids, bldgId); else _localSession.IssueConstructAssist(ids, bldgId); }
        private void IssueAutoConstructAssist(int bldgId) { if (_opt.IsNetworkMode) _netSession.IssueAutoConstructAssist(bldgId); else _localSession.IssueAutoConstructAssist(bldgId); }
        private void IssueHeal(int[] ids) { if (_opt.IsNetworkMode) _netSession.IssueHeal(ids); else _localSession.IssueHeal(ids); }
        private void IssueCancelOrDestroyBuilding(int bldgId) { if (_opt.IsNetworkMode) _netSession.IssueCancelOrDestroyBuilding(bldgId); else _localSession.IssueCancelOrDestroyBuilding(bldgId); }
        private void IssueRepairBuilding(int bldgId) { if (_opt.IsNetworkMode) _netSession.IssueRepairBuilding(bldgId); else _localSession.IssueRepairBuilding(bldgId); }
        private void IssueSetAutoPolicy(byte[] payload) { if (_opt.IsNetworkMode) _netSession.IssueSetAutoPolicy(payload); else _localSession.IssueSetAutoPolicy(payload); }
        private void IssueResearchAction(byte action, byte kind) { if (_opt.IsNetworkMode) _netSession.IssueResearchAction(action, kind); else _localSession.IssueResearchAction(action, kind); }
        private void IssueSetStance(int[] ids, UnitStance stance) { if (_opt.IsNetworkMode) _netSession.IssueSetStance(ids, stance); else _localSession.IssueSetStance(ids, stance); }
        private void IssueToggleBuildingAutoProd(int bldgId) { if (_opt.IsNetworkMode) _netSession.IssueToggleBuildingAutoProd(bldgId); else _localSession.IssueToggleBuildingAutoProd(bldgId); }
        private void IssueTrainAtBuilding(int bldgId) { if (_opt.IsNetworkMode) _netSession.IssueTrainAtBuilding(bldgId); else _localSession.IssueTrainAtBuilding(bldgId); }

        #endregion

        #region HUD 액션 & 커맨드 실행

        private void ShowToast(string msg)
        {
            _hud.ToastText = msg;
            _hud.ToastTimer = 2.4f;
        }

        private void SwitchCentralTab(HudCentralTab tab, int buildingId = -1)
        {
            _hud.CentralTab = tab;
            _hud.SelectedBuildingId = tab == HudCentralTab.Building ? buildingId : -1;
            if (tab != HudCentralTab.Build && _hud.TargetMode == HudTargetMode.Build)
                ClearTargetMode();
            _hud.AutoReturnTimer = (tab == HudCentralTab.Prod || tab == HudCentralTab.Research) ? 5.0f : 0f;
        }

        private void ResetAutoReturn()
        {
            if (_hud.CentralTab == HudCentralTab.Prod || _hud.CentralTab == HudCentralTab.Research)
                _hud.AutoReturnTimer = 5.0f;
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

        private void SendPolicyUpdate(
            bool? autoOps = null,
            AutoGatherPolicy? gatherPolicy = null,
            bool? saveMode = null,
            bool? autoWorker = null,
            bool? autoJoin = null,
            int? infWt = null,
            int? rngWt = null,
            int? hvyWt = null)
        {
            var rts = ActiveSystem;
            if (rts == null || CurrentMode != SessionMode.Live) return;
            var cur = rts.GetPlayerAuto(ControlledPlayerId);
            byte[] p =
            {
                (byte)((autoOps ?? cur.AutoOpsEnabled) ? 1 : 0),
                (byte)(gatherPolicy ?? cur.GatherPolicy),
                (byte)((saveMode ?? cur.SaveMode) ? 1 : 0),
                (byte)((autoWorker ?? cur.AutoWorker) ? 1 : 0),
                (byte)((autoJoin ?? cur.AutoJoin) ? 1 : 0),
                (byte)(infWt ?? cur.InfantryWeight),
                (byte)(rngWt ?? cur.RangerWeight),
                (byte)(hvyWt ?? cur.HeavyWeight),
            };
            IssueSetAutoPolicy(p);
            ResetAutoReturn();
        }

        private void HandleHudAction(HudActionKind action, int param)
        {
            switch (action)
            {
                case HudActionKind.SwitchTab:
                    SwitchCentralTab((HudCentralTab)param);
                    break;
                case HudActionKind.SelectBucket:
                    SelectRoleBucket(param);
                    break;
                case HudActionKind.SelectGroup:
                    SelectCustomGroup(param);
                    break;
                case HudActionKind.SaveGroup:
                    SaveCustomGroup(param);
                    break;
                case HudActionKind.FilterUnitKind:
                    FilterByUnitKind((UnitKind)param);
                    break;
                case HudActionKind.DeckCell:
                    ExecuteDeckCell(param);
                    break;
                case HudActionKind.CycleStance:
                    CycleStance();
                    break;
                case HudActionKind.ToggleQueue:
                    _hud.QueueMode = !_hud.QueueMode;
                    break;
                case HudActionKind.ApplyProdPreset:
                    ApplyProdPreset(param);
                    break;
                case HudActionKind.SetBuildCat:
                    _hud.BuildCat = param;
                    break;
                case HudActionKind.ToggleMonitor:
                    _hud.MonitorCollapsed = !_hud.MonitorCollapsed;
                    break;
                case HudActionKind.InspectBuilding:
                    SwitchCentralTab(HudCentralTab.Building, param);
                    FocusCameraOnUnit(param);
                    break;
                case HudActionKind.CameraFocusSquad:
                    FocusCameraOnSelectionOrBase();
                    break;
                case HudActionKind.CameraHome:
                    FocusCameraOnBase();
                    break;
                case HudActionKind.CameraRotLeft:
                    _glView.RotateYaw(-30f);
                    break;
                case HudActionKind.CameraRotRight:
                    _glView.RotateYaw(30f);
                    break;
                case HudActionKind.CancelOrReturn:
                    CancelOrReturn(clearSelection: false);
                    break;
                case HudActionKind.ToggleSessionPopup:
                    _hud.SessionPopupOpen = !_hud.SessionPopupOpen;
                    break;
                case HudActionKind.SetPreset:
                    _hud.Preset = (HudControlPreset)param;
                    ShowToast(_hud.Preset == HudControlPreset.WasdCamera ? "프리셋: WASD 카메라 (명령 RTYU/FGHJ)" : "프리셋: 명령 중심 (QWER/ASDF · 탭 G·B·T)");
                    break;
                case HudActionKind.ToggleAutoReturn:
                    _hud.AutoReturnEnabled = !_hud.AutoReturnEnabled;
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
            }
        }

        private void ExecuteDeckCell(int idx)
        {
            if (CurrentMode != SessionMode.Live) return;
            var rts = ActiveSystem;
            if (rts == null) return;

            if (_hud.CentralTab == HudCentralTab.Combat)
            {
                var ids = GetActiveCombatSelectionOrAll();
                switch (idx)
                {
                    case 0: EnterTargetMode(HudTargetMode.Move); break;
                    case 1: EnterTargetMode(HudTargetMode.AttackMove); break;
                    case 2: EnterTargetMode(HudTargetMode.Attack); break;
                    case 3: EnterTargetMode(HudTargetMode.Patrol); break;
                    case 4: if (ids.Length > 0) { IssueHoldPosition(ids); ShowToast($"위치 사수 ({ids.Length}기)"); } break;
                    case 5: if (ids.Length > 0) { IssueStop(ids); ShowToast($"정지 ({ids.Length}기)"); } break;
                    case 6: if (ids.Length > 0) { IssueFormationOrRetreat(ids, 2); ShowToast($"본진 긴급 후퇴 ({ids.Length}기)"); } break;
                    case 7:
                        _hud.FormationSpread = !_hud.FormationSpread;
                        if (ids.Length > 0) IssueFormationOrRetreat(ids, _hud.FormationSpread ? (byte)0 : (byte)1);
                        ShowToast(_hud.FormationSpread ? "대형: 산개 전개" : "대형: 전열 정렬");
                        break;
                    case 8: if (ids.Length > 0) { IssueHeal(ids); ShowToast("긴급 회복 발동 (-40A)"); } break;
                    case 9: if (ids.Length > 0) { IssueFormationOrRetreat(ids, 0); ShowToast("산개 전개"); } break;
                    case 10: if (ids.Length > 0) { IssueFormationOrRetreat(ids, 1); ShowToast("전열 정렬 (보병 앞·원거리 뒤)"); } break;
                    case 11: CycleStance(); break;
                }
            }
            else if (_hud.CentralTab == HudCentralTab.Prod)
            {
                var cur = rts.GetPlayerAuto(ControlledPlayerId);
                switch (idx)
                {
                    case 0: SendPolicyUpdate(autoOps: true, gatherPolicy: AutoGatherPolicy.Auto); ShowToast("자동 채집: 생산비중 자동맞춤"); break;
                    case 1: SendPolicyUpdate(autoOps: true, gatherPolicy: AutoGatherPolicy.FocusA); ShowToast("자동 채집: A자원 집중 (80:20)"); break;
                    case 2: SendPolicyUpdate(autoOps: true, gatherPolicy: AutoGatherPolicy.Balanced); ShowToast("자동 채집: A/B 균형 (50:50)"); break;
                    case 3: SendPolicyUpdate(autoOps: true, gatherPolicy: AutoGatherPolicy.FocusB); ShowToast("자동 채집: B자원 집중 (25:75)"); break;
                    case 4: SendPolicyUpdate(autoOps: true, infWt: (cur.InfantryWeight + 1) % 4); break;
                    case 5: SendPolicyUpdate(autoOps: true, rngWt: (cur.RangerWeight + 1) % 4); break;
                    case 6: SendPolicyUpdate(autoOps: true, hvyWt: (cur.HeavyWeight + 1) % 4); break;
                    case 7: SendPolicyUpdate(autoOps: !cur.AutoOpsEnabled); ShowToast(!cur.AutoOpsEnabled ? "자동 채집·생산 ON" : "자동 채집·생산 OFF"); break;
                    case 8: SendPolicyUpdate(autoOps: true, autoWorker: !cur.AutoWorker); break;
                    case 9: SendPolicyUpdate(autoOps: true, saveMode: !cur.SaveMode); ShowToast(!cur.SaveMode ? "자원 비축 ON (자동생산 일시정지)" : "자원 비축 OFF"); break;
                    case 10: EnterTargetMode(HudTargetMode.Rally); ShowToast("전선 집결지 지점을 좌클릭하세요"); break;
                    case 11: SendPolicyUpdate(autoOps: true, autoJoin: !cur.AutoJoin); break;
                }
            }
            else if (_hud.CentralTab == HudCentralTab.Build)
            {
                if (idx == 11) { EnterTargetMode(HudTargetMode.Demolish); return; }
                UnitKind? targetKind = null;
                if (_hud.BuildCat == 0 || _hud.BuildCat == 1)
                {
                    if (idx == 0) targetKind = UnitKind.Barracks;
                    else if (idx == 1) targetKind = UnitKind.Range;
                    else if (idx == 2) targetKind = UnitKind.Factory;
                }
                if (_hud.BuildCat == 0)
                {
                    if (idx == 4) targetKind = UnitKind.Base;
                    else if (idx == 5) targetKind = UnitKind.Turret;
                }
                else if (_hud.BuildCat == 2)
                {
                    if (idx == 0) targetKind = UnitKind.Base;
                    else if (idx == 1) targetKind = UnitKind.Turret;
                }
                if (targetKind.HasValue)
                    EnterTargetMode(HudTargetMode.Build, targetKind.Value);
            }
            else if (_hud.CentralTab == HudCentralTab.Research)
            {
                if (idx >= 0 && idx < 4)
                {
                    IssueResearchAction(0, (byte)idx);
                    ShowToast($"연구 요청: {GlHudRenderer.GetResearchKoreanName((ResearchKind)idx)}");
                    ResetAutoReturn();
                }
                else if (idx == 8) { IssueResearchAction(1, 0); ResetAutoReturn(); }
                else if (idx == 9) { IssueResearchAction(2, 0); ResetAutoReturn(); }
            }
            else if (_hud.CentralTab == HudCentralTab.Building)
            {
                var b = rts.FindUnit(_hud.SelectedBuildingId);
                if (b == null || b.Hp <= 0) { SwitchCentralTab(HudCentralTab.Combat); return; }

                if (b.IsUnderConstruction)
                {
                    if (idx == 0) { IssueAutoConstructAssist(b.Id); ShowToast("가장 가까운 여유 일꾼 협동 건설 파견"); }
                    else if (idx == 11) { IssueCancelOrDestroyBuilding(b.Id); SwitchCentralTab(HudCentralTab.Combat); ShowToast("건설 취소 (자원 75% 환급)"); }
                }
                else if (b.Kind == UnitKind.Turret)
                {
                    if (idx == 0) IssueToggleBuildingAutoProd(b.Id);
                    else if (idx == 4) { IssueRepairBuilding(b.Id); ShowToast("포탑 긴급 수리 (-30A)"); }
                    else if (idx == 11) { IssueCancelOrDestroyBuilding(b.Id); SwitchCentralTab(HudCentralTab.Combat); }
                }
                else
                {
                    if (idx == 0) IssueToggleBuildingAutoProd(b.Id);
                    else if (idx == 1) { IssueTrainAtBuilding(b.Id); ShowToast($"{GlHudRenderer.GetBuildingKoreanName(b.Kind)} 수동 1기 생산 요청"); }
                    else if (idx == 2) EnterTargetMode(HudTargetMode.Rally);
                    else if (idx == 3) SwitchCentralTab(HudCentralTab.Prod);
                    else if (idx == 4) { IssueRepairBuilding(b.Id); ShowToast("건물 긴급 수리 (-30A)"); }
                    else if (idx == 11) { IssueCancelOrDestroyBuilding(b.Id); SwitchCentralTab(HudCentralTab.Combat); }
                }
            }
        }

        private void ApplyProdPreset(int presetIdx)
        {
            _prodPresetIdx = presetIdx % 3;
            if (_prodPresetIdx == 0) { SendPolicyUpdate(autoOps: true, infWt: 2, rngWt: 2, hvyWt: 1); ShowToast("조합 프리셋: 균형 (보2 · 원2 · 전1)"); }
            else if (_prodPresetIdx == 1) { SendPolicyUpdate(autoOps: true, infWt: 3, rngWt: 2, hvyWt: 0); ShowToast("조합 프리셋: 보병 돌격 (보3 · 원2)"); }
            else { SendPolicyUpdate(autoOps: true, infWt: 1, rngWt: 1, hvyWt: 3); ShowToast("조합 프리셋: 기갑 화력 (보1 · 원1 · 전3)"); }
        }

        private void HandleContextTabCycle()
        {
            if (_hud.CentralTab == HudCentralTab.Combat)
            {
                var rts = ActiveSystem;
                if (rts == null) return;
                UnitKind[] order = { UnitKind.Infantry, UnitKind.Ranger, UnitKind.Heavy };
                var alive = new List<UnitKind>(3);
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
            else if (_hud.CentralTab == HudCentralTab.Prod)
            {
                ApplyProdPreset((_prodPresetIdx + 1) % 3);
            }
            else if (_hud.CentralTab == HudCentralTab.Build)
            {
                _hud.BuildCat = (_hud.BuildCat + 1) % 3;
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

        private void CycleStance()
        {
            _hud.CurrentStance = (UnitStance)(((int)_hud.CurrentStance + 1) % 3);
            var ids = GetActiveCombatSelectionOrAll();
            if (ids.Length > 0) IssueSetStance(ids, _hud.CurrentStance);
            ShowToast($"교전 태세 → {(_hud.CurrentStance == UnitStance.Aggressive ? "공격적" : (_hud.CurrentStance == UnitStance.Defensive ? "방어적" : "비공격"))}");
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
                bool match = bucket == 0
                    || (bucket == 1 && u.Kind == UnitKind.Infantry)
                    || (bucket == 2 && u.Kind == UnitKind.Ranger)
                    || (bucket == 3 && u.Kind == UnitKind.Heavy);
                if (match) _selectedIds.Add(u.Id);
            }
            SwitchCentralTab(HudCentralTab.Combat);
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
            SwitchCentralTab(HudCentralTab.Combat);
        }

        private void SaveCustomGroup(int slot)
        {
            if (slot < 0 || slot >= 4) return;
            _customGroups[slot].Clear();
            foreach (int id in _selectedIds) _customGroups[slot].Add(id);
            _hud.HasGroup[slot] = _customGroups[slot].Count > 0;
            ShowToast($"편대 {slot + 1} 등록 ({_customGroups[slot].Count}기)");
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
            SwitchCentralTab(HudCentralTab.Combat);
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
            if (_hud.CentralTab != HudCentralTab.Combat) { SwitchCentralTab(HudCentralTab.Combat); return; }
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
                SwitchCentralTab(HudCentralTab.Combat);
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
            for (int i = 0; i < 4; i++) { _customGroups[i].Clear(); _hud.HasGroup[i] = false; }
            _pulses.Clear();
            ClearTargetMode();
            SwitchCentralTab(HudCentralTab.Combat);
            _initialAutoPolicySent = false;
        }

        #endregion

        #region 키보드 입력 (듀얼 프리셋 지원)

        private void OnFormKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Control && e.KeyCode == Keys.A)
            {
                SelectRoleBucket(0);
                e.SuppressKeyPress = true;
                return;
            }

            _heldKeys.Add(e.KeyCode);

            if (e.KeyCode == Keys.F12) { _hud.SessionPopupOpen = !_hud.SessionPopupOpen; e.SuppressKeyPress = true; return; }
            if (e.KeyCode == Keys.Escape) { CancelOrReturn(clearSelection: true); e.SuppressKeyPress = true; return; }
            if (e.KeyCode == Keys.F9) { ToggleSpeed(); e.SuppressKeyPress = true; return; }
            if (e.KeyCode == Keys.F10) { StartReplay(); e.SuppressKeyPress = true; return; }
            if (e.KeyCode == Keys.F11) { _glView.ShowFlowFieldDebug = !_glView.ShowFlowFieldDebug; e.SuppressKeyPress = true; return; }
            if (e.KeyCode == Keys.P) { TogglePause(); return; }
            if (_hud.SessionPopupOpen) return;

            // 중앙 덱 탭 직통 전환
            if (e.KeyCode == Keys.F1) { SwitchCentralTab(HudCentralTab.Combat); e.SuppressKeyPress = true; return; }
            if (e.KeyCode == Keys.F2) { SwitchCentralTab(HudCentralTab.Prod); e.SuppressKeyPress = true; return; }
            if (e.KeyCode == Keys.F3) { SwitchCentralTab(HudCentralTab.Build); e.SuppressKeyPress = true; return; }
            if (e.KeyCode == Keys.F4) { SwitchCentralTab(HudCentralTab.Research); e.SuppressKeyPress = true; return; }
            if (_hud.Preset == HudControlPreset.CommandFirst)
            {
                if (e.KeyCode == Keys.G) { SwitchCentralTab(HudCentralTab.Prod); return; }
                if (e.KeyCode == Keys.B) { SwitchCentralTab(HudCentralTab.Build); return; }
                if (e.KeyCode == Keys.T) { SwitchCentralTab(HudCentralTab.Research); return; }
            }

            // 모니터 토글 & 카메라
            if (e.KeyCode == Keys.O) { _hud.MonitorCollapsed = !_hud.MonitorCollapsed; return; }
            if (e.KeyCode == Keys.Space) { FocusCameraOnSelectionOrBase(); e.SuppressKeyPress = true; return; }
            if (e.KeyCode == Keys.Home) { FocusCameraOnBase(); return; }

            // 역할군 & 편대 선택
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

            // 현재 조작 프리셋에 따른 3×4 커맨드 그리드 인덱스 매핑
            Keys[] grid = _hud.Preset == HudControlPreset.WasdCamera ? GridKeysWasd : GridKeysCmd;
            for (int i = 0; i < grid.Length; i++)
            {
                if (grid[i] == e.KeyCode)
                {
                    ExecuteDeckCell(i);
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

                // 안전장치: 비전투 탭에서도 전장 우클릭 시 즉시 전투 탭 복귀 + 이동/공격 동시 실행!
                if (_hud.CentralTab != HudCentralTab.Combat)
                    SwitchCentralTab(HudCentralTab.Combat);

                if (!_glView.ScreenToWorldMm(e.Location, out int wx, out int wy)) return;
                ExecuteWorldPointTarget(wx, wy, isRightClick: true);
            }
        }

        private void ExecuteWorldPointTarget(int wx, int wy, bool isRightClick)
        {
            var rts = ActiveSystem;
            if (rts == null) return;

            if (!isRightClick && _hud.TargetMode == HudTargetMode.Build && _hud.BuildPlacementKind.HasValue)
            {
                var kind = _hud.BuildPlacementKind.Value;
                if (rts.CanPlaceBuilding(kind, wx, wy) && rts.CanAfford(ControlledPlayerId, kind))
                {
                    IssueBuild(ToArray(_selectedIds), kind, wx, wy);
                    AddPulse(wx, wy, 0.98f, 0.78f, 0.22f);
                    if ((ModifierKeys & Keys.Shift) == 0)
                    {
                        ClearTargetMode();
                        SwitchCentralTab(HudCentralTab.Combat);
                    }
                    ShowToast($"{GlHudRenderer.GetBuildingKoreanName(kind)} 건설 착수 (여유 일꾼 자동 파견)");
                }
                else
                {
                    AddPulse(wx, wy, 0.98f, 0.28f, 0.28f);
                    ShowToast("배치 불가 지형 또는 자원 부족");
                }
                return;
            }

            if (!isRightClick && _hud.TargetMode == HudTargetMode.Rally)
            {
                IssueSetRally(wx, wy);
                AddPulse(wx, wy, 0.25f, 0.84f, 1.0f);
                ClearTargetMode();
                SwitchCentralTab(HudCentralTab.Combat);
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
                SwitchCentralTab(HudCentralTab.Combat);
                return;
            }

            var ids = GetActiveCombatSelectionOrAll();
            if (ids.Length == 0) return;

            if (!isRightClick && _hud.TargetMode == HudTargetMode.Move)
            {
                IssueMove(ids, wx, wy, attackMove: false);
                AddPulse(wx, wy, 0.29f, 0.87f, 0.50f);
                ClearTargetMode();
                return;
            }
            if (!isRightClick && _hud.TargetMode == HudTargetMode.AttackMove)
            {
                IssueMove(ids, wx, wy, attackMove: true);
                AddPulse(wx, wy, 0.98f, 0.57f, 0.24f);
                ClearTargetMode();
                return;
            }
            if (!isRightClick && _hud.TargetMode == HudTargetMode.Patrol)
            {
                IssuePatrol(ids, wx, wy);
                AddPulse(wx, wy, 0.76f, 0.52f, 0.98f);
                ClearTargetMode();
                return;
            }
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
                return;
            }
            var hitRes = FindResourceNodeAt(wx, wy);
            if (hitRes != null && HasSelectedWorker())
            {
                IssueGather(ToArray(_selectedIds), hitRes.Id);
                AddPulse(hitRes.Xmm, hitRes.Ymm, 0.25f, 0.90f, 1.0f);
                return;
            }
            var hitFriendly = FindUnitAt(wx, wy, ControlledPlayerId);
            if (hitFriendly != null && hitFriendly.IsUnderConstruction && HasSelectedWorker())
            {
                IssueConstructAssist(ToArray(_selectedIds), hitFriendly.Id);
                AddPulse(hitFriendly.Xmm, hitFriendly.Ymm, 1.0f, 0.78f, 0.25f);
                return;
            }

            IssueMove(ids, wx, wy, attackMove: forceAttackMove);
            if (forceAttackMove) AddPulse(wx, wy, 0.98f, 0.57f, 0.24f);
            else AddPulse(wx, wy, 0.29f, 0.87f, 0.50f);
        }

        private void OnViewMouseMove(object sender, MouseEventArgs e)
        {
            _lastMousePos = e.Location;
            _hud.MousePos = e.Location;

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
                        // 아군 건물 좌클릭 → 하단 중앙 건물 인스펙터 표시!
                        SwitchCentralTab(HudCentralTab.Building, hit.Id);
                        AddPulse(hit.Xmm, hit.Ymm, 0.96f, 0.45f, 0.72f);
                        return;
                    }
                    if (!additive) _selectedIds.Clear();
                    if (hit != null) _selectedIds.Add(hit.Id);
                    SwitchCentralTab(HudCentralTab.Combat);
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
                if (_selectedIds.Count > 0 || _hud.CentralTab == HudCentralTab.Building)
                    SwitchCentralTab(HudCentralTab.Combat);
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
            if (_hud.AutoReturnEnabled && (_hud.CentralTab == HudCentralTab.Prod || _hud.CentralTab == HudCentralTab.Research))
            {
                _hud.AutoReturnTimer -= dt;
                if (_hud.AutoReturnTimer <= 0f)
                {
                    SwitchCentralTab(HudCentralTab.Combat);
                    ShowToast("5초 무조작 → 전투 탭 자동 복귀");
                }
            }

            if (_opt.IsNetworkMode) _netSession.Update(dt);
            else _localSession.Update(dt);

            // 인간 플레이어 자동 채집·자동 생산 기본 활성화 (Lockstep 커맨드로 결정론적 1회 전송)
            if (!_initialAutoPolicySent && CurrentMode == SessionMode.Live && ActiveSystem != null && CurrentTick >= 1)
            {
                bool humanControlled = _opt.IsNetworkMode ? !_netSession.AiEnabled : !_localSession.P1AiEnabled;
                if (humanControlled)
                {
                    SendPolicyUpdate(autoOps: true, gatherPolicy: AutoGatherPolicy.Auto, saveMode: false, autoWorker: true, autoJoin: true, infWt: 2, rngWt: 1, hvyWt: 1);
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
            if (rts != null && _selectedIds.Count > 0)
                _selectedIds.RemoveWhere(id => { var u = rts.FindUnit(id); return u == null || u.Hp <= 0; });

            SyncHudState(rts);

            GlBuildGhost? ghost = null;
            if (_hud.TargetMode == HudTargetMode.Build && _hud.BuildPlacementKind.HasValue && rts != null && CurrentMode == SessionMode.Live &&
                _glView.ScreenToWorldMm(_lastMousePos, out int gx, out int gy))
            {
                ghost = new GlBuildGhost
                {
                    Kind = _hud.BuildPlacementKind.Value,
                    Xmm = gx,
                    Ymm = gy,
                    CanPlace = rts.CanPlaceBuilding(_hud.BuildPlacementKind.Value, gx, gy) &&
                               rts.CanAfford(ControlledPlayerId, _hud.BuildPlacementKind.Value)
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
        }

        private void SyncHudState(PlaytestRtsSystem rts)
        {
            _hud.ControlledPlayerId = ControlledPlayerId;
            _hud.CurrentTick = CurrentTick;
            _hud.SpeedMultiplier = _opt.IsNetworkMode ? _netSession.SpeedMultiplier : _localSession.SpeedMultiplier;
            _hud.IsPaused = _opt.IsNetworkMode ? _netSession.IsPaused : _localSession.IsPaused;
            _hud.ShowFlowField = _glView.ShowFlowFieldDebug;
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

        private void StepAutoCapture(PlaytestRtsSystem rts)
        {
            int tick = CurrentTick;
            if (_captureStage == 0 && tick >= 120)
            {
                _glView.CamX = 44f; _glView.CamZ = 34f; _glView.CamDist = 82f; _glView.CamPitchDeg = 52f;
                _glView.UpdateCameraMatrices();
                _glView.RequestScreenshot(System.IO.Path.Combine(_opt.CaptureDir, "hud_v3_1_combat.png"));
                _captureStage = 1;
            }
            else if (_captureStage == 1 && tick >= 140)
            {
                SwitchCentralTab(HudCentralTab.Prod);
                _glView.RequestScreenshot(System.IO.Path.Combine(_opt.CaptureDir, "hud_v3_1_prod.png"));
                _captureStage = 2;
            }
            else if (_captureStage == 2 && tick >= 160)
            {
                _hud.SessionPopupOpen = true;
                _glView.RequestScreenshot(System.IO.Path.Combine(_opt.CaptureDir, "hud_v3_1_popup.png"));
                _captureStage = 3;
            }
            else if (_captureStage == 3 && tick >= 180)
            {
                _captureStage = 4;
                Close();
            }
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
