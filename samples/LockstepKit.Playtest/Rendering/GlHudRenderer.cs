using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;

namespace LockstepKit.Playtest.Rendering
{
    public enum AppScreen : byte
    {
        Title = 0,
        CampaignCutscene = 1,
        MultiMenu = 2,
        MatchLobby = 3,
        InGame = 4,
        CampaignSelect = 5,
    }

    public enum HudControlPreset : byte
    {
        CommandFirst = 0, // Q W E R F D + B/T/V
        WasdCamera = 1,   // WASD 카메라, R T Y U G H + B/I/V
    }

    public enum HudPopRow : byte
    {
        None = 0,
        Build = 1,
        Research = 2,
        BuildingInspector = 3,
    }

    public enum HudTargetMode : byte
    {
        None = 0,
        Move = 1,
        Attack = 2,    // 땅=공격이동, 적=집중공격 통합!
        Rally = 3,
        Build = 4,
        Demolish = 5,
    }

    public enum HudActionKind : byte
    {
        None = 0,
        BlockOnly = 1,
        Minimap = 2,
        TrianglePad = 3,        // 드래그/클릭으로 목표 조합 비율 변경
        TrianglePreset = 4,     // Param: 0=보병, 1=원거, 2=전차, 3=균형
        SelectBucket = 5,       // Param: 0=전체, 1=보병, 2=원거, 3=전차
        CombatCmd = 6,          // Param: 0=이동, 1=공격, 2=산개, 3=사수, 4=후퇴, 5=회복
        TogglePopRow = 7,       // Param: 1=Build, 2=Research
        StartBuildKind = 8,     // Param: (int)UnitKind, -1=Demolish
        QueueResearch = 9,      // Param: (int)ResearchKind
        CancelPlannedBuild = 10,// Param: index (255=all)
        CancelResearchQueue = 11,
        EnterRallyMode = 12,
        InspectBuilding = 13,   // Param: buildingId
        BuildingAction = 14,    // Param: 0=수리, 1=협동건설, 2=즉시1기, 3=취소/철거
        ClosePopRow = 15,
        ToggleSessionPopup = 16,
        SetPreset = 17,         // Param: 0=CommandFirst, 1=WasdCamera
        ToggleSpeed = 18,
        TogglePause = 19,
        StartReplay = 20,
        ToggleFlowField = 21,
        ToggleView = 22,
        ToggleP1Ai = 23,
        ToggleP2Ai = 24,
        StartAiVsAi = 25,
        StartNewMatch = 26,
        ToggleNetAi = 27,
        SetPlayerRace = 28,     // Param: 0=Terran, 1=Protoss, 2=Zerg
        SetPlayerCount = 29,    // Param: 2, 4, 8
        ToggleBgm = 30,
        ToggleSfx = 31,
        ToggleFogOfWar = 32,
        ToggleMiniatureShader = 33,
        GoToScreen = 40,        // Param: (int)AppScreen
        StartCampaign = 41,
        SkipCutscene = 42,
        LobbyCycleMap = 43,
        LobbyCyclePlayers = 44,
        LobbyToggleTeamPreset = 45,
        LobbyCycleSlotRace = 46, // Param: playerId (1..8)
        LobbyCycleSlotTeam = 47, // Param: playerId (1..8)
        LobbyToggleSpeed = 48,
        LobbyToggleFog = 49,
        LobbyStartMatch = 50,
        ExitApp = 51,
    }

    public struct HudHitRegion
    {
        public RectangleF Bounds;
        public HudActionKind Action;
        public int Param;
    }

    public sealed class GlHudState
    {
        public HudControlPreset Preset = HudControlPreset.CommandFirst;
        public HudPopRow PopRow = HudPopRow.None;
        public HudTargetMode TargetMode = HudTargetMode.None;
        public UnitKind? BuildPlacementKind;
        public int SelectedBuildingId = -1;
        public int HoveredUnitId = -1;
        public int ActiveRadialVertexSlot = -1; // 드래그 중인 방사형 꼭짓점 (0=보병, 1=원거, 2=전차, -1=없음)
        public bool SessionPopupOpen;
        public Point MousePos;

        // 세션 상태
        public int ControlledPlayerId = 1;
        public int CurrentTick;
        public int SpeedMultiplier = 1;
        public bool IsPaused;
        public bool ShowFlowField;
        public bool FogOfWarEnabled = true;
        public bool MiniatureShaderEnabled = true;
        public bool BgmEnabled = true;
        public bool SfxEnabled = true;
        public bool IsNetworkMode;
        public bool IsReplay;
        public int ReplayFinalTick;
        public bool HasRecordedReplay;
        public int DesyncCount;
        public string SyncText = "SYNC OK";
        public bool SyncOk = true;
        public int PingMs = -1;
        public string BannerText;
        public bool P1AiEnabled;
        public bool P2AiEnabled;
        public bool NetAiEnabled;
        public int ViewedPlayerId = 1;
        public RaceKind SelectedRace = RaceKind.Terran;
        public int ConfiguredPlayerCount = 8;
        public string ToastText;
        public float ToastTimer;

        // 프론트엔드 (타이틀 · 캠페인 컷신 · 멀티 메뉴 · 매칭 로비) 상태
        public AppScreen Screen = AppScreen.Title;
        public float CutsceneLetterbox01;
        public float TitleAnimTime;
        public MapKind LobbyMap = MapKind.Hunters8P;
        public int LobbyPlayerCount = 8;
        public int LobbySpeed = 1;
        public bool LobbyFog = true;
        public readonly RaceKind[] LobbyRaces =
        {
            RaceKind.Terran,
            RaceKind.Terran, RaceKind.Protoss, RaceKind.Zerg, RaceKind.Terran,
            RaceKind.Protoss, RaceKind.Zerg, RaceKind.Terran, RaceKind.Protoss,
        };
        public readonly int[] LobbyTeams = new int[PlaytestRtsSystem.MaxPlayers + 1];
        public TerrainMap LobbyPreviewTerrain;

        // 캠페인 · 트리거 이벤트 HUD 상태
        public bool CampaignActive;
        public int CampaignMissionIndex;
        public int CampaignClearedMask;
        public string CampaignMissionTitle;
        public bool CampaignControlLocked;
        public int CampaignResult; // 0=진행중, 1=승리, 2=패배
        public IReadOnlyList<Campaign.MissionObjective> CampaignObjectives;

        public string CombatKey(int idx)
        {
            if (Preset == HudControlPreset.WasdCamera)
            {
                string[] k = { "R", "T", "Y", "U", "G", "H" };
                return idx >= 0 && idx < k.Length ? k[idx] : "";
            }
            string[] c = { "Q", "W", "E", "R", "F", "D" };
            return idx >= 0 && idx < c.Length ? c[idx] : "";
        }

        public string PopKey(int idx)
        {
            if (Preset == HudControlPreset.WasdCamera)
            {
                string[] k = { "R", "T", "Y", "U", "G", "H" };
                return idx >= 0 && idx < k.Length ? k[idx] : "";
            }
            string[] c = { "Q", "W", "E", "R", "A", "S" };
            return idx >= 0 && idx < c.Length ? c[idx] : "";
        }

        public string ResearchToggleKey => Preset == HudControlPreset.WasdCamera ? "I" : "T";
    }

    /// <summary>
    /// v4.0 최종 미니멀 OpenGL 2D HUD 렌더러:
    /// - 상단 초슬림 텔레메트리 필 + 우상단 [F12] 세션·프리셋 팝업
    /// - 우측 정삼각형 무게중심(Barycentric) 조합 도형 패드 (생산·채집·일꾼·비축 버튼 0개!)
    /// - 좌하단 미니맵 + 1줄 4버튼 (전체/보병/원거리/전차)
    /// - 하단 중앙 영구 고정 1줄 전투 바 (6전투 + [B] 건설) + 필요 시에만 위로 1줄 열리는 건설/연구/건물 바
    /// </summary>
    /// <summary>HUD 안에 실시간 렌더되는 3D 미니 모델 아이콘 종류 (이미지 0바이트!)</summary>
    internal enum Hud3DIconKind : byte { Mineral = 0, Gas = 1, Unit = 2 }

    /// <summary>2D HUD가 예약하고 OpenGlViewport가 소형 3D 뷰포트로 그려주는 아이콘 슬롯.</summary>
    internal struct Hud3DIconSlot
    {
        public Hud3DIconKind Kind;
        public UnitKind UnitKind;
        public int OwnerId;
        public float CenterX, CenterY, SizePx;
        public bool Highlighted;
        public bool Ghost;
        public bool UnderConstruction;
        public float Build01;
        public int Layer;
        public bool Turntable;
        public int SourceUnitId;
    }

    internal sealed partial class GlHudRenderer : IDisposable
    {
        private struct HudIconLabel
        {
            public string Text;
            public float X, Y;
            public float R, G, B;
        }

        private struct RadialVertexSlot
        {
            public UnitKind Kind;
            public int SlotIndex;     // 0=보병, 1=원거, 2=전차
            public string ShortName;
            public float R, G, B;
            public float DirX, DirY;
            public float Value01;     // 0=중앙, 1=최대 외곽
            public int EffectivePct;  // 유효 비중 (%)
            public PointF HandlePos;
            public PointF RimPos;
        }

        private readonly GlTextCache _text = new GlTextCache();
        private readonly List<HudHitRegion> _hits = new List<HudHitRegion>(64);
        private RectangleF _minimapRect;
        private RectangleF _triBoxRect;
        private PointF _radialCenter;
        private float _radialRadius;
        private readonly List<RadialVertexSlot> _radialSlots = new List<RadialVertexSlot>(StarCraftSpecs.MaxMixSlots);
        private readonly int[] _effMixBuf = new int[StarCraftSpecs.MaxMixSlots];
        private uint _minimapTerrainTex;
        private int _cachedMiniTerrainRev = -1;
        private uint _minimapFogTex;
        private int _cachedMiniFogRev = -1;
        private int _cachedMiniFogPlayer = -1;
        private readonly byte[] _minimapFogRgba = new byte[FogOfWarMap.Width * FogOfWarMap.Height * 4];
        private readonly uint[] _texTmp = new uint[1];

        // ── 3D HUD 아이콘 (자원 · 병력 조합 유닛) ──
        private readonly List<Hud3DIconSlot> _iconSlots3D = new List<Hud3DIconSlot>(16);
        private readonly List<HudIconLabel> _iconLabels = new List<HudIconLabel>(16);
        private bool _hoverPillValid;
        private string _hoverPillText;
        private float _hoverPillX, _hoverPillY, _hoverPillR, _hoverPillG, _hoverPillB;
        private bool _hoverPillBelow;
        public IReadOnlyList<Hud3DIconSlot> IconSlots3D => _iconSlots3D;

        public bool HitTest(Point pt, out HudHitRegion region)
        {
            for (int i = _hits.Count - 1; i >= 0; i--)
            {
                if (_hits[i].Bounds.Contains(pt.X, pt.Y))
                {
                    region = _hits[i];
                    return true;
                }
            }
            region = default;
            return false;
        }

        public bool MinimapScreenToWorldMm(Point pt, out int wxMm, out int wyMm)
        {
            wxMm = 0; wyMm = 0;
            if (_minimapRect.Width <= 1f || _minimapRect.Height <= 1f) return false;
            float nx = Clamp((pt.X - _minimapRect.X) / _minimapRect.Width, 0f, 1f);
            float ny = Clamp((pt.Y - _minimapRect.Y) / _minimapRect.Height, 0f, 1f);
            wxMm = (int)(nx * PlaytestRtsSystem.MapWidthMm);
            wyMm = (int)(ny * PlaytestRtsSystem.MapHeightMm);
            return true;
        }

        /// <summary>
        /// 방사형 조합 도형 패드 클릭 시 가장 가까운 꼭짓점(또는 축)을 선택하고,
        /// 중심(0)↔외곽(100) 신장도 값을 반환합니다. (생산 건물 2개 이상: 선/삼각형에서 활성)
        /// </summary>
        public bool TryPickRadialVertex(Point pt, out int slotIndex, out int value0To100)
        {
            slotIndex = -1;
            value0To100 = 0;
            if (_radialSlots.Count < 2 || _radialRadius <= 1f) return false;

            // 1) 꼭짓점 핸들 직접 클릭 우선 (반경 20px 이내 최인접)
            int bestIdx = -1;
            float bestD2 = 20f * 20f;
            for (int i = 0; i < _radialSlots.Count; i++)
            {
                float dx = pt.X - _radialSlots[i].HandlePos.X;
                float dy = pt.Y - _radialSlots[i].HandlePos.Y;
                float d2 = dx * dx + dy * dy;
                if (d2 <= bestD2) { bestD2 = d2; bestIdx = i; }
            }

            // 2) 핸들 바깥이지만 특정 축(선분) 근처를 클릭한 경우 가장 가까운 축 선택
            if (bestIdx < 0)
            {
                float vx = pt.X - _radialCenter.X;
                float vy = pt.Y - _radialCenter.Y;
                float bestScore = float.NegativeInfinity;
                for (int i = 0; i < _radialSlots.Count; i++)
                {
                    var sl = _radialSlots[i];
                    float proj = vx * sl.DirX + vy * sl.DirY;
                    float perp = Math.Abs(vx * (-sl.DirY) + vy * sl.DirX);
                    // 축 방향 투영이 크고 수직 거리가 짧을수록 높은 점수
                    float score = proj - perp * 1.4f;
                    if (score > bestScore) { bestScore = score; bestIdx = i; }
                }
            }

            if (bestIdx < 0) return false;
            slotIndex = _radialSlots[bestIdx].SlotIndex;
            value0To100 = ProjectPointToRadialValue(pt, _radialSlots[bestIdx]);
            return true;
        }

        /// <summary>드래그 중인 꼭짓점(slotIndex)의 현재 마우스 기준 중심(0)↔외곽(100) 신장도를 계산합니다.</summary>
        public bool TryComputeRadialDragValue(Point pt, int slotIndex, out int value0To100)
        {
            value0To100 = 0;
            if (_radialSlots.Count < 2 || _radialRadius <= 1f) return false;
            for (int i = 0; i < _radialSlots.Count; i++)
            {
                if (_radialSlots[i].SlotIndex == slotIndex)
                {
                    value0To100 = ProjectPointToRadialValue(pt, _radialSlots[i]);
                    return true;
                }
            }
            return false;
        }

        private int ProjectPointToRadialValue(Point pt, RadialVertexSlot slot)
        {
            float proj = (pt.X - _radialCenter.X) * slot.DirX + (pt.Y - _radialCenter.Y) * slot.DirY;
            float norm = Clamp(proj / Math.Max(1f, _radialRadius), 0f, 1f);
            if (norm < 0.08f) return 0;
            if (norm > 0.94f) return 100;
            return ClampInt((int)Math.Round(norm * 100f), 0, 100);
        }

        public void Render(
            int viewW,
            int viewH,
            PlaytestRtsSystem rts,
            HashSet<int> selectedIds,
            GlHudState hud,
            float camX,
            float camZ,
            float camDist)
        {
            _hits.Clear();
            _text.BeginFrame();
            _iconSlots3D.Clear();
            _iconLabels.Clear();
            _hoverPillValid = false;

            if (rts != null && rts.Terrain != null && rts.Terrain.Revision != _cachedMiniTerrainRev)
                RebuildMinimapTerrainTexture(rts.Terrain);

            float s = Clamp(Math.Min(viewW / 1440f, viewH / 860f), 0.78f, 1.12f);
            float pad = (float)Math.Round(12f * s);

            if (hud.Screen != AppScreen.InGame)
            {
                RenderFrontendScreen(viewW, viewH, hud, s);
                return;
            }

            // 캠페인 트리거 컷신 진행 중(조작 잠금): 인게임 HUD를 숨기고 시네마틱 레터박스만 출력
            if (hud.CampaignActive && hud.CampaignControlLocked)
            {
                RenderCutsceneOverlay(viewW, viewH, hud, s);
                return;
            }

            // ① 상단 초슬림 텔레메트리 필 + 우상단 [F12] 메뉴
            DrawTopTelemetryAndMenu(viewW, rts, hud, s, pad);

            if (!string.IsNullOrEmpty(hud.BannerText))
                DrawBanner(viewW, hud.BannerText, s, pad);
            if (!string.IsNullOrEmpty(hud.ToastText) && hud.ToastTimer > 0f)
                DrawToast(pad, pad + 42f * s, hud.ToastText, s);
            if (hud.CampaignActive && hud.CampaignObjectives != null && hud.CampaignObjectives.Count > 0)
                DrawCampaignObjectivesPanel(pad, pad + (hud.ToastTimer > 0f ? 82f : 44f) * s, hud, s);

            if (rts != null)
            {
                // ② 좌하단 미니맵 + 1줄 4버튼
                DrawLeftMinimapHub(viewH, rts, selectedIds, hud, camX, camZ, camDist, s, pad);

                // ③ 하단 중앙 1줄 고정 전투 바 + (필요 시에만) 1줄 팝오버
                DrawBottomCombatBar(viewW, viewH, rts, hud, s, pad);

                // ④ 우측 정삼각형 조합 도형 패드 + 자동 현황
                DrawRightTrianglePanel(viewW, rts, hud, s, pad);
            }
        }

