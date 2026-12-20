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
        private readonly Label _lblBanner;
        private readonly Timer _frameTimer;
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private double _lastFrameSec;

        // UI 컨트롤
        private readonly Label _lblStatus;
        private readonly Label _lblSync;
        private readonly Button _btnSpeed;
        private readonly Button _btnView;
        private readonly Button _btnP1Ai;
        private readonly Button _btnP2Ai;
        private readonly Button _btnReplay;
        private readonly Button _btnPause;
        private readonly Button _btnFlowDebug;

        // 입력 / 카메라 상태
        private readonly HashSet<int> _selectedIds = new HashSet<int>();
        private readonly HashSet<Keys> _heldKeys = new HashSet<Keys>();
        private bool _isDragging;
        private Point _dragStart;
        private Point _dragCurrent;
        private bool _isCameraPanning;
        private Point _panLastMouse;
        private bool _attackMoveMode;
        private UnitKind? _buildPlacementKind;
        private Point _lastMousePos;
        private readonly List<GlClickPulse> _pulses = new List<GlClickPulse>(16);
        private int _captureStage;

        public PlaytestForm(PlaytestLaunchOptions opt = null)
        {
            _opt = opt ?? new PlaytestLaunchOptions();

            BackColor = Color.FromArgb(17, 23, 33);
            KeyPreview = true;
            MinimumSize = new Size(520, 380);

            if (_opt.IsNetworkMode)
            {
                Text = $"LockstepKit 3D OpenGL [{_opt.PlayerName}] — DedicatedServer UDP {_opt.NetHost}:{_opt.NetPort}";
                _netSession = new NetworkPlaytestSession(_opt.NetHost, _opt.NetPort, _opt.PlayerName, _opt.StartAiVsAi, _opt.LogDir, _opt.ExpectedPlayers);
                _netSession.SpeedMultiplier = Math.Max(1, _opt.InitialSpeed);
            }
            else
            {
                Text = "LockstepKit 3D OpenGL Playtest — Quarter-View RTS & Replay Sandbox";
                _localSession = new PlaytestSession();
                _localSession.SpeedMultiplier = Math.Max(1, _opt.InitialSpeed);
            }

            ApplyWindowPlacement();

            // ── 상단 HUD 패널 ──
            var topPanel = new Panel
            {
                Dock = DockStyle.Top,
                Height = 106,
                BackColor = Color.FromArgb(24, 32, 46),
                Padding = new Padding(8, 5, 8, 5)
            };

            var infoRow = new Panel { Dock = DockStyle.Top, Height = 26 };
            _lblStatus = new Label
            {
                Dock = DockStyle.Left,
                AutoSize = true,
                ForeColor = Color.FromArgb(226, 232, 240),
                Font = new Font("Malgun Gothic", 9f, FontStyle.Bold),
                TextAlign = ContentAlignment.MiddleLeft
            };
            _lblSync = new Label
            {
                Dock = DockStyle.Right,
                AutoSize = true,
                ForeColor = Color.FromArgb(74, 222, 128),
                Font = new Font("Consolas", 9f, FontStyle.Bold),
                TextAlign = ContentAlignment.MiddleRight
            };
            infoRow.Controls.Add(_lblStatus);
            infoRow.Controls.Add(_lblSync);

            var btnRow = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = true,
                Padding = new Padding(0, 3, 0, 0)
            };

            var btnWorker = MakeButton("4:일꾼(40A·3s)", Color.FromArgb(202, 138, 4), () => IssueTrain(UnitKind.Worker));
            var btnBase = MakeButton("N:멀티본진(280A)", Color.FromArgb(30, 64, 175), () => EnterBuildMode(UnitKind.Base));
            var btnBks = MakeButton("B:병영(100A)", Color.FromArgb(15, 118, 110), () => EnterBuildMode(UnitKind.Barracks));
            var btnRngB = MakeButton("R:사격장(110A/20B)", Color.FromArgb(14, 116, 144), () => EnterBuildMode(UnitKind.Range));
            var btnFac = MakeButton("G:공장(110A/60B)", Color.FromArgb(109, 40, 217), () => EnterBuildMode(UnitKind.Factory));
            var btnTur = MakeButton("T:포탑(70A/30B)", Color.FromArgb(180, 83, 9), () => EnterBuildMode(UnitKind.Turret));
            var btnInf = MakeButton("1:보병(50A·2.5s)", Color.FromArgb(37, 99, 235), () => IssueTrain(UnitKind.Infantry));
            var btnRng = MakeButton("2:원거리(65A/20B·3.3s)", Color.FromArgb(8, 145, 178), () => IssueTrain(UnitKind.Ranger));
            var btnHvy = MakeButton("3:전차(50A/100B·5s)", Color.FromArgb(124, 58, 237), () => IssueTrain(UnitKind.Heavy));
            var btnHeal = MakeButton("H:회복(40A)", Color.FromArgb(22, 163, 74), IssueHealSelected);
            var btnCamReset = MakeButton("C:카메라", Color.FromArgb(71, 85, 105), () => _glView.ResetCamera());
            _btnFlowDebug = MakeButton("V:FF표시:OFF", Color.FromArgb(51, 65, 85), ToggleFlowFieldDebug);

            int curSpeed = _opt.IsNetworkMode ? _netSession.SpeedMultiplier : _localSession.SpeedMultiplier;
            _btnSpeed = MakeButton($"배속:{curSpeed}x", Color.FromArgb(51, 65, 85), ToggleSpeed);
            _btnPause = MakeButton("일시정지", Color.FromArgb(51, 65, 85), TogglePause);
            _btnReplay = MakeButton("리플레이", Color.FromArgb(217, 119, 6), StartReplay);

            if (_opt.IsNetworkMode)
            {
                _btnP1Ai = MakeButton(_netSession.AiEnabled ? "내 AI:ON" : "내 AI:OFF", Color.FromArgb(14, 165, 233), ToggleNetAi);
                btnRow.Controls.AddRange(new Control[] { btnWorker, btnBase, btnBks, btnRngB, btnFac, btnTur, btnInf, btnRng, btnHvy, btnHeal, btnCamReset, _btnFlowDebug, _btnSpeed, _btnP1Ai, _btnReplay });
            }
            else
            {
                _btnView = MakeButton("시점:P1", Color.FromArgb(51, 65, 85), ToggleView);
                _btnP1Ai = MakeButton("P1 AI:OFF", Color.FromArgb(51, 65, 85), ToggleP1Ai);
                _btnP2Ai = MakeButton("P2 AI:ON", Color.FromArgb(51, 65, 85), ToggleP2Ai);
                var btnAiVsAi = MakeButton("AI vs AI", Color.FromArgb(14, 165, 233), StartAiVsAiMatch);
                var btnNew = MakeButton("새 판", Color.FromArgb(185, 28, 28), StartNewMatch);
                btnRow.Controls.AddRange(new Control[] { btnWorker, btnBase, btnBks, btnRngB, btnFac, btnTur, btnInf, btnRng, btnHvy, btnHeal, btnCamReset, _btnFlowDebug, _btnSpeed, _btnPause, _btnView, _btnP1Ai, _btnP2Ai, btnAiVsAi, _btnReplay, btnNew });
            }

            topPanel.Controls.Add(btnRow);
            topPanel.Controls.Add(infoRow);

            // ── 하단 조작 안내 바 ──
            var bottomBar = new Label
            {
                Dock = DockStyle.Bottom,
                Height = 26,
                BackColor = Color.FromArgb(20, 27, 39),
                ForeColor = Color.FromArgb(148, 163, 184),
                Font = new Font("Malgun Gothic", 8.5f),
                TextAlign = ContentAlignment.MiddleCenter,
                Text = "256x256 순수채집 RTS: A(시안/생체)·B(에메랄드/기계) 1자원1유닛 점유 | N 멀티본진 · B 병영(1보병) · R 사격장(2원거리) · G 공장(3전차) · T 포탑 · 4 일꾼 | WASD/휠/QE 카메라"
            };

            // ── 중앙 3D OpenGL 뷰포트 ──
            _glView = new OpenGlViewport { Dock = DockStyle.Fill };
            _glView.MouseDown += OnViewMouseDown;
            _glView.MouseMove += OnViewMouseMove;
            _glView.MouseUp += OnViewMouseUp;
            _glView.MouseDoubleClick += OnViewDoubleClick;
            _glView.MouseWheel += OnViewMouseWheel;

            // 접속 대기 / 승패 배너 (필요할 때만 표시)
            _lblBanner = new Label
            {
                Visible = false,
                AutoSize = false,
                Height = 56,
                Dock = DockStyle.Top,
                BackColor = Color.FromArgb(30, 41, 59),
                ForeColor = Color.Gold,
                Font = new Font("Malgun Gothic", 12f, FontStyle.Bold),
                TextAlign = ContentAlignment.MiddleCenter
            };

            Controls.Add(_glView);
            Controls.Add(_lblBanner);
            Controls.Add(topPanel);
            Controls.Add(bottomBar);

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

        private void ApplyWindowPlacement()
        {
            var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1600, 900);
            if (string.Equals(_opt.WindowPos, "left", StringComparison.OrdinalIgnoreCase))
            {
                StartPosition = FormStartPosition.Manual;
                int w = Math.Max(640, area.Width / 2 - 8);
                int h = Math.Min(820, area.Height - 40);
                Bounds = new Rectangle(area.Left + 4, area.Top + (area.Height - h) / 2, w, h);
            }
            else if (string.Equals(_opt.WindowPos, "right", StringComparison.OrdinalIgnoreCase))
            {
                StartPosition = FormStartPosition.Manual;
                int w = Math.Max(640, area.Width / 2 - 8);
                int h = Math.Min(820, area.Height - 40);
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
                Bounds = new Rectangle(
                    area.Left + (isRight ? hw + 4 : 2),
                    area.Top + (isBottom ? hh + 4 : 2),
                    hw, hh);
            }
            else
            {
                Width = 1280;
                Height = 820;
                StartPosition = FormStartPosition.CenterScreen;
            }
        }

        private Button MakeButton(string text, Color bg, Action onClick)
        {
            var b = new Button
            {
                Text = text,
                AutoSize = true,
                Height = 28,
                FlatStyle = FlatStyle.Flat,
                BackColor = bg,
                ForeColor = Color.White,
                Font = new Font("Malgun Gothic", 8.5f, FontStyle.Bold),
                Margin = new Padding(0, 0, 5, 0),
                TabStop = false
            };
            b.FlatAppearance.BorderSize = 0;
            b.Click += (_, __) => { onClick(); _glView.Focus(); };
            return b;
        }

        #region 세션 통합 접근자

        private SessionMode CurrentMode => _opt.IsNetworkMode ? _netSession.Mode : _localSession.Mode;
        private PlaytestRtsSystem ActiveSystem => _opt.IsNetworkMode ? _netSession.ActiveSystem : _localSession.ActiveSystem;
        private float InterpFactor => _opt.IsNetworkMode ? _netSession.InterpolationFactor : _localSession.InterpolationFactor;
        private int ControlledPlayerId => _opt.IsNetworkMode ? Math.Max(1, _netSession.LocalPlayerId) : _localSession.ViewedPlayerId;
        private int CurrentTick => _opt.IsNetworkMode ? _netSession.CurrentTick : _localSession.CurrentTick;
        private int DesyncCount => _opt.IsNetworkMode ? _netSession.DesyncCount : _localSession.DesyncCount;

        private void IssueTrain(UnitKind kind)
        {
            if (_opt.IsNetworkMode) _netSession.IssueTrain(kind);
            else _localSession.IssueTrain(kind);
        }

        private void IssueGather(int[] ids, int resourceNodeId)
        {
            if (_opt.IsNetworkMode) _netSession.IssueGather(ids, resourceNodeId);
            else _localSession.IssueGather(ids, resourceNodeId);
        }

        private void IssueBuild(int[] ids, UnitKind kind, int xMm, int yMm)
        {
            if (_opt.IsNetworkMode) _netSession.IssueBuild(ids, kind, xMm, yMm);
            else _localSession.IssueBuild(ids, kind, xMm, yMm);
        }

        private void IssueConstructAssist(int[] ids, int buildingId)
        {
            if (_opt.IsNetworkMode) _netSession.IssueConstructAssist(ids, buildingId);
            else _localSession.IssueConstructAssist(ids, buildingId);
        }

        private void EnterBuildMode(UnitKind kind)
        {
            if (CurrentMode != SessionMode.Live) return;
            _attackMoveMode = false;
            _buildPlacementKind = kind;
            _glView.Cursor = Cursors.Cross;
        }

        private void CancelBuildMode()
        {
            _buildPlacementKind = null;
            if (!_attackMoveMode) _glView.Cursor = Cursors.Default;
        }

        private void IssueMove(int[] ids, int x, int y, bool attackMove)
        {
            if (_opt.IsNetworkMode) _netSession.IssueMove(ids, x, y, attackMove);
            else _localSession.IssueMove(ids, x, y, attackMove);
        }

        private void IssueAttack(int[] ids, int targetId)
        {
            if (_opt.IsNetworkMode) _netSession.IssueAttack(ids, targetId);
            else _localSession.IssueAttack(ids, targetId);
        }

        private void IssueStop(int[] ids)
        {
            if (_opt.IsNetworkMode) _netSession.IssueStop(ids);
            else _localSession.IssueStop(ids);
        }

        private void IssueHeal(int[] ids)
        {
            if (_opt.IsNetworkMode) _netSession.IssueHeal(ids);
            else _localSession.IssueHeal(ids);
        }

        #endregion

        #region 버튼 / 단축키

        private void ToggleFlowFieldDebug()
        {
            _glView.ShowFlowFieldDebug = !_glView.ShowFlowFieldDebug;
            _btnFlowDebug.Text = _glView.ShowFlowFieldDebug ? "V:FF표시:ON" : "V:FF표시:OFF";
            _btnFlowDebug.BackColor = _glView.ShowFlowFieldDebug ? Color.FromArgb(14, 116, 144) : Color.FromArgb(51, 65, 85);
        }

        private void ToggleSpeed()
        {
            int cur = _opt.IsNetworkMode ? _netSession.SpeedMultiplier : _localSession.SpeedMultiplier;
            int next = cur == 1 ? 2 : (cur == 2 ? 4 : (cur == 4 ? 8 : 1));
            if (_opt.IsNetworkMode) _netSession.SpeedMultiplier = next;
            else _localSession.SpeedMultiplier = next;
            _btnSpeed.Text = $"배속:{next}x";
        }

        private void TogglePause()
        {
            if (_opt.IsNetworkMode)
            {
                _netSession.IsPaused = !_netSession.IsPaused;
                _btnPause.Text = _netSession.IsPaused ? "재개" : "일시정지";
            }
            else
            {
                _localSession.IsPaused = !_localSession.IsPaused;
                _btnPause.Text = _localSession.IsPaused ? "재개" : "일시정지";
            }
        }

        private void ToggleNetAi()
        {
            _netSession.AiEnabled = !_netSession.AiEnabled;
            _btnP1Ai.Text = _netSession.AiEnabled ? "내 AI:ON" : "내 AI:OFF";
        }

        private void ToggleView()
        {
            _localSession.ViewedPlayerId = _localSession.ViewedPlayerId == 1 ? 2 : 1;
            _selectedIds.Clear();
            _btnView.Text = _localSession.ViewedPlayerId == 1 ? "시점:P1" : "시점:P2";
        }

        private void ToggleP1Ai()
        {
            _localSession.P1AiEnabled = !_localSession.P1AiEnabled;
            _btnP1Ai.Text = _localSession.P1AiEnabled ? "P1 AI:ON" : "P1 AI:OFF";
        }

        private void ToggleP2Ai()
        {
            _localSession.P2AiEnabled = !_localSession.P2AiEnabled;
            _btnP2Ai.Text = _localSession.P2AiEnabled ? "P2 AI:ON" : "P2 AI:OFF";
        }

        private void StartAiVsAiMatch()
        {
            if (_opt.IsNetworkMode) return;
            _localSession.P1AiEnabled = true;
            _localSession.P2AiEnabled = true;
            _btnP1Ai.Text = "P1 AI:ON";
            _btnP2Ai.Text = "P2 AI:ON";
            if (_localSession.SpeedMultiplier < 2)
            {
                _localSession.SpeedMultiplier = 2;
                _btnSpeed.Text = "배속:2x";
            }
            StartNewMatch();
        }

        private void StartReplay()
        {
            bool ok = _opt.IsNetworkMode
                ? _netSession.StartReplayFromCurrentMatch()
                : _localSession.StartReplayFromCurrentMatch();
            if (ok)
            {
                _selectedIds.Clear();
                _attackMoveMode = false;
                _btnPause.Text = "일시정지";
            }
        }

        private void StartNewMatch()
        {
            if (_opt.IsNetworkMode) return;
            _localSession.StartNewLiveMatch();
            _selectedIds.Clear();
            _pulses.Clear();
            _attackMoveMode = false;
            _btnPause.Text = "일시정지";
        }

        private void IssueHealSelected()
        {
            if (_selectedIds.Count == 0) SelectAllMyUnits();
            if (_selectedIds.Count > 0) IssueHeal(ToArray(_selectedIds));
        }

        private void SelectAllMyUnits()
        {
            var rts = ActiveSystem;
            if (rts == null) return;
            _selectedIds.Clear();
            int me = ControlledPlayerId;
            for (int i = 0; i < rts.Units.Count; i++)
            {
                var u = rts.Units[i];
                if (u.OwnerId == me && u.Hp > 0 && PlaytestRtsSystem.IsCombatUnit(u.Kind))
                    _selectedIds.Add(u.Id);
            }
        }

        private void OnFormKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Control && e.KeyCode == Keys.A)
            {
                SelectAllMyUnits();
                e.SuppressKeyPress = true;
                return;
            }

            _heldKeys.Add(e.KeyCode);

            switch (e.KeyCode)
            {
                case Keys.D1: IssueTrain(UnitKind.Infantry); break;
                case Keys.D2: IssueTrain(UnitKind.Ranger); break;
                case Keys.D3: IssueTrain(UnitKind.Heavy); break;
                case Keys.D4: IssueTrain(UnitKind.Worker); break;
                case Keys.N: EnterBuildMode(UnitKind.Base); break;
                case Keys.B: EnterBuildMode(UnitKind.Barracks); break;
                case Keys.R: EnterBuildMode(UnitKind.Range); break;
                case Keys.G: EnterBuildMode(UnitKind.Factory); break;
                case Keys.T: EnterBuildMode(UnitKind.Turret); break;
                case Keys.H: IssueHealSelected(); break;
                case Keys.V: ToggleFlowFieldDebug(); break;
                case Keys.C:
                case Keys.Home:
                    _glView.ResetCamera();
                    break;
                case Keys.X:
                    if (_selectedIds.Count > 0) IssueStop(ToArray(_selectedIds));
                    _attackMoveMode = false;
                    _buildPlacementKind = null;
                    _glView.Cursor = Cursors.Default;
                    break;
                case Keys.F:
                    if (_selectedIds.Count > 0)
                    {
                        _buildPlacementKind = null;
                        _attackMoveMode = true;
                        _glView.Cursor = Cursors.Cross;
                    }
                    break;
                case Keys.Escape:
                    _attackMoveMode = false;
                    _buildPlacementKind = null;
                    _glView.Cursor = Cursors.Default;
                    _selectedIds.Clear();
                    break;
                case Keys.Space:
                    if (!_opt.IsNetworkMode)
                    {
                        TogglePause();
                        e.SuppressKeyPress = true;
                    }
                    break;
            }
        }

        private void OnFormKeyUp(object sender, KeyEventArgs e)
        {
            _heldKeys.Remove(e.KeyCode);
        }

        #endregion

        #region 마우스 입력 (3D 레이캐스트)

        private void OnViewMouseWheel(object sender, MouseEventArgs e)
        {
            float step = Math.Max(3.5f, _glView.CamDist * 0.12f);
            _glView.Zoom(e.Delta > 0 ? -step : step);
        }

        private void OnViewMouseDown(object sender, MouseEventArgs e)
        {
            _glView.Focus();

            if (e.Button == MouseButtons.Middle)
            {
                _isCameraPanning = true;
                _panLastMouse = e.Location;
                _glView.Cursor = Cursors.SizeAll;
                return;
            }

            if (CurrentMode != SessionMode.Live) return;

            if (e.Button == MouseButtons.Left)
            {
                if (_buildPlacementKind.HasValue)
                {
                    if (_glView.ScreenToWorldMm(e.Location, out int bx, out int by))
                    {
                        var rts = ActiveSystem;
                        if (rts != null && rts.CanPlaceBuilding(_buildPlacementKind.Value, bx, by))
                        {
                            IssueBuild(ToArray(_selectedIds), _buildPlacementKind.Value, bx, by);
                            AddPulse(bx, by, 0.25f, 0.90f, 1.0f);
                            CancelBuildMode();
                        }
                        else
                        {
                            AddPulse(bx, by, 0.98f, 0.28f, 0.28f);
                        }
                    }
                    return;
                }

                if (_attackMoveMode && _selectedIds.Count > 0)
                {
                    if (_glView.ScreenToWorldMm(e.Location, out int wx, out int wy))
                    {
                        IssueMove(ToArray(_selectedIds), wx, wy, attackMove: true);
                        AddPulse(wx, wy, 0.98f, 0.57f, 0.24f);
                    }
                    _attackMoveMode = false;
                    _glView.Cursor = Cursors.Default;
                    return;
                }

                _isDragging = true;
                _dragStart = e.Location;
                _dragCurrent = e.Location;
            }
            else if (e.Button == MouseButtons.Right)
            {
                if (_buildPlacementKind.HasValue)
                {
                    CancelBuildMode();
                    return;
                }
                if (_selectedIds.Count == 0) return;

                _attackMoveMode = false;
                _glView.Cursor = Cursors.Default;
                if (!_glView.ScreenToWorldMm(e.Location, out int wx, out int wy)) return;

                bool forceAttackMove = (ModifierKeys & Keys.Shift) != 0;
                var hitEnemy = FindEnemyUnitAt(wx, wy, ControlledPlayerId);
                if (hitEnemy != null)
                {
                    IssueAttack(ToArray(_selectedIds), hitEnemy.Id);
                    AddPulse(hitEnemy.Xmm, hitEnemy.Ymm, 0.97f, 0.44f, 0.44f);
                    return;
                }

                // 일꾼이 포함된 선택에서 광물 노드 우클릭 → 자동 채집!
                var hitRes = FindResourceNodeAt(wx, wy);
                if (hitRes != null && HasSelectedWorker())
                {
                    IssueGather(ToArray(_selectedIds), hitRes.Id);
                    AddPulse(hitRes.Xmm, hitRes.Ymm, 0.25f, 0.90f, 1.0f);
                    return;
                }

                // 일꾼이 포함된 선택에서 아군 미완공 건물 우클릭 → 협동 건설!
                var hitFriendly = FindUnitAt(wx, wy, ControlledPlayerId);
                if (hitFriendly != null && hitFriendly.IsUnderConstruction && HasSelectedWorker())
                {
                    IssueConstructAssist(ToArray(_selectedIds), hitFriendly.Id);
                    AddPulse(hitFriendly.Xmm, hitFriendly.Ymm, 1.0f, 0.78f, 0.25f);
                    return;
                }

                IssueMove(ToArray(_selectedIds), wx, wy, attackMove: forceAttackMove);
                if (forceAttackMove) AddPulse(wx, wy, 0.98f, 0.57f, 0.24f);
                else AddPulse(wx, wy, 0.29f, 0.87f, 0.50f);
            }
        }

        private void OnViewMouseMove(object sender, MouseEventArgs e)
        {
            _lastMousePos = e.Location;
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
            if (!additive) _selectedIds.Clear();

            int me = ControlledPlayerId;
            if (dx < 6 && dy < 6)
            {
                if (_glView.ScreenToWorldMm(e.Location, out int wx, out int wy))
                {
                    var hit = FindUnitAt(wx, wy, ownerFilter: me);
                    if (hit != null && !PlaytestRtsSystem.IsBuilding(hit.Kind))
                        _selectedIds.Add(hit.Id);
                }
            }
            else
            {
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
            }
        }

        private void OnViewDoubleClick(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left || CurrentMode != SessionMode.Live) return;
            var rts = ActiveSystem;
            if (rts == null) return;
            if (!_glView.ScreenToWorldMm(e.Location, out int wx, out int wy)) return;

            int me = ControlledPlayerId;
            var hit = FindUnitAt(wx, wy, ownerFilter: me);
            if (hit == null || hit.Kind == UnitKind.Base) return;

            _selectedIds.Clear();
            for (int i = 0; i < rts.Units.Count; i++)
            {
                var u = rts.Units[i];
                if (u.OwnerId == me && u.Hp > 0 && u.Kind == hit.Kind)
                    _selectedIds.Add(u.Id);
            }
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
                long dx = u.Xmm - wx;
                long dy = u.Ymm - wy;
                long d2 = dx * dx + dy * dy;
                if (d2 <= (long)hitR * hitR && d2 < bestDistSq)
                {
                    bestDistSq = d2;
                    best = u;
                }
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
                long dx = u.Xmm - wx;
                long dy = u.Ymm - wy;
                long d2 = dx * dx + dy * dy;
                if (d2 <= (long)hitR * hitR && d2 < bestDistSq)
                {
                    bestDistSq = d2;
                    best = u;
                }
            }
            return best;
        }

        #endregion

        #region 프레임 루프 & HUD

        private void OnFrameTick(object sender, EventArgs e)
        {
            double now = _clock.Elapsed.TotalSeconds;
            float dt = (float)Math.Min(0.1, Math.Max(0.0, now - _lastFrameSec));
            _lastFrameSec = now;

            UpdateCameraFromKeyboard(dt);

            if (_opt.IsNetworkMode) _netSession.Update(dt);
            else _localSession.Update(dt);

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

            if (_opt.IsNetworkMode)
            {
                _glView.BorderAccent = _netSession.LocalPlayerId == 1 ? Color.FromArgb(59, 130, 246)
                    : _netSession.LocalPlayerId == 2 ? Color.FromArgb(239, 68, 68)
                    : _netSession.LocalPlayerId == 3 ? Color.FromArgb(6, 182, 212)
                    : _netSession.LocalPlayerId == 4 ? Color.FromArgb(249, 115, 22)
                    : Color.FromArgb(71, 85, 105);
            }

            UpdateHudAndBanner();
            GlBuildGhost? ghost = null;
            if (_buildPlacementKind.HasValue && rts != null && CurrentMode == SessionMode.Live &&
                _glView.ScreenToWorldMm(_lastMousePos, out int gx, out int gy))
            {
                ghost = new GlBuildGhost
                {
                    Kind = _buildPlacementKind.Value,
                    Xmm = gx,
                    Ymm = gy,
                    CanPlace = rts.CanPlaceBuilding(_buildPlacementKind.Value, gx, gy) &&
                               rts.CanAfford(ControlledPlayerId, _buildPlacementKind.Value)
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
                ghost);

            if (!string.IsNullOrEmpty(_opt.CaptureDir) && rts != null)
                StepAutoCapture(rts);
        }

        private void StepAutoCapture(PlaytestRtsSystem rts)
        {
            int tick = CurrentTick;
            string syncInfo = $"Desync:{DesyncCount} | P1(A:{rts.GetResourceA(1)} B:{rts.GetResourceB(1)} {rts.CountUnits(1)}기 큐:{rts.CountQueuedUnits(1)} 본:{rts.CountUnitsOfKind(1, UnitKind.Base)}) vs P2(A:{rts.GetResourceA(2)} B:{rts.GetResourceB(2)} {rts.CountUnits(2)}기 큐:{rts.CountQueuedUnits(2)} 본:{rts.CountUnitsOfKind(2, UnitKind.Base)})";

            if (_captureStage == 0 && tick >= 450)
            {
                // 샷 1: P1 본진+앞마당 클로즈업 (채집 진행 바, 생산 진행 바 + 대기열 핍, A/B 자원)
                _glView.CamX = 44f;
                _glView.CamZ = 30f;
                _glView.CamDist = 62f;
                _glView.CamPitchDeg = 52f;
                _glView.ShowFlowFieldDebug = false;
                _glView.UpdateCameraMatrices();
                _glView.RequestScreenshot(
                    System.IO.Path.Combine(_opt.CaptureDir, "shot1_economy_queue.png"),
                    $"[Tick {tick}] 초반 경제 · 일꾼 채집 바 & 건물 생산 큐  |  {syncInfo}");
                _captureStage = 1;
            }
            else if (_captureStage == 1 && tick >= 1500)
            {
                // 샷 2: 256x256 전체 전장 · 멀티 확장 & 다중 채널 횡대 이동
                _glView.CamX = 128f;
                _glView.CamZ = 128f;
                _glView.CamDist = 205f;
                _glView.CamPitchDeg = 54f;
                _glView.ShowFlowFieldDebug = false;
                _glView.UpdateCameraMatrices();
                _glView.RequestScreenshot(
                    System.IO.Path.Combine(_opt.CaptureDir, "shot2_multichannel_battle.png"),
                    $"[Tick {tick}] 중반 256x256 멀티 확장 & 다중 채널 교전  |  {syncInfo}");
                _captureStage = 2;
            }
            else if (_captureStage == 2 && tick >= 1650)
            {
                // 샷 3: Flow Field 벡터 오버레이 + 횡대 행군 클로즈업
                _glView.CamX = 116f;
                _glView.CamZ = 82f;
                _glView.CamDist = 115f;
                _glView.CamPitchDeg = 54f;
                _glView.ShowFlowFieldDebug = true;
                _glView.UpdateCameraMatrices();
                _glView.RequestScreenshot(
                    System.IO.Path.Combine(_opt.CaptureDir, "shot3_flowfield_vectors.png"),
                    $"[Tick {tick}] Flow Field 벡터 오버레이(V) & 횡대 행군  |  {syncInfo}");
                _captureStage = 3;
            }
            else if (_captureStage == 3 && tick >= 1700)
            {
                _captureStage = 4;
                Close();
            }
        }

        private void UpdateCameraFromKeyboard(float dt)
        {
            if (_heldKeys.Count == 0) return;
            float moveSpeed = _glView.CamDist * 0.65f * dt;
            float right = 0f, forward = 0f;

            if (_heldKeys.Contains(Keys.D) || _heldKeys.Contains(Keys.Right)) right += moveSpeed;
            if (_heldKeys.Contains(Keys.A) || _heldKeys.Contains(Keys.Left)) right -= moveSpeed;
            if (_heldKeys.Contains(Keys.W) || _heldKeys.Contains(Keys.Up)) forward += moveSpeed;
            if (_heldKeys.Contains(Keys.S) || _heldKeys.Contains(Keys.Down)) forward -= moveSpeed;

            if (right != 0f || forward != 0f)
                _glView.Pan(right, forward);

            if (_heldKeys.Contains(Keys.Q)) _glView.RotateYaw(-55f * dt);
            if (_heldKeys.Contains(Keys.E)) _glView.RotateYaw(55f * dt);
        }

        private void UpdateHudAndBanner()
        {
            var rts = ActiveSystem;

            if (_opt.IsNetworkMode && !_netSession.GameStarted)
            {
                _lblStatus.Text = $"[OpenGL 3D · UDP {_opt.NetHost}:{_opt.NetPort}] {_netSession.ConnectionState}";
                _lblSync.ForeColor = Color.FromArgb(251, 191, 36);
                _lblSync.Text = $"Ping:{(_netSession.PingMs >= 0 ? _netSession.PingMs + "ms" : "-")}";
                _lblBanner.Text = _netSession.ConnectionState;
                _lblBanner.ForeColor = Color.LightSkyBlue;
                _lblBanner.Visible = true;
                _btnReplay.Enabled = false;
                return;
            }

            if (rts == null) return;

            if (rts.WinnerPlayerId != 0)
            {
                string title;
                switch (rts.WinnerPlayerId)
                {
                    case 1: title = "PLAYER 1 (파랑) 최후 승리!"; break;
                    case 2: title = "PLAYER 2 (빨강) 최후 승리!"; break;
                    case 3: title = "PLAYER 3 (시안) 최후 승리!"; break;
                    case 4: title = "PLAYER 4 (주황) 최후 승리!"; break;
                    default: title = "무승부!"; break;
                }
                _lblBanner.Text = $"{title}   |   최종 틱: {CurrentTick}   |   Desync: {DesyncCount}   |   [리플레이] 검증 가능";
                _lblBanner.ForeColor = Color.Gold;
                _lblBanner.Visible = true;
            }
            else
            {
                _lblBanner.Visible = false;
            }

            if (_opt.IsNetworkMode)
            {
                string tag = _netSession.Mode == SessionMode.Replay
                    ? $"[REPLAY {_netSession.CurrentTick}/{_netSession.ReplayFinalTick}]"
                    : $"[FFA·P{_netSession.LocalPlayerId}·T{_netSession.CurrentTick}]";
                string buildTag = _buildPlacementKind.HasValue ? $" ★건설:{_buildPlacementKind.Value}" : "";
                int lp = _netSession.LocalPlayerId;
                int queued = rts.CountQueuedUnits(lp);
                _lblStatus.Text = rts.ActivePlayerCount >= 4
                    ? $"{tag} P1:{rts.CountUnits(1)} P2:{rts.CountUnits(2)} P3:{rts.CountUnits(3)} P4:{rts.CountUnits(4)} | A:{rts.GetResourceA(lp)} B:{rts.GetResourceB(lp)} | 본진:{rts.CountUnitsOfKind(lp, UnitKind.Base)} 일꾼:{rts.CountUnitsOfKind(lp, UnitKind.Worker)} 큐:{queued} 병/사/공:{rts.CountUnitsOfKind(lp, UnitKind.Barracks, true)}/{rts.CountUnitsOfKind(lp, UnitKind.Range, true)}/{rts.CountUnitsOfKind(lp, UnitKind.Factory, true)}{buildTag}"
                    : $"{tag} P1(A:{rts.GetResourceA(1)} B:{rts.GetResourceB(1)}/{rts.CountUnits(1)}기+{rts.CountQueuedUnits(1)}큐) | P2(A:{rts.GetResourceA(2)} B:{rts.GetResourceB(2)}/{rts.CountUnits(2)}기+{rts.CountQueuedUnits(2)}큐){buildTag}";

                if (_netSession.Mode == SessionMode.Replay)
                {
                    bool ok = _netSession.ReplayHashMismatches == 0;
                    _lblSync.ForeColor = ok ? Color.FromArgb(251, 191, 36) : Color.FromArgb(248, 113, 113);
                    _lblSync.Text = $"REPLAY 0x{_netSession.ReplayHash:X8} 일치:{_netSession.ReplayHashMatches}";
                }
                else
                {
                    bool ok = _netSession.DesyncCount == 0 && !_netSession.ServerReportedDesync;
                    _lblSync.ForeColor = ok ? Color.FromArgb(74, 222, 128) : Color.FromArgb(248, 113, 113);
                    string pingText = _netSession.PingMs >= 0 ? $"{_netSession.PingMs}ms" : "-";
                    _lblSync.Text = ok
                        ? $"NET SYNC OK (Desync:0 · {_netSession.VerifiedHashChecks}회) Ping:{pingText} H:0x{_netSession.LocalHash:X8}"
                        : $"DESYNC ({_netSession.DesyncCount})! L:0x{_netSession.LocalHash:X8} R:0x{_netSession.RemoteHash:X8}";
                }
                _btnReplay.Enabled = _netSession.HasRecordedReplay;
                return;
            }

            string modeTag = _localSession.Mode == SessionMode.Replay
                ? $"[REPLAY {_localSession.CurrentTick}/{_localSession.ReplayFinalTick}]"
                : $"[GL3D · Tick {_localSession.CurrentTick}]";
            string atkTag = _attackMoveMode ? " ★어택땅" : (_buildPlacementKind.HasValue ? $" ★건설:{_buildPlacementKind.Value}" : "");
            _lblStatus.Text =
                $"{modeTag}  P1(파랑):A{rts.GetResourceA(1)}/B{rts.GetResourceB(1)}/{rts.CountUnits(1)}기(본{rts.CountUnitsOfKind(1, UnitKind.Base)})  |  P2(빨강):A{rts.GetResourceA(2)}/B{rts.GetResourceB(2)}/{rts.CountUnits(2)}기(본{rts.CountUnitsOfKind(2, UnitKind.Base)}){atkTag}";

            if (_localSession.Mode == SessionMode.Replay)
            {
                bool ok = _localSession.ReplayHashMismatches == 0;
                _lblSync.ForeColor = ok ? Color.FromArgb(251, 191, 36) : Color.FromArgb(248, 113, 113);
                _lblSync.Text = $"REPLAY 0x{_localSession.ReplayHash:X8} | 일치:{_localSession.ReplayHashMatches} 불일치:{_localSession.ReplayHashMismatches}";
            }
            else
            {
                bool ok = _localSession.DesyncCount == 0;
                _lblSync.ForeColor = ok ? Color.FromArgb(74, 222, 128) : Color.FromArgb(248, 113, 113);
                _lblSync.Text = ok
                    ? $"SYNC OK (Desync:0 · {_localSession.VerifiedTicks}t) P1:0x{_localSession.P1Hash:X8} == P2:0x{_localSession.P2Hash:X8}"
                    : $"DESYNC ({_localSession.DesyncCount})! P1:0x{_localSession.P1Hash:X8} != P2:0x{_localSession.P2Hash:X8}";
            }
            _btnReplay.Enabled = _localSession.HasRecordedReplay;
        }

        private void AddPulse(int wx, int wy, float r, float g, float b)
            => _pulses.Add(new GlClickPulse { Xmm = wx, Ymm = wy, R = r, G = g, B = b, Age = 0f });

        private static float Lerp(int a, int b, float t) => a + (b - a) * t;

        private static Rectangle NormalizeRect(Point a, Point b)
        {
            int x = Math.Min(a.X, b.X);
            int y = Math.Min(a.Y, b.Y);
            return new Rectangle(x, y, Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y));
        }

        private static int[] ToArray(HashSet<int> set)
        {
            var arr = new int[set.Count];
            set.CopyTo(arr);
            return arr;
        }

        #endregion
    }
}