        /// <summary>
        /// 3D HUD 아이콘이 그려진 "뒤"에 올라가는 최상단 2D 레이어:
        /// 아이콘 % 배지 · 꼭짓점 호버 이름표 · F12 팝업 · 커서 배지 · 유닛 툴팁 (3D 아이콘이 절대 덮지 않음!)
        /// </summary>
        public void RenderOverlay(int viewW, int viewH, PlaytestRtsSystem rts, GlHudState hud)
        {
            float s = Clamp(Math.Min(viewW / 1440f, viewH / 860f), 0.78f, 1.12f);

            if (hud.Screen != AppScreen.InGame) return;

            // 3D 아이콘 하단 % 배지
            int fPct = Math.Max(8, (int)Math.Round(9f * s));
            for (int i = 0; i < _iconLabels.Count; i++)
            {
                var lb = _iconLabels[i];
                var sz = _text.Measure(lb.Text, fPct, bold: true, mono: true);
                float pw = sz.Width + 6f * s, ph = fPct + 4f * s;
                FillRect(lb.X - pw * 0.5f, lb.Y - ph * 0.5f, pw, ph, 0.02f, 0.04f, 0.08f, 0.78f);
                _text.DrawCentered(lb.Text, lb.X, lb.Y, fPct, lb.R, lb.G, lb.B, 1f, bold: true, mono: true);
            }

            // 호버/드래그 중인 꼭짓점: 유닛 풀네임 + % 이름표
            if (_hoverPillValid && !hud.SessionPopupOpen)
            {
                int fPill = Math.Max(10, (int)Math.Round(11f * s));
                var tsz = _text.Measure(_hoverPillText, fPill, bold: true);
                float pw = tsz.Width + 14f * s, ph = fPill + 9f * s;
                float px = Clamp(_hoverPillX - pw * 0.5f, 4f, viewW - pw - 4f);
                float py = _hoverPillBelow ? _hoverPillY : _hoverPillY - ph;
                FillRect(px, py, pw, ph, 0.03f, 0.05f, 0.10f, 0.94f);
                DrawRectOutline(px, py, pw, ph, _hoverPillR, _hoverPillG, _hoverPillB, 0.95f, 1.4f);
                _text.DrawCentered(_hoverPillText, px + pw * 0.5f, py + ph * 0.5f, fPill, 0.96f, 0.98f, 1f, 1f, bold: true);
            }

            // ⑥ 세션·프리셋 팝업 (F12)
            if (hud.SessionPopupOpen)
                DrawSessionPopup(viewW, viewH, hud, s);
            else if (hud.CampaignActive && hud.CampaignResult != 0)
                DrawCampaignResultModal(viewW, viewH, hud, s);

            // 커서 추종 타겟 모드 배지
            if (!hud.SessionPopupOpen && hud.TargetMode != HudTargetMode.None)
                DrawCursorModeBadge(viewW, viewH, hud, s);

            // 마우스 오버 유닛/건물 상세 정보 툴팁 카드
            if (!hud.SessionPopupOpen && rts != null && hud.HoveredUnitId > 0)
                DrawUnitHoverTooltip(viewW, viewH, rts, hud, s);
        }

        private void QueueResourceIcon(Hud3DIconKind kind, float cx, float cy, float sz)
        {
            _iconSlots3D.Add(new Hud3DIconSlot { Kind = kind, CenterX = cx, CenterY = cy, SizePx = sz });
        }

        /// <summary>방사형 패드 꼭짓점 바깥에 3D 미니 유닛 배지 + % 배지 + (호버 시) 이름표 예약.</summary>
        private void QueueRadialUnitIcon(RadialVertexSlot sl, float ix, float iy, float sz, GlHudState hud, int me, float s, RectangleF box)
        {
            float dx = hud.MousePos.X - ix, dy = hud.MousePos.Y - iy;
            float hx = hud.MousePos.X - sl.HandlePos.X, hy = hud.MousePos.Y - sl.HandlePos.Y;
            float br = sz * 0.5f;
            bool hoverIcon = dx * dx + dy * dy <= (br * 1.1f) * (br * 1.1f);
            bool hoverHandle = hx * hx + hy * hy <= (15f * s) * (15f * s);
            bool active = hud.ActiveRadialVertexSlot == sl.SlotIndex;
            bool hi = !hud.SessionPopupOpen && (hoverIcon || hoverHandle || active);

            // 유리 배지 받침 (3D 미니 모델이 패널 위에서 또렷하게 떠 보이도록)
            DrawDisc2D(ix, iy, br, 0.02f, 0.04f, 0.08f, 0.90f);
            DrawDisc2D(ix, iy, br, sl.R, sl.G, sl.B, hi ? 0.30f : 0.13f);
            DrawCircleOutline2D(ix, iy, br, sl.R, sl.G, sl.B, hi ? 1f : 0.62f, hi ? 2.0f : 1.3f);

            _iconSlots3D.Add(new Hud3DIconSlot
            {
                Kind = Hud3DIconKind.Unit,
                UnitKind = sl.Kind,
                OwnerId = me,
                CenterX = ix,
                CenterY = iy,
                SizePx = sz,
                Highlighted = hi,
            });

            _iconLabels.Add(new HudIconLabel
            {
                Text = $"{sl.EffectivePct}%",
                X = ix,
                Y = iy + br - 1f * s,
                R = Math.Min(1f, sl.R + 0.30f),
                G = Math.Min(1f, sl.G + 0.24f),
                B = Math.Min(1f, sl.B + 0.18f),
            });

            // 이름표: 드래그 중인 꼭짓점 > 호버 꼭짓점 우선
            if (hi && (!_hoverPillValid || active))
            {
                float bigHalf = br * 1.35f;
                _hoverPillValid = true;
                _hoverPillText = $"{GetUnitKoreanName(sl.Kind)} {sl.EffectivePct}%";
                _hoverPillX = ix;
                _hoverPillBelow = iy - bigHalf - 26f * s < box.Y;
                _hoverPillY = _hoverPillBelow ? iy + bigHalf + 8f * s : iy - bigHalf - 3f * s;
                _hoverPillR = sl.R; _hoverPillG = sl.G; _hoverPillB = sl.B;
            }
        }

        #region ① 상단 텔레메트리 필 & F12 메뉴

        private void DrawTopTelemetryAndMenu(int viewW, PlaytestRtsSystem rts, GlHudState hud, float s, float pad)
        {
            int me = hud.ControlledPlayerId;
            int resA = rts != null ? rts.GetResourceA(me) : 0;
            int resB = rts != null ? rts.GetResourceB(me) : 0;
            int totalUnits = rts != null ? rts.CountUnits(me) : 0;
            int workers = rts != null ? rts.CountUnitsOfKind(me, UnitKind.Worker) : 0;
            int combat = Math.Max(0, totalUnits - workers);
            string raceTag = rts != null ? StarCraftSpecs.GetRaceKoreanName(rts.GetPlayerRace(me)) : "";
            int secTotal = hud.CurrentTick / 20;
            string timeText = $"{secTotal / 60:00}:{secTotal % 60:00}";

            float pillW = Math.Min(viewW - 260f * s, 540f * s);
            float pillH = 34f * s;
            var pillRect = new RectangleF((viewW - pillW) * 0.5f, pad, pillW, pillH);
            DrawGlassPanel(pillRect, 0.05f, 0.08f, 0.13f, 0.82f, 0.55f, 0.65f, 0.78f, 0.28f);
            AddHit(pillRect, HudActionKind.BlockOnly, 0);

            int fMain = Math.Max(11, (int)Math.Round(13f * s));
            int fSub = Math.Max(10, (int)Math.Round(11f * s));
            float cy = pillRect.Y + pillH * 0.5f;

            // 자원: 텍스트 "M/G" 대신 실시간 3D 미네랄 수정 · 베스핀 가스 코어 미니 모델 (아이콘 이미지 0장!)
            float iconSz = 30f * s;
            float x = pillRect.X + 8f * s;
            QueueResourceIcon(Hud3DIconKind.Mineral, x + iconSz * 0.5f, cy, iconSz);
            _text.Draw($"{resA}", x + iconSz + 3f * s, cy - fMain * 0.55f, fMain, 0.72f, 0.95f, 1.0f, 1f, bold: true, mono: true);

            x = pillRect.X + pillW * 0.20f;
            QueueResourceIcon(Hud3DIconKind.Gas, x + iconSz * 0.5f, cy, iconSz);
            _text.Draw($"{resB}", x + iconSz + 3f * s, cy - fMain * 0.55f, fMain, 0.66f, 0.98f, 0.78f, 1f, bold: true, mono: true);

            _text.Draw($"{raceTag} · 병력 {combat} · 일꾼 {workers} · {totalUnits}/{PlaytestRtsSystem.MaxUnitsPerPlayer}", pillRect.X + pillW * 0.40f, cy - fSub * 0.55f, fSub, 0.88f, 0.92f, 0.97f, 1f);
            _text.DrawRight($"{(hud.IsReplay ? "RP " : "")}{timeText}", pillRect.Right - 14f * s, cy - fMain * 0.55f, fMain, 0.85f, 0.90f, 0.96f, 0.95f, bold: true, mono: true);

            // 우상단 [F12] 메뉴 버튼 (글리프 + 동기화 점)
            float menuW = 76f * s, menuH = 34f * s;
            var menuRect = new RectangleF(viewW - pad - menuW, pad, menuW, menuH);
            DrawGlyphButton(menuRect, "F12", HudGlyph.Menu, "메뉴 · 설정 (F12)", hud.SessionPopupOpen, false, !hud.SyncOk, hud, s);
            FillRect(menuRect.Right - 9f * s, menuRect.Y + 4f * s, 6f * s, 6f * s, hud.SyncOk ? 0.28f : 0.96f, hud.SyncOk ? 0.88f : 0.30f, hud.SyncOk ? 0.50f : 0.30f, 1f);
            AddHit(menuRect, HudActionKind.ToggleSessionPopup, 0);

            if (hud.IsPaused || hud.SpeedMultiplier > 1 || hud.ShowFlowField || hud.IsReplay)
            {
                string tag = $"{(hud.IsReplay ? "REPLAY " : "")}{(hud.IsPaused ? "일시정지 " : "")}{(hud.SpeedMultiplier > 1 ? hud.SpeedMultiplier + "x " : "")}{(hud.ShowFlowField ? "FF" : "")}".Trim();
                float bw = Math.Max(52f * s, _text.Measure(tag, fSub, bold: true, mono: true).Width + 16f * s);
                var bRect = new RectangleF(menuRect.X - bw - 8f * s, pad, bw, menuH);
                DrawGlassPanel(bRect, 0.24f, 0.16f, 0.05f, 0.86f, 0.98f, 0.74f, 0.18f, 0.75f);
                _text.DrawCentered(tag, bRect.X + bRect.Width * 0.5f, bRect.Y + bRect.Height * 0.5f, fSub, 1f, 0.88f, 0.45f, 1f, bold: true, mono: true);
                AddHit(bRect, HudActionKind.ToggleSessionPopup, 0);
            }
        }

        private void DrawBanner(int viewW, string text, float s, float pad)
        {
            int f = Math.Max(12, (int)Math.Round(14f * s));
            float bw = Math.Min(viewW - 40f, Math.Max(320f * s, _text.Measure(text, f, bold: true).Width + 36f * s));
            var r = new RectangleF((viewW - bw) * 0.5f, pad + 42f * s, bw, 34f * s);
            DrawGlassPanel(r, 0.12f, 0.16f, 0.25f, 0.90f, 0.98f, 0.80f, 0.22f, 0.85f);
            _text.DrawCentered(text, r.X + r.Width * 0.5f, r.Y + r.Height * 0.5f, f, 1.0f, 0.88f, 0.32f, 1f, bold: true);
        }

        private void DrawToast(float x, float y, string text, float s)
        {
            int f = Math.Max(11, (int)Math.Round(12f * s));
            float tw = Math.Max(150f * s, _text.Measure(text, f, bold: true).Width + 22f * s);
            var r = new RectangleF(x, y, tw, 26f * s);
            DrawGlassPanel(r, 0.08f, 0.13f, 0.21f, 0.86f, 0.30f, 0.74f, 0.96f, 0.65f);
            _text.Draw(text, r.X + 10f * s, r.Y + (r.Height - f) * 0.5f - 1f, f, 0.86f, 0.95f, 1f, 1f, bold: true);
        }

        #endregion

        #region ② 좌하단 미니맵 + 1줄 4버튼

        private void DrawLeftMinimapHub(int viewH, PlaytestRtsSystem rts, HashSet<int> selectedIds, GlHudState hud, float camX, float camZ, float camDist, float s, float pad)
        {
            float hubW = (float)Math.Round(244f * s);
            float mapH = (float)Math.Round(144f * s);
            float rowH = (float)Math.Round(38f * s);
            float gap = (float)Math.Round(5f * s);
            float ip = (float)Math.Round(7f * s);
            float hubH = ip * 2 + mapH + gap + rowH;

            var hubR = new RectangleF(pad, viewH - pad - hubH, hubW, hubH);
            DrawGlassPanel(hubR, 0.05f, 0.08f, 0.13f, 0.82f, 0.55f, 0.65f, 0.78f, 0.28f);
            AddHit(hubR, HudActionKind.BlockOnly, 0);

            _minimapRect = new RectangleF(hubR.X + ip, hubR.Y + ip, hubW - ip * 2, mapH);
            DrawMinimap(_minimapRect, rts, selectedIds, hud.ControlledPlayerId, hud.FogOfWarEnabled, camX, camZ, camDist);
            AddHit(_minimapRect, HudActionKind.Minimap, 0);

            int me = hud.ControlledPlayerId;
            int cFront = 0, cRange = 0, cAir = 0;
            for (int i = 0; i < rts.Units.Count; i++)
            {
                var u = rts.Units[i];
                if (u.OwnerId != me || u.Hp <= 0 || !PlaytestRtsSystem.IsCombatUnit(u.Kind)) continue;
                var role = StarCraftSpecs.GetSpec(u.Kind).Role;
                if (role == RoleBucket.Frontline) cFront++;
                else if (role == RoleBucket.Ranged) cRange++;
                else cAir++;
            }
            string[] keys = { "`", "1", "2", "3" };
            string[] names = { $"전체 {cFront + cRange + cAir}", $"전열 {cFront}", $"화력 {cRange}", $"공중 {cAir}" };

            float bw = (hubW - ip * 2 - gap * 3) / 4f;
            float by = _minimapRect.Bottom + gap;
            for (int i = 0; i < 4; i++)
            {
                var r = new RectangleF(hubR.X + ip + i * (bw + gap), by, bw, rowH);
                DrawCompactSlot(r, keys[i], names[i], false, r.Contains(hud.MousePos.X, hud.MousePos.Y), s);
                AddHit(r, HudActionKind.SelectBucket, i);
            }
        }

        private void DrawMinimap(RectangleF rect, PlaytestRtsSystem rts, HashSet<int> selectedIds, int myPlayerId, bool fogActive, float camX, float camZ, float camDist)
        {
            FillRect(rect.X, rect.Y, rect.Width, rect.Height, 0.03f, 0.06f, 0.10f, 0.96f);
            if (_minimapTerrainTex != 0)
            {
                GlNative.glEnable(GlNative.GL_TEXTURE_2D);
                GlNative.glTexEnvi(GlNative.GL_TEXTURE_ENV, GlNative.GL_TEXTURE_ENV_MODE, GlNative.GL_MODULATE);
                GlNative.glBindTexture(GlNative.GL_TEXTURE_2D, _minimapTerrainTex);
                GlNative.glColor4f(1f, 1f, 1f, 0.92f);
                GlNative.glBegin(GlNative.GL_QUADS);
                GlNative.glTexCoord2f(0f, 0f); GlNative.glVertex2f(rect.X, rect.Y);
                GlNative.glTexCoord2f(1f, 0f); GlNative.glVertex2f(rect.Right, rect.Y);
                GlNative.glTexCoord2f(1f, 1f); GlNative.glVertex2f(rect.Right, rect.Bottom);
                GlNative.glTexCoord2f(0f, 1f); GlNative.glVertex2f(rect.X, rect.Bottom);
                GlNative.glEnd();
                GlNative.glBindTexture(GlNative.GL_TEXTURE_2D, 0);
                GlNative.glDisable(GlNative.GL_TEXTURE_2D);
            }

            float invW = 1f / PlaytestRtsSystem.MapWidthMm;
            float invH = 1f / PlaytestRtsSystem.MapHeightMm;

            for (int i = 0; i < rts.ResourceNodes.Count; i++)
            {
                var n = rts.ResourceNodes[i];
                if (n.Remaining <= 0) continue;
                if (fogActive && !rts.FogOfWar.IsExploredAtMm(myPlayerId, n.Xmm, n.Ymm)) continue;
                float mx = rect.X + n.Xmm * invW * rect.Width;
                float my = rect.Y + n.Ymm * invH * rect.Height;
                if (n.Type == ResourceType.TypeB) FillRect(mx - 1.5f, my - 1.5f, 3f, 3f, 0.22f, 0.92f, 0.56f, 0.95f);
                else FillRect(mx - 1.5f, my - 1.5f, 3f, 3f, 0.20f, 0.85f, 0.98f, 0.95f);
            }

            // 미니맵 128x128 전장의 안개 오버레이 (선형 보간 텍스처)
            if (fogActive)
            {
                UpdateMinimapFogTexture(rts.FogOfWar, myPlayerId);
                if (_minimapFogTex != 0)
                {
                    GlNative.glEnable(GlNative.GL_TEXTURE_2D);
                    GlNative.glTexEnvi(GlNative.GL_TEXTURE_ENV, GlNative.GL_TEXTURE_ENV_MODE, GlNative.GL_MODULATE);
                    GlNative.glBindTexture(GlNative.GL_TEXTURE_2D, _minimapFogTex);
                    GlNative.glColor4f(1f, 1f, 1f, 1f);
                    GlNative.glBegin(GlNative.GL_QUADS);
                    GlNative.glTexCoord2f(0f, 0f); GlNative.glVertex2f(rect.X, rect.Y);
                    GlNative.glTexCoord2f(1f, 0f); GlNative.glVertex2f(rect.Right, rect.Y);
                    GlNative.glTexCoord2f(1f, 1f); GlNative.glVertex2f(rect.Right, rect.Bottom);
                    GlNative.glTexCoord2f(0f, 1f); GlNative.glVertex2f(rect.X, rect.Bottom);
                    GlNative.glEnd();
                    GlNative.glBindTexture(GlNative.GL_TEXTURE_2D, 0);
                    GlNative.glDisable(GlNative.GL_TEXTURE_2D);
                }
            }

            var auto = rts.GetPlayerAuto(myPlayerId);
            if (auto.HasRally)
            {
                float rx = rect.X + auto.RallyXmm * invW * rect.Width;
                float ry = rect.Y + auto.RallyYmm * invH * rect.Height;
                DrawRectOutline(rx - 3.5f, ry - 3.5f, 7f, 7f, 0.25f, 0.82f, 1.0f, 0.95f, 1.5f);
            }
            for (int i = 0; i < auto.PlannedBuilds.Count; i++)
            {
                float px = rect.X + auto.PlannedBuilds[i].Xmm * invW * rect.Width;
                float py = rect.Y + auto.PlannedBuilds[i].Ymm * invH * rect.Height;
                DrawRectOutline(px - 3f, py - 3f, 6f, 6f, 0.35f, 0.90f, 1f, 0.95f, 1.2f);
            }

            for (int i = 0; i < rts.Units.Count; i++)
            {
                var u = rts.Units[i];
                if (u.Hp <= 0) continue;
                if (fogActive && (!rts.FogOfWar.IsUnitVisibleTo(myPlayerId, u) || !rts.IsUnitDetectedBy(u, myPlayerId))) continue;
                float mx = rect.X + u.Xmm * invW * rect.Width;
                float my = rect.Y + u.Ymm * invH * rect.Height;
                float sz = PlaytestRtsSystem.IsBuilding(u.Kind) ? 5f : 3f;
                if (u.OwnerId == myPlayerId)
                {
                    if (selectedIds != null && selectedIds.Contains(u.Id)) FillRect(mx - sz * 0.5f, my - sz * 0.5f, sz, sz, 0.32f, 0.98f, 0.52f, 1f);
                    else if (u.Kind == UnitKind.Worker) FillRect(mx - 1.2f, my - 1.2f, 2.4f, 2.4f, 0.98f, 0.82f, 0.22f, 0.95f);
                    else
                    {
                        OpenGlViewport.GetPlayerRgb(u.OwnerId, out float pr, out float pg, out float pb);
                        FillRect(mx - sz * 0.5f, my - sz * 0.5f, sz, sz, pr, pg, pb, 0.98f);
                    }
                }
                else
                {
                    bool dimmed = fogActive && !rts.FogOfWar.IsVisibleAtMm(myPlayerId, u.Xmm, u.Ymm);
                    OpenGlViewport.GetPlayerRgb(u.OwnerId, out float pr, out float pg, out float pb);
                    FillRect(mx - sz * 0.5f, my - sz * 0.5f, sz, sz, pr * (dimmed ? 0.55f : 1f), pg * (dimmed ? 0.55f : 1f), pb * (dimmed ? 0.55f : 1f), dimmed ? 0.72f : 0.95f);
                }
            }

            float vsX = Clamp(camDist * 0.95f / TerrainMap.Width, 0.08f, 0.96f) * rect.Width;
            float vsY = Clamp(camDist * 0.72f / TerrainMap.Height, 0.08f, 0.96f) * rect.Height;
            float cx = rect.X + (camX / TerrainMap.Width) * rect.Width;
            float cy = rect.Y + (camZ / TerrainMap.Height) * rect.Height;
            DrawRectOutline(Clamp(cx - vsX * 0.5f, rect.X, rect.Right - vsX), Clamp(cy - vsY * 0.5f, rect.Y, rect.Bottom - vsY), vsX, vsY, 1f, 1f, 1f, 0.72f, 1.2f);
            DrawRectOutline(rect.X, rect.Y, rect.Width, rect.Height, 0.45f, 0.56f, 0.68f, 0.55f, 1f);
        }

        private void RebuildMinimapTerrainTexture(TerrainMap terrain)
        {
            _cachedMiniTerrainRev = terrain.Revision;
            if (_minimapTerrainTex != 0) { _texTmp[0] = _minimapTerrainTex; GlNative.glDeleteTextures(1, _texTmp); _minimapTerrainTex = 0; }
            const int mw = 128, mh = 128;
            byte[] rgba = new byte[mw * mh * 4];
            for (int y = 0; y < mh; y++)
            {
                int tz = y * TerrainMap.Height / mh;
                for (int x = 0; x < mw; x++)
                {
                    int tx = x * TerrainMap.Width / mw;
                    var tile = terrain.GetTile(tx, tz);
                    int h = terrain.GetHeight(tx, tz);
                    byte r, g, b;
                    if (tile == TileTerrain.DeepWater) { r = 12; g = 34; b = 62; }
                    else if (tile == TileTerrain.ShallowWater) { r = 22; g = 68; b = 104; }
                    else if (tile == TileTerrain.Obstacle) { r = 34; g = 38; b = 46; }
                    else if (h >= 2) { r = 56; g = 68; b = 82; }
                    else if (tile == TileTerrain.Ramp) { r = 68; g = 74; b = 68; }
                    else { r = 26; g = 42; b = 52; }
                    int off = (y * mw + x) * 4;
                    rgba[off] = b; rgba[off + 1] = g; rgba[off + 2] = r; rgba[off + 3] = 255;
                }
            }
            GCHandle handle = GCHandle.Alloc(rgba, GCHandleType.Pinned);
            try
            {
                GlNative.glGenTextures(1, _texTmp);
                _minimapTerrainTex = _texTmp[0];
                GlNative.glBindTexture(GlNative.GL_TEXTURE_2D, _minimapTerrainTex);
                GlNative.glPixelStorei(GlNative.GL_UNPACK_ALIGNMENT, 1);
                GlNative.glTexParameteri(GlNative.GL_TEXTURE_2D, GlNative.GL_TEXTURE_MIN_FILTER, GlNative.GL_LINEAR);
                GlNative.glTexParameteri(GlNative.GL_TEXTURE_2D, GlNative.GL_TEXTURE_MAG_FILTER, GlNative.GL_LINEAR);
                GlNative.glTexParameteri(GlNative.GL_TEXTURE_2D, GlNative.GL_TEXTURE_WRAP_S, GlNative.GL_CLAMP);
                GlNative.glTexParameteri(GlNative.GL_TEXTURE_2D, GlNative.GL_TEXTURE_WRAP_T, GlNative.GL_CLAMP);
                GlNative.glTexImage2D(GlNative.GL_TEXTURE_2D, 0, (int)GlNative.GL_RGBA, mw, mh, 0, GlNative.GL_BGRA_EXT, GlNative.GL_UNSIGNED_BYTE, handle.AddrOfPinnedObject());
                GlNative.glBindTexture(GlNative.GL_TEXTURE_2D, 0);
            }
            finally { handle.Free(); }
        }

        private void UpdateMinimapFogTexture(FogOfWarMap fog, int viewerId)
        {
            if (fog == null) return;
            if (_minimapFogTex != 0 && _cachedMiniFogRev == fog.Revision && _cachedMiniFogPlayer == viewerId)
                return;

            _cachedMiniFogRev = fog.Revision;
            _cachedMiniFogPlayer = viewerId;
            const int mw = FogOfWarMap.Width, mh = FogOfWarMap.Height;
            for (int y = 0; y < mh; y++)
            {
                for (int x = 0; x < mw; x++)
                {
                    var st = fog.GetCell(viewerId, x, y);
                    byte a = st == FogState.Visible ? (byte)0 : (st == FogState.Explored ? (byte)138 : (byte)238);
                    int off = (y * mw + x) * 4;
                    _minimapFogRgba[off] = 14;     // B
                    _minimapFogRgba[off + 1] = 8;  // G
                    _minimapFogRgba[off + 2] = 5;  // R
                    _minimapFogRgba[off + 3] = a;  // A
                }
            }

            GCHandle handle = GCHandle.Alloc(_minimapFogRgba, GCHandleType.Pinned);
            try
            {
                if (_minimapFogTex == 0)
                {
                    GlNative.glGenTextures(1, _texTmp);
                    _minimapFogTex = _texTmp[0];
                }
                GlNative.glBindTexture(GlNative.GL_TEXTURE_2D, _minimapFogTex);
                GlNative.glPixelStorei(GlNative.GL_UNPACK_ALIGNMENT, 1);
                GlNative.glTexParameteri(GlNative.GL_TEXTURE_2D, GlNative.GL_TEXTURE_MIN_FILTER, GlNative.GL_LINEAR);
                GlNative.glTexParameteri(GlNative.GL_TEXTURE_2D, GlNative.GL_TEXTURE_MAG_FILTER, GlNative.GL_LINEAR);
                GlNative.glTexParameteri(GlNative.GL_TEXTURE_2D, GlNative.GL_TEXTURE_WRAP_S, GlNative.GL_CLAMP);
                GlNative.glTexParameteri(GlNative.GL_TEXTURE_2D, GlNative.GL_TEXTURE_WRAP_T, GlNative.GL_CLAMP);
                GlNative.glTexImage2D(GlNative.GL_TEXTURE_2D, 0, (int)GlNative.GL_RGBA, mw, mh, 0, GlNative.GL_BGRA_EXT, GlNative.GL_UNSIGNED_BYTE, handle.AddrOfPinnedObject());
                GlNative.glBindTexture(GlNative.GL_TEXTURE_2D, 0);
            }
            finally { handle.Free(); }
        }

        #endregion

        #region ③ 하단 중앙 영구 고정 1줄 전투 바 + 1줄 팝오버 (건설/연구/건물)

        private void DrawBottomCombatBar(int viewW, int viewH, PlaytestRtsSystem rts, GlHudState hud, float s, float pad)
        {
            float ip = (float)Math.Round(7f * s);
            float gap = (float)Math.Round(5f * s);
            float btnW = (float)Math.Round(64f * s);
            float bldBtnW = (float)Math.Round(68f * s);
            float btnH = (float)Math.Round(40f * s);
            float sepW = (float)Math.Round(10f * s);

            float barW = ip * 2 + btnW * 6 + gap * 5 + sepW + bldBtnW;
            float barH = ip * 2 + btnH;
            var barR = new RectangleF((viewW - barW) * 0.5f, viewH - pad - barH, barW, barH);

            DrawGlassPanel(barR, 0.05f, 0.08f, 0.13f, 0.85f, 0.26f, 0.72f, 0.96f, 0.52f);
            AddHit(barR, HudActionKind.BlockOnly, 0);

            HudGlyph[] glyphs = { HudGlyph.Move, HudGlyph.Attack, HudGlyph.Spread, HudGlyph.Hold, HudGlyph.Retreat, HudGlyph.Special };
            string[] pills = { "이동 · 위치클릭", "공격 · 땅·적 통합", "산개 · 광역회피", "사수 · 정지·고정", "후퇴 · 본진이탈", "특수 · 기믹·회복" };
            float[] gr = { 0.42f, 1.00f, 0.50f, 0.82f, 0.98f, 0.84f };
            float[] gg = { 0.90f, 0.48f, 0.94f, 0.90f, 0.80f, 0.62f };
            float[] gb = { 1.00f, 0.40f, 0.68f, 1.00f, 0.36f, 1.00f };
            bool[] actives = { hud.TargetMode == HudTargetMode.Move, hud.TargetMode == HudTargetMode.Attack, false, false, false, false };

            float x = barR.X + ip;
            float y = barR.Y + ip;
            for (int i = 0; i < 6; i++)
            {
                var r = new RectangleF(x, y, btnW, btnH);
                DrawGlyphButton(r, hud.CombatKey(i), glyphs[i], pills[i], actives[i], false, false, hud, s, gr[i], gg[i], gb[i]);
                AddHit(r, HudActionKind.CombatCmd, i);
                x += btnW + gap;
            }

            // 구분선 + [B] 건설 버튼 (망치 글리프)
            FillRect(x + 2f, y + 6f * s, 1.5f, btnH - 12f * s, 0.45f, 0.55f, 0.68f, 0.45f);
            x += sepW;
            var bR = new RectangleF(x, y, bldBtnW, btnH);
            DrawGlyphButton(bR, "B", HudGlyph.Hammer, "건설 · 1줄 펼침 (B)", false, false, hud.PopRow == HudPopRow.Build, hud, s, 0.98f, 0.80f, 0.30f);
            AddHit(bR, HudActionKind.TogglePopRow, (int)HudPopRow.Build);

            // 필요할 때만 하단 전투 바 위를 살짝 겹쳐서(오버랩) 띄우는 활성 팝오버 (건설 / 연구 / 건물 인스펙터)
            if (hud.PopRow != HudPopRow.None)
            {
                // 아래 전투 바를 어둡게 눌러 현재 입력 포커스가 위 팝오버에 있음을 명확히 표시
                FillRect(barR.X, barR.Y, barR.Width, barR.Height, 0.02f, 0.04f, 0.08f, 0.58f);
                DrawContextualPopRow(viewW, barR.Y + 20f * s, rts, hud, s);
            }
        }

        private void DrawElevatedPopPanel(RectangleF r, float bgR, float bgG, float bgB, float brR, float brG, float brB, float s)
        {
            float rad = 11f * s;
            // 부드러운 다중 드롭 섀도우 + 입체 하단 립
            FillRoundedRect(r.X - 4f * s, r.Y + 5f * s, r.Width + 8f * s, r.Height + 6f * s, rad + 3f, 0.01f, 0.02f, 0.05f, 0.42f, 0.01f, 0.02f, 0.05f, 0.28f);
            FillRoundedRect(r.X - 1.5f, r.Y, r.Width + 3f, r.Height + 4.5f, rad + 1.5f, 0.14f, 0.17f, 0.24f, 0.96f, 0.04f, 0.06f, 0.10f, 0.98f);

            // 성형 트레이 본체 + 상단 강조 림
            FillRoundedRect(r.X, r.Y, r.Width, r.Height, rad,
                Math.Min(1f, bgR + 0.05f), Math.Min(1f, bgG + 0.05f), Math.Min(1f, bgB + 0.05f), 0.96f,
                bgR * 0.75f, bgG * 0.75f, bgB * 0.80f, 0.98f);
            DrawRoundedOutline(r.X - 0.5f, r.Y - 0.5f, r.Width + 1f, r.Height + 1f, rad,
                brR, brG, brB, 0.96f,
                brR * 0.45f, brG * 0.45f, brB * 0.50f, 0.85f, 2.2f);
            AddHit(r, HudActionKind.BlockOnly, 0);
        }

        private void DrawPopEscButton(RectangleF r, GlHudState hud, float s)
        {
            bool hov = r.Contains(hud.MousePos.X, hud.MousePos.Y);
            DrawButtonBg(r, false, false, hov, hov);
            int f = Math.Max(9, (int)Math.Round(10f * s));
            _text.DrawCentered("ESC", r.X + r.Width * 0.5f, r.Y + r.Height * 0.36f, f, 0.96f, 0.92f, 0.94f, 1f, bold: true, mono: true);
            _text.DrawCentered("닫기", r.X + r.Width * 0.5f, r.Y + r.Height * 0.70f, Math.Max(8, (int)Math.Round(9f * s)), 0.72f, 0.78f, 0.86f, 0.92f);
            AddHit(r, HudActionKind.ClosePopRow, 0);
        }

        private void DrawContextualPopRow(int viewW, float bottomY, PlaytestRtsSystem rts, GlHudState hud, float s)
        {
            float ip = (float)Math.Round(7f * s);
            float gap = (float)Math.Round(5f * s);
            float btnH = (float)Math.Round(42f * s);
            float rowH = ip * 2 + btnH + 2f * s;
            float escW = (float)Math.Round(38f * s);
            int fTitle = Math.Max(10, (int)Math.Round(11.5f * s));
            int fSub = Math.Max(8, (int)Math.Round(9f * s));

            if (hud.PopRow == HudPopRow.Build)
            {
                int me = hud.ControlledPlayerId;
                var race = rts.GetPlayerRace(me);
                UnitKind?[] kinds = { UnitKind.Barracks, UnitKind.Factory, UnitKind.Starport, UnitKind.Turret, UnitKind.Base, null };
                float bw = (float)Math.Round(86f * s);
                float demoW = (float)Math.Round(58f * s);
                float tagW = (float)Math.Round(30f * s);
                float totalW = ip * 2 + tagW + bw * 5 + demoW + escW + gap * 7;
                var r = new RectangleF((viewW - totalW) * 0.5f, bottomY - rowH, totalW, rowH);
                DrawElevatedPopPanel(r, 0.08f, 0.09f, 0.14f, 0.98f, 0.74f, 0.22f, s);

                float btnY = r.Y + ip + 2f * s;
                DrawGlyph(HudGlyph.Hammer, r.X + ip + tagW * 0.5f, btnY + btnH * 0.5f, 20f * s, 0.98f, 0.80f, 0.30f, 1f);

                float cx = r.X + ip + tagW + gap;
                int fCost = Math.Max(8, (int)Math.Round(9.2f * s));
                for (int i = 0; i < 6; i++)
                {
                    float thisW = i == 5 ? demoW : bw;
                    var br = new RectangleF(cx, btnY, thisW, btnH);
                    bool hov = br.Contains(hud.MousePos.X, hud.MousePos.Y);
                    bool act = (i == 5 && hud.TargetMode == HudTargetMode.Demolish) || (kinds[i].HasValue && hud.TargetMode == HudTargetMode.Build && hud.BuildPlacementKind == kinds[i]);
                    if (kinds[i].HasValue)
                    {
                        var bk = kinds[i].Value;
                        bool canAfford = rts.CanAfford(me, bk);
                        PlaytestRtsSystem.GetUnitCost(bk, out int cA, out int cB);
                        DrawButtonBg(br, act, false, false, hov);
                        DrawKeycap(br.X + 4f * s, br.Y + 3f * s, hud.PopKey(i), s * 0.82f);
                        float icSz = 30f * s;
                        QueueUnitIcon(bk, me, br.X + br.Width * 0.5f + 7f * s, br.Y + 15f * s, icSz, ghost: !canAfford, highlighted: hov);
                        DrawCostInline(br.X + 5f * s, br.Bottom - 7.5f * s, cA, cB, fCost, s, afford: canAfford);
                        string bName = StarCraftSpecs.GetBuildingName(bk, race);
                        string costTxt = cB > 0 ? $"{cA}M/{cB}G" : $"{cA}M";
                        RequestHoverPill(br, $"{bName} · {costTxt}{(canAfford ? "" : " (예약)")}", 0.98f, 0.80f, 0.30f, hud);
                    }
                    else
                    {
                        DrawGlyphButton(br, hud.PopKey(i), HudGlyph.Demolish, "철거 · 취소·해체", act, false, true, hud, s, 1f, 0.50f, 0.42f);
                    }
                    AddHit(br, HudActionKind.StartBuildKind, kinds[i].HasValue ? (int)kinds[i].Value : -1);
                    cx += thisW + gap;
                }
                DrawPopEscButton(new RectangleF(cx, btnY, escW, btnH), hud, s);
            }
            else if (hud.PopRow == HudPopRow.Research)
            {
                var auto = rts.GetPlayerAuto(hud.ControlledPlayerId);
                ResearchKind[] rk = { ResearchKind.Weapon, ResearchKind.Armor, ResearchKind.GatherSpeed, ResearchKind.ProductionSpeed };
                HudGlyph[] rGlyphs = { HudGlyph.Sword, HudGlyph.Shield, HudGlyph.Mineral, HudGlyph.Speed };
                string[] names = { "전투 화력", "장갑 강화", "채집 효율", "생산 가속" };
                float bw = (float)Math.Round(96f * s);
                float tagW = (float)Math.Round(30f * s);
                float totalW = ip * 2 + tagW + bw * 4 + escW + gap * 5;
                var r = new RectangleF((viewW - totalW) * 0.5f, bottomY - rowH, totalW, rowH);
                DrawElevatedPopPanel(r, 0.08f, 0.06f, 0.15f, 0.78f, 0.54f, 1.0f, s);

                float btnY = r.Y + ip + 2f * s;
                DrawGlyph(HudGlyph.Flask, r.X + ip + tagW * 0.5f, btnY + btnH * 0.5f, 20f * s, 0.84f, 0.64f, 1f, 1f);

                float cx = r.X + ip + tagW + gap;
                int fCost = Math.Max(8, (int)Math.Round(9.2f * s));
                for (int i = 0; i < 4; i++)
                {
                    int lv = auto.GetResearchLevel(rk[i]);
                    bool running = auto.ActiveResearchKind == (int)rk[i];
                    bool queued = auto.ResearchQueue.Contains((int)rk[i]);
                    var br = new RectangleF(cx, btnY, bw, btnH);
                    bool hov = br.Contains(hud.MousePos.X, hud.MousePos.Y);
                    DrawButtonBg(br, false, queued, running, hov);
                    float kw = DrawKeycap(br.X + 4f * s, br.Y + 4f * s, hud.PopKey(i), s * 0.82f);
                    DrawGlyph(rGlyphs[i], br.X + kw + 17f * s, br.Y + 13f * s, 17f * s, 0.88f, 0.74f, 1f, 1f);
                    _text.Draw($"Lv{lv}", br.X + kw + 28f * s, br.Y + 6f * s, fTitle, 0.94f, 0.90f, 1f, 1f, bold: true, mono: true);
                    if (lv >= 3)
                        _text.Draw("MAX", br.X + 8f * s, br.Bottom - 13f * s, fCost, 0.55f, 0.96f, 0.72f, 1f, bold: true, mono: true);
                    else
                    {
                        PlaytestRtsSystem.GetResearchInfo(rk[i], lv + 1, out int cA, out int cB, out _);
                        DrawCostInline(br.X + 6f * s, br.Bottom - 7.5f * s, cA, cB, fCost, s);
                    }
                    RequestHoverPill(br, $"{names[i]} Lv{lv}{(running ? " (진행중)" : (queued ? " (예약)" : ""))}", 0.84f, 0.64f, 1f, hud);
                    AddHit(br, HudActionKind.QueueResearch, (int)rk[i]);
                    cx += bw + gap;
                }
                DrawPopEscButton(new RectangleF(cx, btnY, escW, btnH), hud, s);
            }
            else if (hud.PopRow == HudPopRow.BuildingInspector)
            {
                var b = rts.FindUnit(hud.SelectedBuildingId);
                if (b == null || b.Hp <= 0) return;

                string bName = StarCraftSpecs.GetBuildingName(b.Kind, rts.GetPlayerRace(b.OwnerId));
                string hpStr = $"{b.Hp}/{b.MaxHp}{(b.IsUnderConstruction ? $" · {(b.BuildTotalTicks > 0 ? b.BuildProgress * 100 / b.BuildTotalTicks : 0)}%" : "")}";
                float infoW = (float)Math.Round(132f * s);
                float bw = (float)Math.Round(66f * s);
                int btnCount = b.IsUnderConstruction ? 2 : 3;
                float totalW = ip * 2 + infoW + bw * btnCount + escW + gap * (btnCount + 1);
                var r = new RectangleF((viewW - totalW) * 0.5f, bottomY - rowH, totalW, rowH);
                DrawElevatedPopPanel(r, 0.10f, 0.06f, 0.13f, 0.96f, 0.46f, 0.74f, s);

                float btnY = r.Y + ip + 2f * s;
                var infoR = new RectangleF(r.X + ip, btnY, infoW, btnH);
                QueueUnitIcon(b.Kind, b.OwnerId, infoR.X + 18f * s, infoR.Y + btnH * 0.5f, 34f * s, sourceUnitId: b.Id);
                _text.Draw(hpStr, infoR.X + 38f * s, btnY + 6f * s, fTitle, 1f, 0.86f, 0.94f, 1f, bold: true, mono: true);
                float barW = infoW - 42f * s;
                FillRect(infoR.X + 38f * s, r.Y + rowH - ip - 8f * s, barW, 5f * s, 0.10f, 0.12f, 0.18f, 0.95f);
                FillRect(infoR.X + 38f * s, r.Y + rowH - ip - 8f * s, barW * Clamp((float)b.Hp / Math.Max(1, b.MaxHp), 0f, 1f), 5f * s, 0.28f, 0.88f, 0.52f, 0.95f);
                RequestHoverPill(infoR, $"{bName}  HP {hpStr}", 0.96f, 0.56f, 0.80f, hud);

                float cx = r.X + ip + infoW + gap;
                if (b.IsUnderConstruction)
                {
                    var b1 = new RectangleF(cx, btnY, bw, btnH);
                    DrawGlyphButton(b1, hud.PopKey(0), HudGlyph.HammerPlus, "협동 건설 · 여유 일꾼 +1", false, false, false, hud, s, 0.45f, 0.92f, 1f);
                    AddHit(b1, HudActionKind.BuildingAction, 1);
                    cx += bw + gap;
                    var b2 = new RectangleF(cx, btnY, bw, btnH);
                    DrawGlyphButton(b2, hud.PopKey(1), HudGlyph.Cross, "건설 취소 · 75% 환급", false, false, true, hud, s, 1f, 0.55f, 0.45f);
                    AddHit(b2, HudActionKind.BuildingAction, 3);
                    cx += bw + gap;
                }
                else
                {
                    var b1 = new RectangleF(cx, btnY, bw, btnH);
                    DrawGlyphButton(b1, hud.PopKey(0), HudGlyph.Repair, "긴급 수리 · 30M (+250 HP)", false, false, false, hud, s, 0.38f, 0.96f, 0.62f, caption: "30");
                    AddHit(b1, HudActionKind.BuildingAction, 0);
                    cx += bw + gap;
                    var b2 = new RectangleF(cx, btnY, bw, btnH);
                    bool isTurret = b.Kind == UnitKind.Turret;
                    DrawGlyphButton(b2, hud.PopKey(1), isTurret ? HudGlyph.Attack : HudGlyph.PlusOne,
                        isTurret ? (b.AutoProductionDisabled ? "사격 토글 · 중지됨" : "사격 토글 · 가동중") : "즉시 1기 · 수동 추가",
                        false, !b.AutoProductionDisabled && isTurret, false, hud, s, 0.98f, 0.86f, 0.40f);
                    AddHit(b2, HudActionKind.BuildingAction, 2);
                    cx += bw + gap;
                    var b3 = new RectangleF(cx, btnY, bw, btnH);
                    DrawGlyphButton(b3, hud.PopKey(2), HudGlyph.Demolish, "철거 · 해체", false, false, true, hud, s, 1f, 0.50f, 0.42f);
                    AddHit(b3, HudActionKind.BuildingAction, 3);
                    cx += bw + gap;
                }
                DrawPopEscButton(new RectangleF(cx, btnY, escW, btnH), hud, s);
            }
        }

        #endregion

        #region ④ 우측 동적 진화형 방사 도형 패드 (0 → 점 → 선 → 삼각형 · 꼭짓점 중심↔외곽 조절)

        private void DrawRightTrianglePanel(int viewW, PlaytestRtsSystem rts, GlHudState hud, float s, float pad)
        {
            int me = hud.ControlledPlayerId;
            var auto = rts.GetPlayerAuto(me);
            var race = auto.Race;
            var roster = StarCraftSpecs.GetRaceCombatUnits(race);
            int unlockedMask = rts.GetUnlockedCombatMask(me);
            rts.GetEffectiveMixPct(me, _effMixBuf);

            // 현재 완공된 생산 건물 기준으로 활성 꼭짓점 슬롯 동적 구성 (0 → 점 → 선 → 삼각형 → N각형!)
            _radialSlots.Clear();
            for (int i = 0; i < roster.Length; i++)
            {
                if ((unlockedMask & (1 << i)) == 0) continue;
                ref readonly var sp = ref StarCraftSpecs.GetSpec(roster[i]);
                _radialSlots.Add(new RadialVertexSlot
                {
                    Kind = roster[i],
                    SlotIndex = i,
                    ShortName = sp.ShortName,
                    R = sp.ColorR,
                    G = sp.ColorG,
                    B = sp.ColorB,
                    Value01 = auto.TargetMixPct[i] / 100f,
                    EffectivePct = _effMixBuf[i],
                });
            }

            int n = _radialSlots.Count;
            float panelW = (float)Math.Round((n >= 8 ? 286f : 250f) * s);
            float ip = (float)Math.Round(9f * s);
            float gap = (float)Math.Round(6f * s);

            // 생산 건물 수에 따라 도형 패드 크기 확장 (0개→점→선→삼각형→최대 12각형, 꼭짓점 바깥 3D 미니 유닛 배지 공간 확보!)
            float triH = (float)Math.Round((n == 0 ? 84f : (n == 1 ? 116f : (n == 2 ? 120f : (n <= 4 ? 206f : (n <= 7 ? 230f : 272f))))) * s);
            bool showPresets = n >= 2;
            float presetH = showPresets ? (float)Math.Round(28f * s) : 0f;
            float gatherH = (float)Math.Round(30f * s);
            float prodH = (float)Math.Round(32f * s);
            float actBtnH = (float)Math.Round(32f * s);

            // 건설 중 건물 & 예약 항목 체크
            var buildGroups = new Dictionary<UnitKind, (int count, int maxPct, int sampleId)>();
            for (int i = 0; i < rts.Units.Count; i++)
            {
                var u = rts.Units[i];
                if (u.OwnerId != me || u.Hp <= 0 || !u.IsUnderConstruction) continue;
                int pct = u.BuildTotalTicks > 0 ? ClampInt(u.BuildProgress * 100 / u.BuildTotalTicks, 0, 100) : 0;
                if (buildGroups.TryGetValue(u.Kind, out var g))
                    buildGroups[u.Kind] = (g.count + 1, Math.Max(g.maxPct, pct), pct >= g.maxPct ? u.Id : g.sampleId);
                else
                    buildGroups[u.Kind] = (1, pct, u.Id);
            }

            bool hasPlanned = auto.PlannedBuilds.Count > 0;
            bool hasResActive = auto.ActiveResearchKind >= 0 || auto.ResearchQueue.Count > 0;
            bool hasBuild = buildGroups.Count > 0;

            float resBlockH = hasResActive ? 28f * s : 0f;
            float planBlockH = hasPlanned ? (28f * s * auto.PlannedBuilds.Count + 6f * s) : 0f;
            float bldBlockH = hasBuild ? (30f * s * Math.Min(3, buildGroups.Count) + 6f * s) : 0f;

            float totalH = ip * 2 + 20f * s + gap + triH + (showPresets ? gap + presetH : 0f) + gap + gatherH + gap + prodH + gap + actBtnH
                + (hasResActive ? gap + resBlockH : 0f)
                + (hasPlanned ? gap + planBlockH : 0f)
                + (hasBuild ? gap + bldBlockH : 0f);

            var panel = new RectangleF(viewW - pad - panelW, pad + 42f * s, panelW, totalH);
            DrawGlassPanel(panel, 0.05f, 0.08f, 0.13f, 0.82f, 0.55f, 0.65f, 0.78f, 0.28f);
            AddHit(panel, HudActionKind.BlockOnly, 0);

            int fTitle = Math.Max(11, (int)Math.Round(12f * s));
            int fSub = Math.Max(10, (int)Math.Round(10.5f * s));
            float x = panel.X + ip;
            float cw = panelW - ip * 2;
            float y = panel.Y + ip;

            // 헤더 + 현재 도형 단계 / 부족 병종
            bool hasDeficit = rts.TryGetMostDeficitCombatKind(me, out UnitKind deficitKind);
            string shapeBadge;
            if (n == 0) shapeBadge = "미해금";
            else if (n == 1) shapeBadge = $"점 · {_radialSlots[0].ShortName}";
            else if (!hasDeficit) shapeBadge = $"{n}각 · 대기";
            else shapeBadge = $"{n}각 · {GetUnitKoreanName(deficitKind)}";
            FillRect(x, y + 4f * s, 7f * s, 7f * s, n == 0 ? 0.50f : 0.98f, n == 0 ? 0.58f : 0.76f, n == 0 ? 0.68f : 0.22f, 1f);
            _text.Draw("병력 조합 도형", x + 11f * s, y, fTitle, 0.94f, 0.97f, 1f, 1f, bold: true);
            _text.DrawRight(shapeBadge, panel.Right - ip, y + 1f, fSub, n == 0 ? 0.62f : 0.52f, n == 0 ? 0.70f : 0.86f, n == 0 ? 0.80f : 1f, 1f, bold: true);
            y += 20f * s + gap;

            // 동적 방사 도형 패드 (0개 → 점 → 선 → 삼각형)
            _triBoxRect = new RectangleF(x, y, cw, triH);
            DrawRadialShapePad(_triBoxRect, rts, me, hud, s);
            if (n >= 2)
                AddHit(_triBoxRect, HudActionKind.TrianglePad, 0);
            y += triH + gap;

            // 해금 병종 수에 맞춘 적응형 퀵 점프 버튼 (2종: 3D유닛·균형, 3종+: 글리프 F1~F4)
            if (showPresets)
            {
                if (n == 2)
                {
                    float pw = (cw - 2f * 4f * s) / 3f;
                    string[] pKeys = { "F1", "F2", "F3" };
                    for (int i = 0; i < 3; i++)
                    {
                        var pr = new RectangleF(x + i * (pw + 4f * s), y, pw, presetH);
                        if (i == 1)
                            DrawGlyphSlot(pr, pKeys[i], HudGlyph.Balance, "균형 조합 (F2)", hud, s);
                        else
                        {
                            var sl = _radialSlots[i == 0 ? 0 : 1];
                            bool hov = pr.Contains(hud.MousePos.X, hud.MousePos.Y);
                            DrawCompactSlotBg(pr, hov, s, pKeys[i]);
                            QueueUnitIcon(sl.Kind, me, pr.X + pr.Width * 0.5f + 7f * s, pr.Y + pr.Height * 0.5f, 24f * s, highlighted: hov);
                            RequestHoverPill(pr, $"{GetUnitKoreanName(sl.Kind)} 집중 ({pKeys[i]})", sl.R, sl.G, sl.B, hud);
                        }
                        AddHit(pr, HudActionKind.TrianglePreset, i);
                    }
                }
                else
                {
                    float pw = (cw - 3f * 4f * s) / 4f;
                    string[] pKeys = { "F1", "F2", "F3", "F4" };
                    HudGlyph[] pGlyphs = { HudGlyph.Early, HudGlyph.Mid, HudGlyph.Air, HudGlyph.Balance };
                    string[] pPills = { "초반 조합 (F1)", "중반 조합 (F2)", "공중 조합 (F3)", "균형 조합 (F4)" };
                    for (int i = 0; i < 4; i++)
                    {
                        var pr = new RectangleF(x + i * (pw + 4f * s), y, pw, presetH);
                        DrawGlyphSlot(pr, pKeys[i], pGlyphs[i], pPills[i], hud, s);
                        AddHit(pr, HudActionKind.TrianglePreset, i);
                    }
                }
                y += presetH + gap;
            }

            // 자동 채집 A/B 연동 바 (3D 일꾼 + 3D 수정/가스 글리프 + 비율 바)
            int pctA = rts.GetAutoGatherRatioAPct(me);
            int wA = rts.CountWorkersByResourceType(me, ResourceType.TypeA);
            int wB = rts.CountWorkersByResourceType(me, ResourceType.TypeB);
            var gathRow = new RectangleF(x, y, cw, gatherH);
            QueueUnitIcon(UnitKind.Worker, me, x + 13f * s, y + 11f * s, 24f * s);
            float gCy = y + 10.5f * s;
            float gx = x + 30f * s;
            DrawGlyph(HudGlyph.Mineral, gx + 6f * s, gCy, 13f * s, 0.24f, 0.86f, 1f, 1f);
            _text.Draw($"{wA}", gx + 15f * s, gCy - fSub * 0.55f, fSub, 0.72f, 0.95f, 1f, 1f, bold: true, mono: true);
            float gx2 = panel.Right - ip - 44f * s;
            DrawGlyph(HudGlyph.Gas, gx2 + 6f * s, gCy, 13f * s, 0.24f, 0.92f, 0.56f, 1f);
            _text.Draw($"{wB}", gx2 + 15f * s, gCy - fSub * 0.55f, fSub, 0.66f, 0.98f, 0.78f, 1f, bold: true, mono: true);
            float gbY = y + 22f * s;
            FillRect(x, gbY, cw * (pctA / 100f), 5f * s, 0.20f, 0.85f, 0.96f, 0.95f);
            FillRect(x + cw * (pctA / 100f), gbY, cw * (1f - pctA / 100f), 5f * s, 0.22f, 0.90f, 0.56f, 0.95f);
            RequestHoverPill(gathRow, $"채집 자동 연동 · 미네랄 {wA}기 / 가스 {wB}기", 0.30f, 0.90f, 0.96f, hud);
            y += gatherH + gap;

            // 자동 생산 / 저축선 진행 바 (3D 유닛/청사진 아이콘 + 진행 바)
            int maxTrainPct = GetActiveCombatTrainPct(rts, me, out UnitKind trainingKind);
            UnitKind saveKind = UnitKind.Marine;
            int svA = 0, svB = 0;
            bool isSavingUnit = !auto.HasActiveReservation && rts.TryGetAutoSaveTarget(me, out saveKind, out svA, out svB);
            int savePct = 0;
            if (isSavingUnit)
            {
                int pA = svA > 0 ? ClampInt(rts.GetResourceA(me) * 100 / svA, 0, 100) : 100;
                int pB = svB > 0 ? ClampInt(rts.GetResourceB(me) * 100 / svB, 0, 100) : 100;
                savePct = Math.Min(pA, pB);
            }

            var prodRow = new RectangleF(x, y, cw, prodH);
            int barPct = maxTrainPct;
            float barR = 0.26f, barG = 0.76f, barB = 0.98f;
            float barX = x;
            float barW = cw;
            int fCostSm = Math.Max(8, (int)Math.Round(9.5f * s));
            if (auto.HasActiveReservation && auto.PlannedBuilds.Count > 0)
            {
                var rk0 = auto.PlannedBuilds[0].Kind;
                PlaytestRtsSystem.GetUnitCost(rk0, out int pA, out int pB);
                QueueUnitIcon(rk0, me, x + 15f * s, y + 15f * s, 28f * s, ghost: true);
                barX = x + 32f * s; barW = cw - 32f * s;
                DrawCostInline(barX, y + 10f * s, pA, pB, fCostSm, s, afford: false);
                barR = 0.98f; barG = 0.78f; barB = 0.26f;
                RequestHoverPill(prodRow, $"예약 자원 자동 선점 중 · {GetBuildingKoreanName(rk0)}", 0.98f, 0.80f, 0.30f, hud);
            }
            else if (isSavingUnit && maxTrainPct == 0)
            {
                DrawCircleOutline2D(x + 15f * s, y + 15f * s, 13.5f * s, 0.98f, 0.80f, 0.24f, 0.92f, 1.5f);
                QueueUnitIcon(saveKind, me, x + 15f * s, y + 15f * s, 26f * s);
                barX = x + 32f * s; barW = cw - 32f * s;
                DrawCostInline(barX, y + 10f * s, svA, svB, fCostSm, s);
                barPct = savePct;
                barR = 0.98f; barG = 0.76f; barB = 0.22f;
                RequestHoverPill(prodRow, $"저축선: {GetUnitKoreanName(saveKind)} ({svA}M{(svB > 0 ? "/" + svB + "G" : "")})", 0.98f, 0.82f, 0.32f, hud);
            }
            else if (maxTrainPct > 0)
            {
                QueueUnitIcon(trainingKind, me, x + 15f * s, y + 15f * s, 28f * s);
                barX = x + 32f * s; barW = cw - 32f * s;
                if (isSavingUnit)
                {
                    DrawCircleOutline2D(barX + 11f * s, y + 10f * s, 9.5f * s, 0.98f, 0.80f, 0.24f, 0.85f, 1.2f);
                    QueueUnitIcon(saveKind, me, barX + 11f * s, y + 10f * s, 18f * s);
                    RequestHoverPill(prodRow, $"자동 생산: {GetUnitKoreanName(trainingKind)} · 저축: {GetUnitKoreanName(saveKind)}", 0.48f, 0.94f, 0.72f, hud);
                }
                else
                {
                    RequestHoverPill(prodRow, $"자동 생산: {GetUnitKoreanName(trainingKind)} ({barPct}%)", 0.48f, 0.94f, 0.72f, hud);
                }
            }
            else if (n == 0)
            {
                _text.Draw("생산 건물 건설 필요 (B)", x, y + 2f * s, fSub, 0.68f, 0.78f, 0.88f, 0.95f, bold: true);
            }
            else if (!hasDeficit)
            {
                _text.Draw("꼭짓점을 바깥으로 당기세요", x, y + 2f * s, fSub, 0.68f, 0.78f, 0.88f, 0.95f, bold: true);
            }
            else
            {
                QueueUnitIcon(deficitKind, me, x + 15f * s, y + 15f * s, 26f * s, ghost: true);
                barX = x + 32f * s; barW = cw - 32f * s;
                RequestHoverPill(prodRow, $"자동 대기: {GetUnitKoreanName(deficitKind)}", 0.55f, 0.85f, 1f, hud);
            }
            if (barPct > 0) _text.DrawRight($"{barPct}%", panel.Right - ip, y + 3f * s, fSub, isSavingUnit && maxTrainPct == 0 ? 1.0f : 0.80f, isSavingUnit && maxTrainPct == 0 ? 0.86f : 0.90f, isSavingUnit && maxTrainPct == 0 ? 0.40f : 1f, 1f, mono: true);
            FillRect(barX, y + 22f * s, barW, 5f * s, 0.12f, 0.16f, 0.24f, 0.95f);
            FillRect(barX, y + 22f * s, barW * (barPct / 100f), 5f * s, barR, barG, barB, 0.96f);
            y += prodH + gap;

            // [V] 집결지 & [T/I] 연구 2버튼 (글리프 버튼!)
            float halfW = (cw - 5f * s) * 0.5f;
            var ralR = new RectangleF(x, y, halfW, actBtnH);
            var resBtnR = new RectangleF(x + halfW + 5f * s, y, halfW, actBtnH);
            DrawGlyphButton(ralR, "V", HudGlyph.Flag, "집결지 지정 (V)", hud.TargetMode == HudTargetMode.Rally, auto.HasRally, false, hud, s, 0.36f, 0.92f, 1f);
            DrawGlyphButton(resBtnR, hud.ResearchToggleKey, HudGlyph.Flask, $"연구 펼침 ({hud.ResearchToggleKey})", hud.PopRow == HudPopRow.Research, hasResActive, false, hud, s, 0.84f, 0.64f, 1f);
            AddHit(ralR, HudActionKind.EnterRallyMode, 0);
            AddHit(resBtnR, HudActionKind.TogglePopRow, (int)HudPopRow.Research);
            y += actBtnH;

            // 동적 섹션 1: 연구 진행 (있을 때만 · 글리프 + Lv + 진행 바)
            if (hasResActive)
            {
                y += gap;
                var resRow = new RectangleF(x, y, cw, resBlockH);
                HudGlyph rg = HudGlyph.Flask;
                string rFull = "연구 예약 대기";
                string rLvTxt = "대기";
                int rPct = 0;
                if (auto.ActiveResearchKind >= 0)
                {
                    var rk = (ResearchKind)auto.ActiveResearchKind;
                    rg = rk == ResearchKind.Weapon ? HudGlyph.Sword : (rk == ResearchKind.Armor ? HudGlyph.Shield : (rk == ResearchKind.GatherSpeed ? HudGlyph.Mineral : HudGlyph.Speed));
                    int nextLv = auto.GetResearchLevel(rk) + 1;
                    rFull = $"{GetResearchKoreanName(rk)} Lv{nextLv}";
                    rLvTxt = $"Lv{nextLv}";
                    rPct = auto.ResearchTotalTicks > 0 ? ClampInt(auto.ResearchProgress * 100 / auto.ResearchTotalTicks, 0, 100) : 0;
                }
                DrawGlyph(rg, x + 9f * s, y + 8f * s, 15f * s, 0.86f, 0.68f, 1f, 1f);
                _text.Draw(rLvTxt, x + 22f * s, y + 1f * s, fSub, 0.88f, 0.78f, 1f, 1f, bold: true, mono: true);
                _text.DrawRight($"{rPct}%", panel.Right - ip, y + 1f * s, fSub, 0.88f, 0.80f, 1f, 1f, mono: true);
                FillRect(x, y + 18f * s, cw, 4f * s, 0.12f, 0.14f, 0.22f, 0.95f);
                FillRect(x, y + 18f * s, cw * (rPct / 100f), 4f * s, 0.74f, 0.48f, 0.98f, 0.95f);
                RequestHoverPill(resRow, $"{rFull} ({rPct}%)", 0.84f, 0.64f, 1f, hud);
                y += resBlockH;
            }

            // 동적 섹션 2: 예약 건설 청사진 (있을 때만 · 반투명 3D 청사진 + 비용 글리프 + [×] 취소)
            if (hasPlanned)
            {
                y += gap;
                FillRect(x, y, cw, 1f, 0.35f, 0.78f, 0.98f, 0.35f);
                y += 5f * s;
                for (int i = 0; i < auto.PlannedBuilds.Count; i++)
                {
                    var pb = auto.PlannedBuilds[i];
                    PlaytestRtsSystem.GetUnitCost(pb.Kind, out int cA, out int cB);
                    var pRow = new RectangleF(x, y, cw - 24f * s, 26f * s);
                    QueueUnitIcon(pb.Kind, me, x + 13f * s, y + 13f * s, 25f * s, ghost: true);
                    DrawCostInline(x + 30f * s, y + 13f * s, cA, cB, fSub, s);
                    RequestHoverPill(pRow, $"예약: {GetBuildingKoreanName(pb.Kind)} ({cA}M{(cB > 0 ? "/" + cB + "G" : "")})", 0.38f, 0.90f, 1f, hud);
                    var cxR = new RectangleF(panel.Right - ip - 20f * s, y + 4f * s, 20f * s, 18f * s);
                    FillRect(cxR.X, cxR.Y, cxR.Width, cxR.Height, 0.45f, 0.14f, 0.18f, 0.85f);
                    _text.DrawCentered("x", cxR.X + cxR.Width * 0.5f, cxR.Y + cxR.Height * 0.5f, fSub, 1f, 0.80f, 0.82f, 1f, bold: true, mono: true);
                    AddHit(cxR, HudActionKind.CancelPlannedBuild, i);
                    y += 28f * s;
                }
            }

            // 동적 섹션 3: 건설 진행 중 (진행도만큼 아래에서 위로 쌓이는 3D 건물 + 진행 바)
            if (hasBuild)
            {
                y += gap;
                FillRect(x, y, cw, 1f, 0.98f, 0.74f, 0.22f, 0.35f);
                y += 5f * s;
                int shown = 0;
                foreach (var kv in buildGroups)
                {
                    if (shown++ >= 3) break;
                    var br = new RectangleF(x, y, cw, 28f * s);
                    AddHit(br, HudActionKind.InspectBuilding, kv.Value.sampleId);
                    QueueUnitIcon(kv.Key, me, x + 14f * s, y + 14f * s, 26f * s, build01: kv.Value.maxPct / 100f);
                    float bx2 = x + 32f * s, bw2 = cw - 32f * s;
                    if (kv.Value.count > 1)
                        _text.Draw($"x{kv.Value.count}", bx2, y + 2f * s, fSub, 1f, 0.86f, 0.45f, 1f, bold: true, mono: true);
                    _text.DrawRight($"{kv.Value.maxPct}%", panel.Right - ip, y + 2f * s, fSub, 1f, 0.88f, 0.55f, 1f, mono: true);
                    FillRect(bx2, y + 18f * s, bw2, 4.5f * s, 0.14f, 0.14f, 0.18f, 0.95f);
                    FillRect(bx2, y + 18f * s, bw2 * (kv.Value.maxPct / 100f), 4.5f * s, 0.98f, 0.74f, 0.20f, 0.96f);
                    string bFull = GetBuildingKoreanName(kv.Key) + (kv.Value.count > 1 ? $" x{kv.Value.count}" : "");
                    RequestHoverPill(br, $"건설 중: {bFull} ({kv.Value.maxPct}%)", 0.98f, 0.78f, 0.24f, hud);
                    y += 30f * s;
                }
            }
        }

        private void DrawRadialShapePad(RectangleF box, PlaytestRtsSystem rts, int me, GlHudState hud, float s)
        {
            FillRoundedRect(box.X, box.Y, box.Width, box.Height, 9f * s, 0.03f, 0.05f, 0.09f, 0.86f, 0.02f, 0.03f, 0.06f, 0.92f);
            DrawRoundedOutline(box.X + 0.5f, box.Y + 0.5f, box.Width - 1f, box.Height - 1f, 9f * s,
                0.08f, 0.12f, 0.18f, 0.85f, 0.42f, 0.50f, 0.60f, 0.42f, 1.2f);

            int n = _radialSlots.Count;
            int fLbl = Math.Max(10, (int)Math.Round(10.5f * s));
            int fTiny = Math.Max(9, (int)Math.Round(9.5f * s));
            float cx = box.X + box.Width * 0.5f;

            // ── 0개: 생산 건물 없음 ──
            if (n == 0)
            {
                float cy = box.Y + box.Height * 0.36f;
                DrawCircleOutline2D(cx, cy, 12f * s, 0.45f, 0.55f, 0.68f, 0.40f, 1.2f);
                DrawDisc2D(cx, cy, 3f * s, 0.50f, 0.60f, 0.72f, 0.65f);
                _text.DrawCentered("생산 건물 없음", cx, cy + 21f * s, fLbl, 0.82f, 0.88f, 0.96f, 0.95f, bold: true);
                _text.DrawCentered("[B] 생산 건물 완공 시 N각형 자동 확장", cx, cy + 36f * s, fTiny, 0.56f, 0.66f, 0.78f, 0.90f);
                return;
            }

            // ── 1개: 점 (Point · 단일 병종 100%) ──
            if (n == 1)
            {
                var sl = _radialSlots[0];
                float cy = box.Y + box.Height * 0.38f;
                sl.HandlePos = new PointF(cx, cy);
                sl.RimPos = sl.HandlePos;
                _radialSlots[0] = sl;
                DrawDisc2D(cx, cy, 30f * s, sl.R, sl.G, sl.B, 0.10f);
                QueueRadialUnitIcon(sl, cx, cy, 44f * s, hud, me, s, box);
                _text.DrawCentered("생산 건물 추가 시 선·삼각형 확장", cx, cy + 42f * s, fTiny, 0.58f, 0.68f, 0.80f, 0.90f);
                return;
            }

            // ── 2개: 선 (Line) / 3개+: 삼각형 (Triangle / N각형) ──
            // 실제 병력 비율 계산 (해금 병종 기준)
            float sumVal01 = 0f;
            int totalAct = 0;
            int[] actCounts = new int[n];
            for (int i = 0; i < n; i++)
            {
                sumVal01 += _radialSlots[i].Value01;
                actCounts[i] = rts.CountUnitsOfKind(me, _radialSlots[i].Kind);
                totalAct += actCounts[i];
            }

            if (n == 2)
            {
                // 수평 2축 선분: 좌(slot0) ← 중심 O(0%) → 우(slot1)
                _radialCenter = new PointF(cx, box.Y + box.Height * 0.50f);
                _radialRadius = box.Width * 0.30f;

                float[] dirsX = { -1f, 1f };
                float[] dirsY = { 0f, 0f };
                for (int i = 0; i < 2; i++)
                {
                    var sl = _radialSlots[i];
                    sl.DirX = dirsX[i];
                    sl.DirY = dirsY[i];
                    sl.RimPos = new PointF(_radialCenter.X + sl.DirX * _radialRadius, _radialCenter.Y);
                    sl.HandlePos = new PointF(_radialCenter.X + sl.DirX * _radialRadius * sl.Value01, _radialCenter.Y);
                    _radialSlots[i] = sl;
                }

                // 외곽 가이드 레일 + 50% 눈금 + 중심 0 기준점
                GlNative.glLineWidth(2f);
                GlNative.glColor4f(0.45f, 0.56f, 0.70f, 0.35f);
                GlNative.glBegin(GlNative.GL_LINES);
                GlNative.glVertex2f(_radialSlots[0].RimPos.X, _radialCenter.Y);
                GlNative.glVertex2f(_radialSlots[1].RimPos.X, _radialCenter.Y);
                GlNative.glEnd();

                // 눈금(외곽·50%·중앙)
                GlNative.glLineWidth(1.2f);
                GlNative.glColor4f(0.55f, 0.65f, 0.78f, 0.45f);
                GlNative.glBegin(GlNative.GL_LINES);
                float[] ticks = { -1f, -0.5f, 0f, 0.5f, 1f };
                for (int t = 0; t < ticks.Length; t++)
                {
                    float tx = _radialCenter.X + ticks[t] * _radialRadius;
                    float th = ticks[t] == 0f ? 8f * s : 4.5f * s;
                    GlNative.glVertex2f(tx, _radialCenter.Y - th);
                    GlNative.glVertex2f(tx, _radialCenter.Y + th);
                }
                GlNative.glEnd();

                // 실제 병력 비율 오버레이 (시안 선분, 레일 아래 7px)
                if (totalAct > 0 && sumVal01 > 0.01f)
                {
                    float ay = _radialCenter.Y + 8f * s;
                    GlNative.glLineWidth(2.6f);
                    GlNative.glColor4f(0.20f, 0.92f, 1.0f, 0.85f);
                    GlNative.glBegin(GlNative.GL_LINES);
                    for (int i = 0; i < 2; i++)
                    {
                        float aFrac = Clamp((float)actCounts[i] / totalAct * sumVal01, 0f, 1f);
                        float ax = _radialCenter.X + _radialSlots[i].DirX * _radialRadius * aFrac;
                        GlNative.glVertex2f(_radialCenter.X, ay);
                        GlNative.glVertex2f(ax, ay);
                    }
                    GlNative.glEnd();
                }

                // 목표 조합 선분 (중심 → 각 꼭짓점 핸들)
                for (int i = 0; i < 2; i++)
                {
                    var sl = _radialSlots[i];
                    bool active = hud.ActiveRadialVertexSlot == sl.SlotIndex;
                    GlNative.glLineWidth(active ? 5.5f : 4.0f);
                    GlNative.glColor4f(sl.R, sl.G, sl.B, active ? 1f : 0.88f);
                    GlNative.glBegin(GlNative.GL_LINES);
                    GlNative.glVertex2f(_radialCenter.X, _radialCenter.Y);
                    GlNative.glVertex2f(sl.HandlePos.X, sl.HandlePos.Y);
                    GlNative.glEnd();
                }

                // 중심 0점 표시
                DrawDisc2D(_radialCenter.X, _radialCenter.Y, 3.2f * s, 0.72f, 0.80f, 0.90f, 0.85f);

                // 드래그 가능한 양쪽 꼭짓점 핸들
                for (int i = 0; i < 2; i++)
                    DrawRadialVertexHandle(_radialSlots[i], hud, s);

                // 양 끝 3D 미니 유닛 배지 (이름 텍스트 제거 → 호버 시에만 이름표) + 하단 힌트
                float iconSz2 = 34f * s;
                for (int i = 0; i < 2; i++)
                {
                    var sl = _radialSlots[i];
                    float ring = _radialRadius + iconSz2 * 0.5f + 4f * s;
                    QueueRadialUnitIcon(sl, _radialCenter.X + sl.DirX * ring, _radialCenter.Y, iconSz2, hud, me, s, box);
                }
                _text.DrawCentered("0%", _radialCenter.X, _radialCenter.Y - 19f * s, fTiny, 0.56f, 0.66f, 0.78f, 0.85f, mono: true);
                _text.DrawCentered("꼭짓점을 중앙(0)↔외곽(최대)으로 드래그", cx, box.Bottom - 18f * s, fTiny, 0.56f, 0.66f, 0.78f, 0.88f);
                return;
            }

            // ── 3개(삼각형) 이상: 방사형 다각형 ──
            _radialCenter = new PointF(cx, box.Y + box.Height * 0.50f);
            _radialRadius = n >= 8
                ? Math.Min(box.Width * 0.31f, box.Height * 0.31f)
                : Math.Min(box.Width * 0.28f, box.Height * 0.28f);

            // 3개일 때 위(-90°)=보병, 좌하(150°)=원거, 우하(30°)=전차
            for (int i = 0; i < n; i++)
            {
                float deg;
                if (n == 3) deg = i == 0 ? -90f : (i == 1 ? 150f : 30f);
                else deg = -90f + i * (360f / n);
                float rad = deg * (float)(Math.PI / 180.0);
                var sl = _radialSlots[i];
                sl.DirX = (float)Math.Cos(rad);
                sl.DirY = (float)Math.Sin(rad);
                sl.RimPos = new PointF(_radialCenter.X + sl.DirX * _radialRadius, _radialCenter.Y + sl.DirY * _radialRadius);
                sl.HandlePos = new PointF(_radialCenter.X + sl.DirX * _radialRadius * sl.Value01, _radialCenter.Y + sl.DirY * _radialRadius * sl.Value01);
                _radialSlots[i] = sl;
            }

            // 0) 보드게임 다이얼 오목 원형 트레이(Dish)
            float dishR = Math.Min(box.Width, box.Height) * 0.44f;
            DrawDisc2D(_radialCenter.X, _radialCenter.Y, dishR, 0.01f, 0.02f, 0.04f, 0.36f);
            DrawCircleOutline2D(_radialCenter.X, _radialCenter.Y, dishR + 1.5f, 0.02f, 0.03f, 0.06f, 0.72f, 2.4f);
            DrawCircleOutline2D(_radialCenter.X, _radialCenter.Y, dishR, 0.94f, 0.84f, 0.60f, 0.34f, 1.4f);

            // 1) 외곽(100%) & 중간(50%) 가이드 다각형
            GlNative.glLineWidth(1.2f);
            GlNative.glColor4f(0.45f, 0.56f, 0.70f, 0.42f);
            GlNative.glBegin(GlNative.GL_LINE_LOOP);
            for (int i = 0; i < n; i++) GlNative.glVertex2f(_radialSlots[i].RimPos.X, _radialSlots[i].RimPos.Y);
            GlNative.glEnd();

            GlNative.glLineWidth(1.0f);
            GlNative.glColor4f(0.45f, 0.56f, 0.70f, 0.22f);
            GlNative.glBegin(GlNative.GL_LINE_LOOP);
            for (int i = 0; i < n; i++)
                GlNative.glVertex2f(_radialCenter.X + _radialSlots[i].DirX * _radialRadius * 0.5f, _radialCenter.Y + _radialSlots[i].DirY * _radialRadius * 0.5f);
            GlNative.glEnd();

            // 2) 중심 O → 외곽 축 레일
            for (int i = 0; i < n; i++)
            {
                var sl = _radialSlots[i];
                bool active = hud.ActiveRadialVertexSlot == sl.SlotIndex;
                GlNative.glLineWidth(active ? 2.2f : 1.0f);
                GlNative.glColor4f(active ? sl.R : 0.60f, active ? sl.G : 0.70f, active ? sl.B : 0.82f, active ? 0.85f : 0.26f);
                GlNative.glBegin(GlNative.GL_LINES);
                GlNative.glVertex2f(_radialCenter.X, _radialCenter.Y);
                GlNative.glVertex2f(sl.RimPos.X, sl.RimPos.Y);
                GlNative.glEnd();
            }

            // 3) 현재 실제 병력 비율 다각형 (시안 오버레이)
            if (totalAct > 0 && sumVal01 > 0.01f)
            {
                PointF[] actPts = new PointF[n];
                for (int i = 0; i < n; i++)
                {
                    float aFrac = Clamp((float)actCounts[i] / totalAct * sumVal01, 0f, 1f);
                    actPts[i] = new PointF(_radialCenter.X + _radialSlots[i].DirX * _radialRadius * aFrac, _radialCenter.Y + _radialSlots[i].DirY * _radialRadius * aFrac);
                }
                GlNative.glBegin(GlNative.GL_TRIANGLES);
                for (int i = 0; i < n; i++)
                {
                    int next = (i + 1) % n;
                    GlNative.glColor4f(0.18f, 0.88f, 0.98f, 0.14f); GlNative.glVertex2f(_radialCenter.X, _radialCenter.Y);
                    GlNative.glColor4f(0.18f, 0.88f, 0.98f, 0.22f); GlNative.glVertex2f(actPts[i].X, actPts[i].Y);
                    GlNative.glColor4f(0.18f, 0.88f, 0.98f, 0.22f); GlNative.glVertex2f(actPts[next].X, actPts[next].Y);
                }
                GlNative.glEnd();

                GlNative.glLineWidth(1.6f);
                GlNative.glColor4f(0.20f, 0.92f, 1.0f, 0.88f);
                GlNative.glBegin(GlNative.GL_LINE_LOOP);
                for (int i = 0; i < n; i++) GlNative.glVertex2f(actPts[i].X, actPts[i].Y);
                GlNative.glEnd();
            }

            // 4) 목표 조합 다각형 (중심 삼각팬 채움 → 어떤 오목/0% 형태도 깨지지 않음!)
            if (sumVal01 > 0.01f)
            {
                GlNative.glBegin(GlNative.GL_TRIANGLES);
                for (int i = 0; i < n; i++)
                {
                    var a = _radialSlots[i];
                    var b = _radialSlots[(i + 1) % n];
                    GlNative.glColor4f(0.98f, 0.78f, 0.22f, 0.18f); GlNative.glVertex2f(_radialCenter.X, _radialCenter.Y);
                    GlNative.glColor4f(a.R, a.G, a.B, 0.44f); GlNative.glVertex2f(a.HandlePos.X, a.HandlePos.Y);
                    GlNative.glColor4f(b.R, b.G, b.B, 0.44f); GlNative.glVertex2f(b.HandlePos.X, b.HandlePos.Y);
                }
                GlNative.glEnd();

                GlNative.glLineWidth(2.2f);
                GlNative.glColor4f(0.98f, 0.80f, 0.24f, 0.95f);
                GlNative.glBegin(GlNative.GL_LINE_LOOP);
                for (int i = 0; i < n; i++) GlNative.glVertex2f(_radialSlots[i].HandlePos.X, _radialSlots[i].HandlePos.Y);
                GlNative.glEnd();
            }

            // 중심 원점(0%) 점
            DrawDisc2D(_radialCenter.X, _radialCenter.Y, 2.8f * s, 0.70f, 0.78f, 0.88f, 0.75f);

            // 5) 드래그 가능한 각 꼭짓점 핸들
            for (int i = 0; i < n; i++)
                DrawRadialVertexHandle(_radialSlots[i], hud, s);

            // 6) 꼭짓점 바깥 3D 미니 유닛 배지 + 유효 비중% (이름 텍스트 0개 → 호버/드래그 시에만 풀네임 이름표!)
            float iconSz = (n >= 8 ? 28f : 30f) * s;
            float ringR = _radialRadius + iconSz * 0.5f + 8f * s;
            for (int i = 0; i < n; i++)
            {
                var sl = _radialSlots[i];
                float ix = Clamp(_radialCenter.X + sl.DirX * ringR, box.X + iconSz * 0.5f + 2f * s, box.Right - iconSz * 0.5f - 2f * s);
                float iy = Clamp(_radialCenter.Y + sl.DirY * ringR, box.Y + iconSz * 0.5f + 2f * s, box.Bottom - iconSz * 0.5f - 8f * s);
                QueueRadialUnitIcon(sl, ix, iy, iconSz, hud, me, s, box);
            }
        }

        private void DrawRadialVertexHandle(RadialVertexSlot sl, GlHudState hud, float s)
        {
            float dx = hud.MousePos.X - sl.HandlePos.X;
            float dy = hud.MousePos.Y - sl.HandlePos.Y;
            bool hover = dx * dx + dy * dy <= (15f * s) * (15f * s);
            bool active = hud.ActiveRadialVertexSlot == sl.SlotIndex;

            float haloR = (active ? 13.5f : (hover ? 11.5f : 9.5f)) * s;
            float coreR = (active ? 6.8f : (hover ? 6.2f : 5.5f)) * s;
            DrawDisc2D(sl.HandlePos.X, sl.HandlePos.Y, haloR, sl.R, sl.G, sl.B, active ? 0.42f : 0.26f);
            DrawDisc2D(sl.HandlePos.X, sl.HandlePos.Y, coreR, active ? 1f : sl.R, active ? 0.82f : sl.G, active ? 0.24f : sl.B, 1f);
            DrawCircleOutline2D(sl.HandlePos.X, sl.HandlePos.Y, coreR, 1f, 1f, 1f, active || hover ? 1f : 0.90f, active ? 2.0f : 1.5f);
        }

        #endregion

        #region ⑥ F12 세션·프리셋 팝업 & 커서 배지

        private void DrawSessionPopup(int viewW, int viewH, GlHudState hud, float s)
        {
            FillRect(0, 0, viewW, viewH, 0.02f, 0.04f, 0.08f, 0.58f);
            AddHit(new RectangleF(0, 0, viewW, viewH), HudActionKind.ToggleSessionPopup, 0);

            float pw = (float)Math.Round(470f * s);
            float ph = (float)Math.Round((hud.IsNetworkMode ? 368f : 474f) * s);
            var pr = new RectangleF((viewW - pw) * 0.5f, (viewH - ph) * 0.5f, pw, ph);
            DrawGlassPanel(pr, 0.06f, 0.09f, 0.15f, 0.95f, 0.45f, 0.68f, 0.92f, 0.55f);
            AddHit(pr, HudActionKind.BlockOnly, 0);

            float ip = 16f * s;
            int fH = Math.Max(13, (int)Math.Round(15f * s));
            int fSub = Math.Max(10, (int)Math.Round(11.5f * s));
            float x = pr.X + ip, cw = pw - ip * 2, y = pr.Y + ip;

            _text.Draw("세션 · 조작 프리셋 설정", x, y, fH, 0.95f, 0.98f, 1f, 1f, bold: true);
            var closeR = new RectangleF(pr.Right - ip - 78f * s, y - 2f, 78f * s, 26f * s);
            DrawButton(closeR, "Esc", "닫기", null, false, false, false, closeR.Contains(hud.MousePos.X, hud.MousePos.Y), s);
            AddHit(closeR, HudActionKind.ToggleSessionPopup, 0);
            y += 32f * s;

            _text.Draw("키보드 조작 프리셋 (화면 모든 키캡 즉시 동기화)", x, y, fSub, 0.52f, 0.84f, 1f, 1f, bold: true);
            y += 18f * s;
            float halfW = (cw - 8f * s) * 0.5f;
            float preH = 46f * s;
            var p1R = new RectangleF(x, y, halfW, preH);
            var p2R = new RectangleF(x + halfW + 8f * s, y, halfW, preH);
            DrawButton(p1R, "A", "명령 중심 (권장)", "QWERFD · 마우스/방향키", hud.Preset == HudControlPreset.CommandFirst, false, false, p1R.Contains(hud.MousePos.X, hud.MousePos.Y), s);
            DrawButton(p2R, "B", "WASD 카메라", "WASD이동 · RTYUGH", hud.Preset == HudControlPreset.WasdCamera, false, false, p2R.Contains(hud.MousePos.X, hud.MousePos.Y), s);
            AddHit(p1R, HudActionKind.SetPreset, 0);
            AddHit(p2R, HudActionKind.SetPreset, 1);
            y += preH + 10f * s;

            float btnH = 40f * s;
            var bSpd = new RectangleF(x, y, halfW, btnH);
            var bPau = new RectangleF(x + halfW + 8f * s, y, halfW, btnH);
            DrawButton(bSpd, "F9", $"게임 배속: {hud.SpeedMultiplier}x", "1x / 2x / 4x / 8x", false, hud.SpeedMultiplier > 1, false, bSpd.Contains(hud.MousePos.X, hud.MousePos.Y), s);
            DrawButton(bPau, "P", hud.IsPaused ? "재개하기" : "일시정지", hud.IsPaused ? "현재 정지됨" : "진행 중", false, false, hud.IsPaused, bPau.Contains(hud.MousePos.X, hud.MousePos.Y), s);
            AddHit(bSpd, HudActionKind.ToggleSpeed, 0);
            AddHit(bPau, HudActionKind.TogglePause, 0);
            y += btnH + 8f * s;

            float w4 = (cw - 18f * s) / 4f;
            var bRep = new RectangleF(x, y, w4, btnH);
            var bFF = new RectangleF(x + w4 + 6f * s, y, w4, btnH);
            var bFog = new RectangleF(x + (w4 + 6f * s) * 2f, y, w4, btnH);
            var bShd = new RectangleF(x + (w4 + 6f * s) * 3f, y, w4, btnH);
            DrawButton(bRep, "F10", "리플레이", hud.HasRecordedReplay ? "현재 경기" : "녹화 없음", hud.IsReplay, false, false, bRep.Contains(hud.MousePos.X, hud.MousePos.Y), s);
            DrawButton(bFF, "F11", $"길찾기:{(hud.ShowFlowField ? "ON" : "OFF")}", "FlowField", hud.ShowFlowField, false, false, bFF.Contains(hud.MousePos.X, hud.MousePos.Y), s);
            DrawButton(bFog, "F8", $"워포그:{(hud.FogOfWarEnabled ? "ON" : "OFF")}", hud.FogOfWarEnabled ? "전장의 안개" : "관전 시야", hud.FogOfWarEnabled, false, !hud.FogOfWarEnabled, bFog.Contains(hud.MousePos.X, hud.MousePos.Y), s);
            DrawButton(bShd, "F7", $"미니어쳐:{(hud.MiniatureShaderEnabled ? "ON" : "OFF")}", hud.MiniatureShaderEnabled ? "틸트시프트·그림자" : "클래식", hud.MiniatureShaderEnabled, false, !hud.MiniatureShaderEnabled, bShd.Contains(hud.MousePos.X, hud.MousePos.Y), s);
            AddHit(bRep, HudActionKind.StartReplay, 0);
            AddHit(bFF, HudActionKind.ToggleFlowField, 0);
            AddHit(bFog, HudActionKind.ToggleFogOfWar, 0);
            AddHit(bShd, HudActionKind.ToggleMiniatureShader, 0);
            y += btnH + 8f * s;

            var bBgm = new RectangleF(x, y, halfW, btnH);
            var bSfx = new RectangleF(x + halfW + 8f * s, y, halfW, btnH);
            DrawButton(bBgm, "Shift+M", $"합성 BGM: {(hud.BgmEnabled ? "ON" : "OFF")}", "종족별 실시간 신스 음악", hud.BgmEnabled, false, !hud.BgmEnabled, bBgm.Contains(hud.MousePos.X, hud.MousePos.Y), s);
            DrawButton(bSfx, "M", $"효과음(SFX): {(hud.SfxEnabled ? "ON" : "OFF")}", "전투·기믹·UI 스테레오", hud.SfxEnabled, false, !hud.SfxEnabled, bSfx.Contains(hud.MousePos.X, hud.MousePos.Y), s);
            AddHit(bBgm, HudActionKind.ToggleBgm, 0);
            AddHit(bSfx, HudActionKind.ToggleSfx, 0);
            y += btnH + 8f * s;

            if (hud.IsNetworkMode)
            {
                var bAi = new RectangleF(x, y, cw, 34f * s);
                DrawButton(bAi, "AI", $"내 자동 AI 대리조작: {(hud.NetAiEnabled ? "ON" : "OFF")}", null, false, hud.NetAiEnabled, false, bAi.Contains(hud.MousePos.X, hud.MousePos.Y), s);
                AddHit(bAi, HudActionKind.ToggleNetAi, 0);
            }
            else
            {
                float w6 = (cw - 20f * s) / 6f;
                HudActionKind[] acts = { HudActionKind.ToggleView, HudActionKind.ToggleP1Ai, HudActionKind.ToggleP2Ai, HudActionKind.StartAiVsAi, HudActionKind.StartNewMatch, HudActionKind.GoToScreen };
                int[] parms = { 0, 0, 0, 0, 0, (int)AppScreen.Title };
                string[] txts = { $"시점:P{hud.ViewedPlayerId}", $"P1 AI:{(hud.P1AiEnabled ? "ON" : "OFF")}", $"P2 AI:{(hud.P2AiEnabled ? "ON" : "OFF")}", "AI vs AI", "새 판", "타이틀" };
                for (int i = 0; i < 6; i++)
                {
                    var r = new RectangleF(x + i * (w6 + 4f * s), y, w6, 34f * s);
                    DrawCompactSlot(r, null, txts[i], (i == 1 && hud.P1AiEnabled) || (i == 2 && hud.P2AiEnabled), r.Contains(hud.MousePos.X, hud.MousePos.Y), s, warn: i == 4);
                    AddHit(r, acts[i], parms[i]);
                }
                y += 40f * s;

                // 종족 선택 (테란 / 프로토스 / 저그) + 헌터 인원 (2인 / 4인 / 8인 FFA)
                w6 = (cw - 20f * s) / 6f;
                string[] raceNames = { "테란", "프로토스", "저그" };
                for (int i = 0; i < 3; i++)
                {
                    var rr = new RectangleF(x + i * (w6 + 4f * s), y, w6, 32f * s);
                    DrawCompactSlot(rr, null, raceNames[i], (int)hud.SelectedRace == i, rr.Contains(hud.MousePos.X, hud.MousePos.Y), s);
                    AddHit(rr, HudActionKind.SetPlayerRace, i);
                }
                int[] counts = { 2, 4, 8 };
                string[] countLbls = { "2인", "4인", "8인FFA" };
                for (int i = 0; i < 3; i++)
                {
                    var cr2 = new RectangleF(x + (3 + i) * (w6 + 4f * s), y, w6, 32f * s);
                    DrawCompactSlot(cr2, null, countLbls[i], hud.ConfiguredPlayerCount == counts[i], cr2.Contains(hud.MousePos.X, hud.MousePos.Y), s);
                    AddHit(cr2, HudActionKind.SetPlayerCount, counts[i]);
                }
            }

            var syncR = new RectangleF(x, pr.Bottom - ip - 36f * s, cw, 36f * s);
            FillRect(syncR.X, syncR.Y, syncR.Width, syncR.Height, 0.03f, 0.05f, 0.09f, 0.88f);
            DrawRectOutline(syncR.X, syncR.Y, syncR.Width, syncR.Height, hud.SyncOk ? 0.25f : 0.95f, hud.SyncOk ? 0.80f : 0.30f, hud.SyncOk ? 0.48f : 0.30f, 0.55f, 1f);
            _text.Draw(hud.SyncText, syncR.X + 10f * s, syncR.Y + 10f * s, fSub, hud.SyncOk ? 0.45f : 1f, hud.SyncOk ? 0.96f : 0.45f, hud.SyncOk ? 0.62f : 0.45f, 1f, bold: true, mono: true);
        }

        private void DrawCursorModeBadge(int viewW, int viewH, GlHudState hud, float s)
        {
            string badge = "";
            float r = 0.24f, g = 0.74f, b = 0.98f;
            switch (hud.TargetMode)
            {
                case HudTargetMode.Move: badge = "[이동] 지점 좌클릭"; break;
                case HudTargetMode.Attack: badge = "[공격] 땅=공격이동 · 적=점사"; r = 0.98f; g = 0.58f; b = 0.22f; break;
                case HudTargetMode.Rally: badge = "[집결지] 합류 지점 좌클릭"; break;
                case HudTargetMode.Build: badge = $"[건설: {(hud.BuildPlacementKind.HasValue ? GetBuildingKoreanName(hud.BuildPlacementKind.Value) : "")}] 부족 시 자동예약"; r = 0.98f; g = 0.76f; b = 0.22f; break;
                case HudTargetMode.Demolish: badge = "[철거·취소] 아군 건물 클릭"; r = 0.98f; g = 0.36f; b = 0.48f; break;
            }
            int f = Math.Max(10, (int)Math.Round(11f * s));
            float bw = _text.Measure(badge, f, bold: true).Width + 14f * s;
            float bh = 22f * s;
            float bx = Clamp(hud.MousePos.X + 16f, 6f, viewW - bw - 6f);
            float by = Clamp(hud.MousePos.Y + 16f, 6f, viewH - bh - 6f);
            DrawGlassPanel(new RectangleF(bx, by, bw, bh), 0.04f, 0.07f, 0.12f, 0.92f, r, g, b, 0.85f);
            _text.DrawCentered(badge, bx + bw * 0.5f, by + bh * 0.5f, f, Math.Min(1f, r + 0.25f), Math.Min(1f, g + 0.25f), Math.Min(1f, b + 0.25f), 1f, bold: true);
        }

        private void DrawUnitHoverTooltip(int viewW, int viewH, PlaytestRtsSystem rts, GlHudState hud, float s)
        {
            var u = rts.FindUnit(hud.HoveredUnitId);
            if (u == null || u.Hp <= 0) return;

            var race = rts.GetPlayerRace(u.OwnerId);
            var auto = rts.GetPlayerAuto(u.OwnerId);
            bool isBldg = PlaytestRtsSystem.IsBuilding(u.Kind);
            bool isAlly = u.OwnerId == hud.ControlledPlayerId;

            string name = isBldg
                ? StarCraftSpecs.GetBuildingName(u.Kind, race)
                : (u.Kind == UnitKind.Worker ? StarCraftSpecs.GetWorkerName(race) : GetUnitKoreanName(u.Kind));

            // 활성 상태 배지
            string tags = "";
            if (u.IsFlying) tags += " [공중]";
            if (u.IsSieged) tags += " [시즈모드]";
            if (u.IsBurrowed) tags += " [매복]";
            if (u.StimTicksLeft > 0) tags += " [스팀팩]";
            if (u.PlagueTicksLeft > 0) tags += " [플레이그]";
            if (u.MatrixHp > 0 && u.MatrixTicksLeft > 0) tags += " [매트릭스]";
            if (u.StasisTicksLeft > 0) tags += " [스테이시스]";
            if (u.LockdownTicksLeft > 0) tags += " [락다운]";
            if (u.IrradiateTicksLeft > 0) tags += " [이레디에이트]";
            if (u.EnsnareTicksLeft > 0) tags += " [인스네어]";
            if (u.AcidSpores > 0) tags += $" [포자x{u.AcidSpores}]";
            if (rts.IsUnitCloaked(u)) tags += u.DetectedByMask != 0 ? " [은폐·탐지됨]" : " [은폐]";
            else if (u.RevealTicksLeft > 0) tags += " [노출]";
            if (StarCraftSpecs.IsDetectorKind(u.Kind) && !u.IsUnderConstruction) tags += " [디텍터]";
            if (u.IsUnderConstruction) tags += $" [건설 {(u.BuildTotalTicks > 0 ? u.BuildProgress * 100 / u.BuildTotalTicks : 0)}%]";

            string ownerTag = $"{StarCraftSpecs.GetRaceKoreanName(race)} · P{u.OwnerId}{(isAlly ? " 아군" : " 적")}";

            // 스탯 줄 구성
            string lineStat;
            string lineWeapon = null;
            if (isBldg)
            {
                int totalArm = u.Armor + auto.ArmorLv;
                lineStat = $"크기: 대형 · 방어: {totalArm}{(auto.ArmorLv > 0 ? $"(+{auto.ArmorLv})" : "")}";
                if (u.Kind == UnitKind.Turret)
                {
                    StarCraftSpecs.GetBuildingStats(UnitKind.Turret, race, out _, out _, out _, out int gD, out int aD, out int rng, out _, out var dt);
                    string dtStr = StarCraftSpecs.GetDamageTypeKoreanName(dt);
                    lineWeapon = $"대지 {gD + auto.WeaponLv * 2} / 대공 {aD + auto.WeaponLv * 2} ({dtStr}) · 사거리 {rng / 1000.0:F1}m";
                }
                else if (u.TrainQueue.Count > 0)
                {
                    int pct = u.TrainTotalTicks > 0 ? ClampInt(u.TrainProgress * 100 / u.TrainTotalTicks, 0, 100) : 0;
                    lineWeapon = $"생산 중: {GetUnitKoreanName(u.TrainQueue[0])} {pct}% (대기 {u.TrainQueue.Count}기)";
                }
            }
            else if (u.Kind == UnitKind.Worker)
            {
                lineStat = $"크기: 소형 · 방어: {u.Armor + auto.ArmorLv} · 이속: {u.SpeedPerTickMm * 20 / 1000.0:F1}m/s";
                lineWeapon = $"근접 공격: 5 (일반) · 적재량: {u.CarryAmount}";
            }
            else
            {
                ref readonly var sp = ref StarCraftSpecs.GetSpec(u.Kind);
                int totalArm = sp.Armor + auto.ArmorLv * sp.ArmorPerUpgrade;
                int effSpd = u.SpeedPerTickMm;
                if (u.StimTicksLeft > 0) effSpd = effSpd * 135 / 100;
                if (u.EnsnareTicksLeft > 0) effSpd = effSpd * 55 / 100;
                lineStat = $"크기: {StarCraftSpecs.GetSizeKoreanName(sp.Size)} · 방어: {totalArm}{(auto.ArmorLv > 0 ? $"(+{auto.ArmorLv * sp.ArmorPerUpgrade})" : "")} · 이속: {effSpd * 20 / 1000.0:F1}m/s";

                if (u.Kind == UnitKind.SiegeTank && u.IsSieged)
                {
                    int sd = StarCraftSpecs.SiegeDamage + auto.WeaponLv * StarCraftSpecs.SiegeDamagePerUpgrade;
                    lineWeapon = $"대지: {sd} (폭발·광역) · 사거리 4.2~21.5m · 대공 불가";
                }
                else if (sp.GroundDamage > 0 || sp.AirDamage > 0)
                {
                    string gPart = sp.GroundDamage > 0
                        ? $"대지 {sp.GroundDamage + auto.WeaponLv * sp.GroundDamagePerUpgrade}({StarCraftSpecs.GetDamageTypeKoreanName(sp.GroundDamageType)})"
                        : "대지 불가";
                    string aPart = sp.AirDamage > 0
                        ? $"대공 {sp.AirDamage + auto.WeaponLv * sp.AirDamagePerUpgrade}({StarCraftSpecs.GetDamageTypeKoreanName(sp.AirDamageType)})"
                        : "대공 불가";
                    int maxR = Math.Max(sp.GroundRangeMm, sp.AirRangeMm) + (u.Kind == UnitKind.Marine && auto.WeaponLv >= 1 ? 1_400 : 0);
                    lineWeapon = $"{gPart} · {aPart} · {maxR / 1000.0:F1}m";
                }
                else if (u.Kind == UnitKind.Carrier)
                {
                    lineWeapon = "인터셉터 원격 공격 · 사거리 15.5m (지/공)";
                }
            }

            string lineGimmick = StarCraftSpecs.GetUnitGimmickSummary(u.Kind, race, u.IsSieged, u.IsBurrowed, u.MinesLeft);

            int fTitle = Math.Max(11, (int)Math.Round(12.5f * s));
            int fSub = Math.Max(9, (int)Math.Round(10.5f * s));
            int fTiny = Math.Max(9, (int)Math.Round(9.8f * s));

            float ip = 10f * s;
            float lineH = 16f * s;
            float portSz = 56f * s;
            bool hasMatrix = u.MatrixHp > 0 && u.MatrixTicksLeft > 0;
            float vitalsH = 17f * s + (hasMatrix ? 15f * s : 0f) + (u.MaxShield > 0 ? 15f * s : 0f) + (u.MaxEnergy > 0 ? 15f * s : 0f);
            float topBlockH = Math.Max(portSz, 21f * s + 4f * s + vitalsH);
            float cardW = Math.Max(310f * s, Math.Min(390f * s, _text.Measure(lineGimmick, fTiny, bold: false).Width + ip * 2 + 12f * s));
            if (lineWeapon != null)
                cardW = Math.Max(cardW, _text.Measure(lineWeapon, fSub, bold: false).Width + ip * 2 + 10f * s);
            cardW = Math.Min(400f * s, cardW);

            float cardH = ip * 2 + topBlockH + 8f * s + lineH + (lineWeapon != null ? lineH : 0f) + (!string.IsNullOrEmpty(lineGimmick) ? lineH + 3f * s : 0f);

            float offsetY = hud.TargetMode != HudTargetMode.None ? 44f : 18f;
            float bx = hud.MousePos.X + 18f;
            float by = hud.MousePos.Y + offsetY;
            if (bx + cardW > viewW - 10f) bx = hud.MousePos.X - cardW - 14f;
            if (by + cardH > viewH - 10f) by = hud.MousePos.Y - cardH - 14f;
            bx = Clamp(bx, 8f, viewW - cardW - 8f);
            by = Clamp(by, 8f, viewH - cardH - 8f);

            OpenGlViewport.GetPlayerRgb(u.OwnerId, out float pr, out float pg, out float pb);
            DrawGlassPanel(new RectangleF(bx, by, cardW, cardH), 0.04f, 0.07f, 0.12f, 0.94f, isAlly ? 0.30f : 0.96f, isAlly ? 0.80f : 0.36f, isAlly ? 1.0f : 0.38f, 0.88f);
            FillRect(bx, by, cardW, 2.5f * s, pr, pg, pb, 0.98f);

            float x = bx + ip;
            float cw = cardW - ip * 2;
            float y = by + ip;

            // 0) 회전하는 실시간 3D 유닛/건물 초상화 (Layer 1: 툴팁 카드 위에 그려짐!)
            FillRect(x, y, portSz, portSz, 0.02f, 0.04f, 0.08f, 0.95f);
            DrawRectOutline(x, y, portSz, portSz, pr, pg, pb, 0.78f, 1.2f);
            QueueUnitIcon(u.Kind, u.OwnerId, x + portSz * 0.5f, y + portSz * 0.5f, portSz - 4f * s, layer: 1, turntable: true, sourceUnitId: u.Id);

            // 1) 이름 + 상태 + 소속 (초상화 오른쪽)
            float tx = x + portSz + 9f * s;
            float tcw = cw - portSz - 9f * s;
            _text.Draw(name + tags, tx, y, fTitle, 0.96f, 0.98f, 1f, 1f, bold: true);
            _text.DrawRight(ownerTag, bx + cardW - ip, y + 1f * s, fTiny, isAlly ? 0.56f : 1f, isAlly ? 0.90f : 0.56f, isAlly ? 1f : 0.56f, 0.96f, bold: true);
            float vy = y + 21f * s;

            // 2) HP / 매트릭스 / 쉴드 / 에너지 바
            DrawTooltipBar(tx, vy, tcw, $"HP {u.Hp}/{u.MaxHp}", (float)u.Hp / Math.Max(1, u.MaxHp), 0.28f, 0.88f, 0.50f, fTiny, s);
            vy += 16f * s;
            if (hasMatrix)
            {
                DrawTooltipBar(tx, vy, tcw, $"방어막 {u.MatrixHp}/{StarCraftSpecs.MatrixShieldHp}", (float)u.MatrixHp / StarCraftSpecs.MatrixShieldHp, 0.20f, 1.0f, 0.58f, fTiny, s);
                vy += 15f * s;
            }
            if (u.MaxShield > 0)
            {
                DrawTooltipBar(tx, vy, tcw, $"쉴드 {u.Shield}/{u.MaxShield}", (float)u.Shield / Math.Max(1, u.MaxShield), 0.24f, 0.84f, 1.0f, fTiny, s);
                vy += 15f * s;
            }
            if (u.MaxEnergy > 0)
            {
                DrawTooltipBar(tx, vy, tcw, $"에너지 {u.Energy / 10}/{u.MaxEnergy / 10}", (float)u.Energy / Math.Max(1, u.MaxEnergy), 0.76f, 0.44f, 1.0f, fTiny, s);
                vy += 15f * s;
            }

            y = Math.Max(y + portSz, vy) + 4f * s;
            FillRect(x, y, cw, 1f, 0.45f, 0.56f, 0.70f, 0.28f);
            y += 5f * s;

            // 3) 스탯 · 무기 · 기믹 설명
            _text.Draw(lineStat, x, y, fSub, 0.84f, 0.90f, 0.96f, 0.96f);
            y += lineH;
            if (lineWeapon != null)
            {
                _text.Draw(lineWeapon, x, y, fSub, 0.98f, 0.86f, 0.46f, 0.98f, bold: true);
                y += lineH;
            }
            if (!string.IsNullOrEmpty(lineGimmick))
            {
                _text.Draw(lineGimmick, x, y + 1f * s, fTiny, 0.55f, 0.92f, 1.0f, 0.96f);
            }
        }

        private void DrawTooltipBar(float x, float y, float w, string label, float ratio, float r, float g, float b, int fontSz, float s)
        {
            float barX = x + 98f * s;
            float barW = Math.Max(40f * s, w - 98f * s);
            _text.Draw(label, x, y, fontSz, Math.Min(1f, r + 0.22f), Math.Min(1f, g + 0.18f), Math.Min(1f, b + 0.18f), 1f, bold: true, mono: true);
            FillRect(barX, y + 4f * s, barW, 6f * s, 0.10f, 0.14f, 0.20f, 0.95f);
            FillRect(barX, y + 4f * s, barW * Clamp(ratio, 0f, 1f), 6f * s, r, g, b, 0.96f);
        }

        #endregion

        #region 2D 프리미티브 & 헬퍼

        private void DrawButton(RectangleF r, string key, string title, string sub, bool active, bool toggleOn, bool warn, bool hover, float s)
        {
            DrawButtonBg(r, active, toggleOn, warn, hover);

            float textX = r.X + 7f * s;
            if (!string.IsNullOrEmpty(key))
            {
                float kw = DrawKeycap(r.X + 6f * s, r.Y + (r.Height - 16f * s) * 0.5f, key, s);
                textX = r.X + 6f * s + kw + 6f * s;
            }

            int fTitle = Math.Max(10, (int)Math.Round(12f * s));
            int fSub = Math.Max(9, (int)Math.Round(9.5f * s));
            if (string.IsNullOrEmpty(sub))
                _text.Draw(title, textX, r.Y + (r.Height - fTitle) * 0.5f - 1f, fTitle, 0.95f, 0.97f, 1f, 1f, bold: true);
            else
            {
                _text.Draw(title, textX, r.Y + 4f * s, fTitle, 0.95f, 0.97f, 1f, 1f, bold: true);
                _text.Draw(sub, textX, r.Y + 21f * s, fSub, 0.68f, 0.78f, 0.88f, 0.95f);
            }
        }

        private void DrawCompactSlot(RectangleF r, string key, string label, bool toggleOn, bool hover, float s, bool warn = false)
        {
            DrawButtonBg(r, false, toggleOn, warn, hover);

            int f = Math.Max(10, (int)Math.Round(10.5f * s));
            if (!string.IsNullOrEmpty(key))
            {
                DrawKeycap(r.X + 3f, r.Y + 2.5f, key, s * 0.82f);
                _text.DrawCentered(label, r.X + r.Width * 0.5f, r.Y + r.Height * 0.68f, f, 0.94f, 0.97f, 1f, 1f, bold: true);
            }
            else
            {
                _text.DrawCentered(label, r.X + r.Width * 0.5f, r.Y + r.Height * 0.5f, f, 0.94f, 0.97f, 1f, 1f, bold: true);
            }
        }

        private float DrawKeycap(float x, float y, string key, float s)
        {
            int f = Math.Max(9, (int)Math.Round(10f * s));
            float tw = _text.Measure(key, f, bold: true, mono: true).Width;
            float w = Math.Max(16f * s, tw + 6f * s);
            float h = 16f * s;
            float rad = 4.2f * s;
            FillRoundedRect(x, y + 1f, w, h, rad, 0.01f, 0.02f, 0.04f, 0.95f, 0.01f, 0.02f, 0.04f, 0.95f);
            FillRoundedRect(x, y, w, h - 1f, rad, 0.08f, 0.12f, 0.19f, 0.95f, 0.03f, 0.05f, 0.09f, 0.96f);
            DrawRoundedOutline(x + 0.5f, y + 0.5f, w - 1f, h - 2f, rad, 0.78f, 0.82f, 0.86f, 0.58f, 0.25f, 0.34f, 0.45f, 0.45f, 1f);
            _text.DrawCentered(key, x + w * 0.5f, y + (h - 1f) * 0.5f, f, 0.78f, 0.94f, 1f, 1f, bold: true, mono: true);
            return w;
        }

        /// <summary>미니어쳐 토이-블록 성형 트레이 패널: 부드러운 3중 그림자 + 입체 하단 턱 + 따뜻한 아이보리·황동 베벨 테두리 + 모서리 리벳!</summary>
        private static void DrawGlassPanel(RectangleF r, float bgR, float bgG, float bgB, float bgA, float bdR, float bdG, float bdB, float bdA)
        {
            float rad = Math.Min(12f, Math.Min(r.Width, r.Height) * 0.36f);
            // 1) 부드러운 3중 낙하 그림자
            FillRoundedRect(r.X - 3.5f, r.Y + 5.5f, r.Width + 7f, r.Height + 6f, rad + 3f, 0.01f, 0.02f, 0.04f, 0.26f, 0.01f, 0.02f, 0.04f, 0.18f);
            FillRoundedRect(r.X - 2f, r.Y + 3.5f, r.Width + 4f, r.Height + 4.5f, rad + 2f, 0.01f, 0.02f, 0.04f, 0.34f, 0.01f, 0.02f, 0.04f, 0.28f);
            // 2) 두툼한 하단 입체 플라스틱 립
            FillRoundedRect(r.X - 2f, r.Y - 1f, r.Width + 4f, r.Height + 6f, rad + 2f, 0.16f, 0.20f, 0.27f, 0.94f, 0.05f, 0.07f, 0.11f, 0.98f);
            // 3) 따뜻한 매트 슬레이트-레진 본체
            FillRoundedRect(r.X, r.Y, r.Width, r.Height, rad,
                Math.Min(1f, bgR + 0.07f), Math.Min(1f, bgG + 0.07f), Math.Min(1f, bgB + 0.05f), Math.Min(0.95f, bgA + 0.08f),
                bgR * 0.72f, bgG * 0.74f, bgB * 0.80f, Math.Min(0.97f, bgA + 0.12f));
            // 4) 따뜻한 상단 광택 → 하단 슬레이트 음영 베벨 테두리
            float topR = Math.Min(1f, bdR * 0.45f + 0.52f);
            float topG = Math.Min(1f, bdG * 0.45f + 0.48f);
            float topB = Math.Min(1f, bdB * 0.40f + 0.42f);
            DrawRoundedOutline(r.X - 1f, r.Y - 1f, r.Width + 2f, r.Height + 2f, rad + 1f,
                topR, topG, topB, Math.Max(0.75f, bdA),
                0.14f, 0.18f, 0.26f, 0.92f, 2.4f);
            DrawRoundedOutline(r.X + 0.5f, r.Y + 0.5f, r.Width - 1f, r.Height - 1f, Math.Max(2f, rad - 1f),
                1.0f, 0.97f, 0.90f, 0.34f,
                0.05f, 0.08f, 0.12f, 0.18f, 1.0f);
            // 5) 모서리 미니 황동 리벳 4개
            if (r.Width >= 50f && r.Height >= 28f)
            {
                float ro = 6.5f;
                float[] rx = { r.X + ro, r.Right - ro, r.X + ro, r.Right - ro };
                float[] ry = { r.Y + ro, r.Y + ro, r.Bottom - ro, r.Bottom - ro };
                for (int i = 0; i < 4; i++)
                {
                    DrawDisc2D(rx[i], ry[i], 2.0f, 0.92f, 0.78f, 0.46f, 0.65f);
                    DrawDisc2D(rx[i] - 0.5f, ry[i] - 0.6f, 0.85f, 1.0f, 0.98f, 0.92f, 0.78f);
                }
            }
        }

        private static void FillRect(float x, float y, float w, float h, float r, float g, float b, float a)
        {
            GlNative.glColor4f(r, g, b, a);
            GlNative.glBegin(GlNative.GL_QUADS);
            GlNative.glVertex2f(x, y); GlNative.glVertex2f(x + w, y); GlNative.glVertex2f(x + w, y + h); GlNative.glVertex2f(x, y + h);
            GlNative.glEnd();
        }

        private static void DrawRectOutline(float x, float y, float w, float h, float r, float g, float b, float a, float lw)
        {
            GlNative.glLineWidth(lw);
            GlNative.glColor4f(r, g, b, a);
            GlNative.glBegin(GlNative.GL_LINE_LOOP);
            GlNative.glVertex2f(x + 0.5f, y + 0.5f); GlNative.glVertex2f(x + w - 0.5f, y + 0.5f);
            GlNative.glVertex2f(x + w - 0.5f, y + h - 0.5f); GlNative.glVertex2f(x + 0.5f, y + h - 0.5f);
            GlNative.glEnd();
        }

        private static void DrawDisc2D(float cx, float cy, float rad, float r, float g, float b, float a)
        {
            const int segs = 18;
            GlNative.glColor4f(r, g, b, a);
            GlNative.glBegin(GlNative.GL_TRIANGLE_FAN);
            GlNative.glVertex2f(cx, cy);
            for (int i = 0; i <= segs; i++)
            {
                double ang = i * (Math.PI * 2.0 / segs);
                GlNative.glVertex2f(cx + (float)Math.Cos(ang) * rad, cy + (float)Math.Sin(ang) * rad);
            }
            GlNative.glEnd();
        }

        private static void DrawCircleOutline2D(float cx, float cy, float rad, float r, float g, float b, float a, float lw)
        {
            const int segs = 18;
            GlNative.glLineWidth(lw);
            GlNative.glColor4f(r, g, b, a);
            GlNative.glBegin(GlNative.GL_LINE_LOOP);
            for (int i = 0; i < segs; i++)
            {
                double ang = i * (Math.PI * 2.0 / segs);
                GlNative.glVertex2f(cx + (float)Math.Cos(ang) * rad, cy + (float)Math.Sin(ang) * rad);
            }
            GlNative.glEnd();
        }

        private void AddHit(RectangleF r, HudActionKind action, int param)
            => _hits.Add(new HudHitRegion { Bounds = r, Action = action, Param = param });

        private static int GetActiveCombatTrainPct(PlaytestRtsSystem rts, int ownerId, out UnitKind kind)
        {
            kind = UnitKind.Infantry;
            int maxPct = 0;
            for (int i = 0; i < rts.Units.Count; i++)
            {
                var u = rts.Units[i];
                if (u.OwnerId != ownerId || u.Hp <= 0 || u.IsUnderConstruction || u.TrainQueue.Count == 0 || u.TrainTotalTicks <= 0) continue;
                var qk = u.TrainQueue[0];
                if (!PlaytestRtsSystem.IsCombatUnit(qk)) continue;
                int pct = ClampInt(u.TrainProgress * 100 / u.TrainTotalTicks, 0, 100);
                if (pct >= maxPct) { maxPct = pct; kind = qk; }
            }
            return maxPct;
        }

        private static bool HasCompletedProducerFor(PlaytestRtsSystem rts, int ownerId, UnitKind unitKind)
            => rts.CountUnitsOfKind(ownerId, PlaytestRtsSystem.GetProducerBuilding(unitKind), completedOnly: true) > 0;

        public static string GetUnitKoreanName(UnitKind kind)
        {
            if (StarCraftSpecs.HasCombatSpec(kind)) return StarCraftSpecs.GetSpec(kind).FullName;
            if (kind == UnitKind.Worker) return "일꾼";
            return kind.ToString();
        }

        public static string GetBuildingKoreanName(UnitKind kind, RaceKind race = RaceKind.Terran)
            => StarCraftSpecs.GetBuildingName(kind, race);

        public static string GetResearchKoreanName(ResearchKind kind)
        {
            switch (kind)
            {
                case ResearchKind.Weapon: return "전투 화력";
                case ResearchKind.Armor: return "장갑 강화";
                case ResearchKind.GatherSpeed: return "채집 효율";
                case ResearchKind.ProductionSpeed: return "생산 가속";
                default: return kind.ToString();
            }
        }

        private static float Clamp(float v, float min, float max) => v < min ? min : (v > max ? max : v);
        private static int ClampInt(int v, int min, int max) => v < min ? min : (v > max ? max : v);

        public void ReleaseGlResources()
        {
            _text.ReleaseGlResources();
            if (_minimapTerrainTex != 0) { _texTmp[0] = _minimapTerrainTex; GlNative.glDeleteTextures(1, _texTmp); _minimapTerrainTex = 0; }
            _cachedMiniTerrainRev = -1;
            if (_minimapFogTex != 0) { _texTmp[0] = _minimapFogTex; GlNative.glDeleteTextures(1, _texTmp); _minimapFogTex = 0; }
            _cachedMiniFogRev = -1;
            _cachedMiniFogPlayer = -1;
        }

        public void Dispose() { ReleaseGlResources(); _text.Dispose(); }

        #endregion
    }
}
