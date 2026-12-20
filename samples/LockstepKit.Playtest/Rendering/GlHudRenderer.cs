using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace LockstepKit.Playtest.Rendering
{
    public enum HudControlPreset : byte
    {
        CommandFirst = 0, // QWER/ASDF/ZXCV + G/B/T
        WasdCamera = 1,   // WASD 카메라, RTYU/FGHJ/ZXCV + F1~F4
    }

    public enum HudCentralTab : byte
    {
        Combat = 0,
        Prod = 1,
        Build = 2,
        Research = 3,
        Building = 4,
    }

    public enum HudTargetMode : byte
    {
        None = 0,
        Move = 1,
        AttackMove = 2,
        Attack = 3,
        Patrol = 4,
        Rally = 5,
        Build = 6,
        Demolish = 7,
    }

    public enum HudActionKind : byte
    {
        None = 0,
        BlockOnly = 1,
        Minimap = 2,
        SwitchTab = 3,          // Param = (int)HudCentralTab
        SelectBucket = 4,       // Param = 0:All, 1:Infantry, 2:Ranger, 3:Heavy
        SelectGroup = 5,        // Param = 0..3 (keys 4..7)
        SaveGroup = 6,          // Param = 0..3
        FilterUnitKind = 7,     // Param = (int)UnitKind
        DeckCell = 8,           // Param = 0..11
        DeckCellAlt = 9,        // Param = 0..11 (e.g. unit swap)
        CycleStance = 10,
        ToggleQueue = 11,
        ApplyProdPreset = 12,   // Param = 0:Balanced, 1:BioRush, 2:MechHeavy
        SetBuildCat = 13,       // Param = 0:All, 1:Prod, 2:Def/Tech
        ToggleMonitor = 14,
        InspectBuilding = 15,   // Param = buildingId
        CameraFocusSquad = 16,
        CameraHome = 17,
        CameraRotLeft = 18,
        CameraRotRight = 19,
        CancelOrReturn = 20,
        ToggleSessionPopup = 21,
        SetPreset = 22,         // Param = 0:CommandFirst, 1:WasdCamera
        ToggleAutoReturn = 23,
        ToggleSpeed = 24,
        TogglePause = 25,
        StartReplay = 26,
        ToggleFlowField = 27,
        ToggleView = 28,
        ToggleP1Ai = 29,
        ToggleP2Ai = 30,
        StartAiVsAi = 31,
        StartNewMatch = 32,
        ToggleNetAi = 33,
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
        public HudCentralTab CentralTab = HudCentralTab.Combat;
        public HudTargetMode TargetMode = HudTargetMode.None;
        public UnitKind? BuildPlacementKind;
        public int BuildCat; // 0=전체, 1=생산, 2=확장·방어
        public int SelectedBuildingId = -1;
        public UnitStance CurrentStance = UnitStance.Aggressive;
        public bool FormationSpread = true;
        public bool QueueMode;
        public bool MonitorCollapsed;
        public bool SessionPopupOpen;
        public bool AutoReturnEnabled = true;
        public float AutoReturnTimer;
        public Point MousePos;
        public bool[] HasGroup = new bool[4];

        // 세션 상태
        public int ControlledPlayerId = 1;
        public int CurrentTick;
        public int SpeedMultiplier = 1;
        public bool IsPaused;
        public bool ShowFlowField;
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
        public string ToastText;
        public float ToastTimer;

        public static readonly string[] GridKeysCmd = { "Q", "W", "E", "R", "A", "S", "D", "F", "Z", "X", "C", "V" };
        public static readonly string[] GridKeysWasd = { "R", "T", "Y", "U", "F", "G", "H", "J", "Z", "X", "C", "V" };

        public string GetGridKey(int idx)
        {
            if (idx < 0 || idx >= 12) return "";
            return Preset == HudControlPreset.WasdCamera ? GridKeysWasd[idx] : GridKeysCmd[idx];
        }

        public string GetTabKey(HudCentralTab tab)
        {
            if (Preset == HudControlPreset.WasdCamera)
            {
                switch (tab)
                {
                    case HudCentralTab.Combat: return "F1";
                    case HudCentralTab.Prod: return "F2";
                    case HudCentralTab.Build: return "F3";
                    case HudCentralTab.Research: return "F4";
                    default: return "F1";
                }
            }
            switch (tab)
            {
                case HudCentralTab.Combat: return "F1";
                case HudCentralTab.Prod: return "G";
                case HudCentralTab.Build: return "B";
                case HudCentralTab.Research: return "T";
                default: return "F1";
            }
        }
    }

    /// <summary>
    /// v3.1 RTS UI 확정안을 순수 OpenGL 2D 오소그래픽으로 렌더링하고 히트테스트를 제공하는 HUD 엔진.
    /// - 상단 초슬림 텔레메트리 필 + 우상단 [F12] 세션·프리셋 팝업
    /// - 좌하단 전술 허브 (실시간 OpenGL 미니맵 + 역할군/4편대 스트립)
    /// - 하단 중앙 통합 커맨드 덱 (전투/생산/건설/연구 4탭 + 건물 좌클릭 인스펙터)
    /// - 우측 동적 진행 모니터 (레이아웃 점프 0% 순서: 경제 → 연구 → 생산 → 건설(맨아래·묶음))
    /// - 우하단 카메라 미니바 + 커서 추종 모드 배지
    /// </summary>
    internal sealed class GlHudRenderer : IDisposable
    {
        private readonly GlTextCache _text = new GlTextCache();
        private readonly List<HudHitRegion> _hits = new List<HudHitRegion>(96);
        private RectangleF _minimapRect;
        private uint _minimapTerrainTex;
        private int _cachedMiniTerrainRev = -1;
        private readonly uint[] _texTmp = new uint[1];

        public RectangleF MinimapRect => _minimapRect;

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

            if (rts != null && rts.Terrain != null && rts.Terrain.Revision != _cachedMiniTerrainRev)
                RebuildMinimapTerrainTexture(rts.Terrain);

            float scale = Clamp(Math.Min(viewW / 1440f, viewH / 860f), 0.78f, 1.12f);
            float pad = (float)Math.Round(12f * scale);

            // 1) 상단 중앙 초슬림 텔레메트리 필 + 우상단 [F12] 메뉴
            DrawTopTelemetryAndMenu(viewW, rts, hud, scale, pad);

            // 1-b) 연결 대기 / 승패 배너 & 토스트
            if (!string.IsNullOrEmpty(hud.BannerText))
                DrawBanner(viewW, hud.BannerText, scale, pad);
            if (!string.IsNullOrEmpty(hud.ToastText) && hud.ToastTimer > 0f)
                DrawToast(pad, pad + 44f * scale, hud.ToastText, scale);

            if (rts != null)
            {
                // 2) 좌하단 전술 허브 (미니맵 + 병종/편대 4~7)
                DrawLeftTacticalHub(viewH, rts, selectedIds, hud, camX, camZ, camDist, scale, pad);

                // 3) 하단 중앙 통합 커맨드 덱 (4탭 + 건물 인스펙터)
                DrawCentralCommandDeck(viewW, viewH, rts, selectedIds, hud, scale, pad);

                // 4) 우측 동적 진행 모니터 (경제 → 연구 → 생산 → 건설)
                DrawRightProgressMonitor(viewW, rts, hud, scale, pad);

                // 5) 우하단 카메라 미니바
                DrawBottomRightCameraBar(viewW, viewH, hud, scale, pad);
            }

            // 6) 세션 · 조작 프리셋 팝업 (F12)
            if (hud.SessionPopupOpen)
                DrawSessionPopup(viewW, viewH, hud, scale);

            // 7) 커서 추종 미니 모드 배지 (비전투 탭 / 타겟 모드 시)
            if (!hud.SessionPopupOpen)
                DrawCursorModeBadge(viewW, viewH, hud, scale);
        }

        #region ① 상단 텔레메트리 필 & 우상단 메뉴

        private void DrawTopTelemetryAndMenu(int viewW, PlaytestRtsSystem rts, GlHudState hud, float s, float pad)
        {
            int me = hud.ControlledPlayerId;
            int resA = rts != null ? rts.GetResourceA(me) : 0;
            int resB = rts != null ? rts.GetResourceB(me) : 0;
            int totalUnits = rts != null ? rts.CountUnits(me) : 0;
            int workers = rts != null ? rts.CountUnitsOfKind(me, UnitKind.Worker) : 0;
            int combat = Math.Max(0, totalUnits - workers);
            int secTotal = hud.CurrentTick / 20;
            string timeText = $"{secTotal / 60:00}:{secTotal % 60:00}";

            float pillW = Math.Min(viewW - 260f * s, 510f * s);
            float pillH = 36f * s;
            float pillX = (viewW - pillW) * 0.5f;
            float pillY = pad;
            var pillRect = new RectangleF(pillX, pillY, pillW, pillH);

            DrawGlassPanel(pillRect, 0.055f, 0.085f, 0.135f, 0.84f, 0.55f, 0.65f, 0.78f, 0.30f);
            AddHit(pillRect, HudActionKind.BlockOnly, 0);

            int fMain = Math.Max(11, (int)Math.Round(13f * s));
            int fSub = Math.Max(10, (int)Math.Round(11f * s));
            float cy = pillY + pillH * 0.5f;

            // 자원 A
            float x = pillX + 14f * s;
            FillRect(x, cy - 4f * s, 8f * s, 8f * s, 0.18f, 0.86f, 0.96f, 1f);
            x += 12f * s;
            _text.Draw($"A {resA}", x, cy - fMain * 0.55f, fMain, 0.72f, 0.95f, 1.0f, 1f, bold: true, mono: true);

            // 자원 B
            x = pillX + pillW * 0.25f;
            FillRect(x, cy - 4f * s, 8f * s, 8f * s, 0.20f, 0.90f, 0.58f, 1f);
            x += 12f * s;
            _text.Draw($"B {resB}", x, cy - fMain * 0.55f, fMain, 0.66f, 0.98f, 0.78f, 1f, bold: true, mono: true);

            // 인구
            x = pillX + pillW * 0.50f;
            string popTxt = $"전투 {combat} · 일꾼 {workers}/24 · 총 {totalUnits}/64";
            _text.Draw(popTxt, x - 12f * s, cy - fSub * 0.55f, fSub, 0.88f, 0.92f, 0.97f, 1f, bold: false);

            // 시간
            string modePrefix = hud.IsReplay ? "RP " : "";
            _text.DrawRight($"{modePrefix}{timeText}", pillRect.Right - 14f * s, cy - fMain * 0.55f, fMain, 0.85f, 0.90f, 0.96f, 0.95f, bold: true, mono: true);

            // 우상단 [F12] 메뉴 버튼
            float menuW = 104f * s;
            float menuH = 34f * s;
            var menuRect = new RectangleF(viewW - pad - menuW, pad, menuW, menuH);
            bool menuHover = menuRect.Contains(hud.MousePos.X, hud.MousePos.Y);
            DrawButton(menuRect, "F12", "메뉴", null, hud.SessionPopupOpen, false, !hud.SyncOk, menuHover, s);
            // SYNC 상태 점
            float dotR = hud.SyncOk ? 0.28f : 0.96f;
            float dotG = hud.SyncOk ? 0.88f : 0.30f;
            float dotB = hud.SyncOk ? 0.50f : 0.30f;
            FillRect(menuRect.Right - 11f * s, menuRect.Y + menuH * 0.5f - 3.5f * s, 7f * s, 7f * s, dotR, dotG, dotB, 1f);
            AddHit(menuRect, HudActionKind.ToggleSessionPopup, 0);

            // 배속 / 정지 / FF 활성 시 메뉴 왼쪽에 미니 상태 배지
            if (hud.IsPaused || hud.SpeedMultiplier > 1 || hud.ShowFlowField || hud.IsReplay)
            {
                string tag = "";
                if (hud.IsReplay) tag += "REPLAY ";
                if (hud.IsPaused) tag += "일시정지 ";
                if (hud.SpeedMultiplier > 1) tag += $"{hud.SpeedMultiplier}x ";
                if (hud.ShowFlowField) tag += "FF";
                tag = tag.Trim();
                float bw = Math.Max(54f * s, _text.Measure(tag, fSub, bold: true, mono: true).Width + 16f * s);
                var bRect = new RectangleF(menuRect.X - bw - 8f * s, pad, bw, menuH);
                DrawGlassPanel(bRect, 0.24f, 0.16f, 0.05f, 0.86f, 0.98f, 0.74f, 0.18f, 0.75f);
                _text.DrawCentered(tag, bRect.X + bRect.Width * 0.5f, bRect.Y + bRect.Height * 0.5f, fSub, 1f, 0.88f, 0.45f, 1f, bold: true, mono: true);
                AddHit(bRect, HudActionKind.ToggleSessionPopup, 0);
            }
        }

        private void DrawBanner(int viewW, string text, float s, float pad)
        {
            int f = Math.Max(12, (int)Math.Round(14f * s));
            float bw = Math.Min(viewW - 40f, Math.Max(340f * s, _text.Measure(text, f, bold: true).Width + 36f * s));
            float bh = 36f * s;
            var r = new RectangleF((viewW - bw) * 0.5f, pad + 44f * s, bw, bh);
            DrawGlassPanel(r, 0.12f, 0.16f, 0.25f, 0.90f, 0.98f, 0.80f, 0.22f, 0.85f);
            _text.DrawCentered(text, r.X + r.Width * 0.5f, r.Y + r.Height * 0.5f, f, 1.0f, 0.88f, 0.32f, 1f, bold: true);
        }

        private void DrawToast(float x, float y, string text, float s)
        {
            int f = Math.Max(11, (int)Math.Round(12f * s));
            float tw = Math.Max(160f * s, _text.Measure(text, f, bold: true).Width + 24f * s);
            float th = 28f * s;
            var r = new RectangleF(x, y, tw, th);
            DrawGlassPanel(r, 0.09f, 0.14f, 0.22f, 0.86f, 0.30f, 0.74f, 0.96f, 0.65f);
            _text.Draw(text, r.X + 10f * s, r.Y + (th - f) * 0.5f - 1f, f, 0.86f, 0.95f, 1f, 1f, bold: true);
        }

        #endregion

        #region ② 좌하단 전술 허브 (미니맵 + 병종/편대)

        private void DrawLeftTacticalHub(
            int viewH,
            PlaytestRtsSystem rts,
            HashSet<int> selectedIds,
            GlHudState hud,
            float camX,
            float camZ,
            float camDist,
            float s,
            float pad)
        {
            float hubW = (float)Math.Round(256f * s);
            float mapH = (float)Math.Round(148f * s);
            float row1H = (float)Math.Round(42f * s);
            float row2H = (float)Math.Round(34f * s);
            float gap = (float)Math.Round(5f * s);
            float innerPad = (float)Math.Round(8f * s);
            float hubH = innerPad * 2 + mapH + gap + row1H + gap + row2H;

            var hubRect = new RectangleF(pad, viewH - pad - hubH, hubW, hubH);
            DrawGlassPanel(hubRect, 0.055f, 0.085f, 0.135f, 0.84f, 0.55f, 0.65f, 0.78f, 0.30f);
            AddHit(hubRect, HudActionKind.BlockOnly, 0);

            // 미니맵
            _minimapRect = new RectangleF(hubRect.X + innerPad, hubRect.Y + innerPad, hubW - innerPad * 2, mapH);
            DrawMinimap(_minimapRect, rts, selectedIds, hud.ControlledPlayerId, camX, camZ, camDist);
            AddHit(_minimapRect, HudActionKind.Minimap, 0);

            int me = hud.ControlledPlayerId;
            int cntInf = rts.CountUnitsOfKind(me, UnitKind.Infantry);
            int cntRng = rts.CountUnitsOfKind(me, UnitKind.Ranger);
            int cntHvy = rts.CountUnitsOfKind(me, UnitKind.Heavy);
            int cntAll = cntInf + cntRng + cntHvy;

            float bx0 = hubRect.X + innerPad;
            float bw = (hubW - innerPad * 2 - gap * 3) / 4f;
            float row1Y = _minimapRect.Bottom + gap;

            string[] rKeys = { "`", "1", "2", "3" };
            string[] rNames = { "전체", "보병", "원거리", "전차" };
            string[] rCnts = { cntAll.ToString(), cntInf.ToString(), cntRng.ToString(), cntHvy.ToString() };
            for (int i = 0; i < 4; i++)
            {
                var r = new RectangleF(bx0 + i * (bw + gap), row1Y, bw, row1H);
                bool hover = r.Contains(hud.MousePos.X, hud.MousePos.Y);
                DrawCompactSlotButton(r, rKeys[i], rNames[i], rCnts[i], false, hover, s);
                AddHit(r, HudActionKind.SelectBucket, i);
            }

            // 2행: 대칭형 사용자 편대 4슬롯 (4, 5, 6, 7) + 우상단 '+' 등록 버튼
            float row2Y = row1Y + row1H + gap;
            for (int i = 0; i < 4; i++)
            {
                var r = new RectangleF(bx0 + i * (bw + gap), row2Y, bw, row2H);
                bool hover = r.Contains(hud.MousePos.X, hud.MousePos.Y);
                bool has = hud.HasGroup[i];
                DrawCompactSlotButton(r, (4 + i).ToString(), $"편대{i + 1}", null, has, hover, s);
                AddHit(r, HudActionKind.SelectGroup, i);

                float plusSz = (float)Math.Round(14f * s);
                var plusR = new RectangleF(r.Right - plusSz - 2f, r.Y + 2f, plusSz, plusSz);
                bool pHover = plusR.Contains(hud.MousePos.X, hud.MousePos.Y);
                FillRect(plusR.X, plusR.Y, plusR.Width, plusR.Height, pHover ? 0.14f : 0.04f, pHover ? 0.55f : 0.08f, pHover ? 0.85f : 0.15f, 0.92f);
                _text.DrawCentered("+", plusR.X + plusR.Width * 0.5f, plusR.Y + plusR.Height * 0.5f, Math.Max(9, (int)Math.Round(10f * s)), 0.72f, 0.92f, 1f, 1f, bold: true, mono: true);
                AddHit(plusR, HudActionKind.SaveGroup, i);
            }
        }

        private void DrawMinimap(RectangleF rect, PlaytestRtsSystem rts, HashSet<int> selectedIds, int myPlayerId, float camX, float camZ, float camDist)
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

            // 자원 노드
            for (int i = 0; i < rts.ResourceNodes.Count; i++)
            {
                var n = rts.ResourceNodes[i];
                if (n.Remaining <= 0) continue;
                float mx = rect.X + n.Xmm * invW * rect.Width;
                float my = rect.Y + n.Ymm * invH * rect.Height;
                if (n.Type == ResourceType.TypeB)
                    FillRect(mx - 1.5f, my - 1.5f, 3f, 3f, 0.22f, 0.92f, 0.56f, 0.95f);
                else
                    FillRect(mx - 1.5f, my - 1.5f, 3f, 3f, 0.20f, 0.85f, 0.98f, 0.95f);
            }

            // 집결지 표시
            var auto = rts.GetPlayerAuto(myPlayerId);
            if (auto.HasRally)
            {
                float rx = rect.X + auto.RallyXmm * invW * rect.Width;
                float ry = rect.Y + auto.RallyYmm * invH * rect.Height;
                DrawRectOutline(rx - 3.5f, ry - 3.5f, 7f, 7f, 0.25f, 0.82f, 1.0f, 0.95f, 1.5f);
            }

            // 유닛 & 건물
            for (int i = 0; i < rts.Units.Count; i++)
            {
                var u = rts.Units[i];
                if (u.Hp <= 0) continue;
                float mx = rect.X + u.Xmm * invW * rect.Width;
                float my = rect.Y + u.Ymm * invH * rect.Height;
                bool isBldg = PlaytestRtsSystem.IsBuilding(u.Kind);
                float sz = isBldg ? 5f : 3f;

                if (u.OwnerId == myPlayerId)
                {
                    if (selectedIds != null && selectedIds.Contains(u.Id))
                        FillRect(mx - sz * 0.5f, my - sz * 0.5f, sz, sz, 0.32f, 0.98f, 0.52f, 1f);
                    else if (u.Kind == UnitKind.Worker)
                        FillRect(mx - 1.2f, my - 1.2f, 2.4f, 2.4f, 0.98f, 0.82f, 0.22f, 0.95f);
                    else
                        FillRect(mx - sz * 0.5f, my - sz * 0.5f, sz, sz, 0.28f, 0.68f, 1.0f, 0.98f);
                }
                else
                {
                    FillRect(mx - sz * 0.5f, my - sz * 0.5f, sz, sz, 0.96f, 0.30f, 0.30f, 0.95f);
                }
            }

            // 현재 카메라 시야 박스
            float viewSpanX = Clamp(camDist * 0.95f / TerrainMap.Width, 0.08f, 0.96f) * rect.Width;
            float viewSpanY = Clamp(camDist * 0.72f / TerrainMap.Height, 0.08f, 0.96f) * rect.Height;
            float cx = rect.X + (camX / TerrainMap.Width) * rect.Width;
            float cy = rect.Y + (camZ / TerrainMap.Height) * rect.Height;
            DrawRectOutline(
                Clamp(cx - viewSpanX * 0.5f, rect.X, rect.Right - viewSpanX),
                Clamp(cy - viewSpanY * 0.5f, rect.Y, rect.Bottom - viewSpanY),
                viewSpanX, viewSpanY, 1f, 1f, 1f, 0.72f, 1.2f);

            DrawRectOutline(rect.X, rect.Y, rect.Width, rect.Height, 0.45f, 0.56f, 0.68f, 0.55f, 1f);
        }

        private void RebuildMinimapTerrainTexture(TerrainMap terrain)
        {
            _cachedMiniTerrainRev = terrain.Revision;
            if (_minimapTerrainTex != 0)
            {
                _texTmp[0] = _minimapTerrainTex;
                GlNative.glDeleteTextures(1, _texTmp);
                _minimapTerrainTex = 0;
            }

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
                    rgba[off + 0] = b;
                    rgba[off + 1] = g;
                    rgba[off + 2] = r;
                    rgba[off + 3] = 255;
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
            finally
            {
                handle.Free();
            }
        }

        #endregion

        #region ③ 하단 중앙 통합 커맨드 덱 (4탭 + 건물 인스펙터)

        private void DrawCentralCommandDeck(
            int viewW,
            int viewH,
            PlaytestRtsSystem rts,
            HashSet<int> selectedIds,
            GlHudState hud,
            float s,
            float pad)
        {
            float maxDeckW = viewW - (256f * s + 256f * s + pad * 4f + 16f);
            float deckW = Clamp(560f * s, 430f, Math.Max(430f, maxDeckW));
            float innerPad = (float)Math.Round(8f * s);
            float gap = (float)Math.Round(5f * s);
            float tabH = (float)Math.Round(28f * s);
            float subH = (float)Math.Round(22f * s);
            float cellH = (float)Math.Round(39f * s);
            float deckH = innerPad * 2 + tabH + gap + subH + gap + cellH * 3 + gap * 2;

            var deckRect = new RectangleF((viewW - deckW) * 0.5f, viewH - pad - deckH, deckW, deckH);

            // 탭별 시그니처 포인트 테두리 컬러
            float br, bg, bb;
            switch (hud.CentralTab)
            {
                case HudCentralTab.Prod: br = 0.22f; bg = 0.85f; bb = 0.58f; break;
                case HudCentralTab.Build: br = 0.98f; bg = 0.72f; bb = 0.18f; break;
                case HudCentralTab.Research: br = 0.75f; bg = 0.52f; bb = 0.98f; break;
                case HudCentralTab.Building: br = 0.96f; bg = 0.44f; bb = 0.72f; break;
                default: br = 0.24f; bg = 0.74f; bb = 0.98f; break;
            }
            DrawGlassPanel(deckRect, 0.055f, 0.085f, 0.135f, 0.86f, br, bg, bb, 0.65f);
            AddHit(deckRect, HudActionKind.BlockOnly, 0);

            // 1) 상단 4개 통합 탭 스트립
            float x0 = deckRect.X + innerPad;
            float contentW = deckW - innerPad * 2;
            float tabW = (contentW - gap * 3) / 4f;
            float tabY = deckRect.Y + innerPad;

            HudCentralTab[] tabs = { HudCentralTab.Combat, HudCentralTab.Prod, HudCentralTab.Build, HudCentralTab.Research };
            string[] tabLabels = { "전투 명령", "생산 · 채집", "건설", "연구" };
            for (int i = 0; i < 4; i++)
            {
                var tr = new RectangleF(x0 + i * (tabW + gap), tabY, tabW, tabH);
                bool active = hud.CentralTab == tabs[i];
                bool hover = tr.Contains(hud.MousePos.X, hud.MousePos.Y);
                DrawTabPill(tr, hud.GetTabKey(tabs[i]), tabLabels[i], tabs[i], active, hover, s);
                AddHit(tr, HudActionKind.SwitchTab, (int)tabs[i]);
            }

            float subY = tabY + tabH + gap;
            var subRect = new RectangleF(x0, subY, contentW, subH);
            float gridY = subY + subH + gap;
            float cellW = (contentW - gap * 3) / 4f;

            if (hud.CentralTab == HudCentralTab.Building)
            {
                DrawBuildingInspectorDeck(subRect, x0, gridY, cellW, cellH, gap, rts, hud, s);
            }
            else if (hud.CentralTab == HudCentralTab.Combat)
            {
                DrawCombatDeck(subRect, x0, gridY, cellW, cellH, gap, rts, selectedIds, hud, s);
            }
            else if (hud.CentralTab == HudCentralTab.Prod)
            {
                DrawProdDeck(subRect, x0, gridY, cellW, cellH, gap, rts, hud, s);
            }
            else if (hud.CentralTab == HudCentralTab.Build)
            {
                DrawBuildDeck(subRect, x0, gridY, cellW, cellH, gap, rts, hud, s);
            }
            else if (hud.CentralTab == HudCentralTab.Research)
            {
                DrawResearchDeck(subRect, x0, gridY, cellW, cellH, gap, rts, hud, s);
            }
        }

        private void DrawCombatDeck(RectangleF subRect, float x0, float gridY, float cellW, float cellH, float gap, PlaytestRtsSystem rts, HashSet<int> selectedIds, GlHudState hud, float s)
        {
            int me = hud.ControlledPlayerId;
            int fSub = Math.Max(10, (int)Math.Round(11f * s));

            // 좌측: Tab + 동적 병종 필터 칩
            float cx = subRect.X;
            DrawKeycap(cx, subRect.Y + 3f, "Tab", s);
            cx += 30f * s;

            UnitKind[] combatKinds = { UnitKind.Infantry, UnitKind.Ranger, UnitKind.Heavy };
            string[] kindNames = { "보병", "원거리", "전차" };
            for (int i = 0; i < combatKinds.Length; i++)
            {
                int cnt = rts.CountUnitsOfKind(me, combatKinds[i]);
                if (cnt <= 0) continue;
                string txt = $"{kindNames[i]} {cnt}";
                float cw = _text.Measure(txt, fSub, bold: true).Width + 14f * s;
                var cr = new RectangleF(cx, subRect.Y + 1f, cw, subRect.Height - 2f);
                bool hover = cr.Contains(hud.MousePos.X, hud.MousePos.Y);
                FillRect(cr.X, cr.Y, cr.Width, cr.Height, hover ? 0.16f : 0.10f, hover ? 0.30f : 0.16f, hover ? 0.45f : 0.25f, 0.9f);
                DrawRectOutline(cr.X, cr.Y, cr.Width, cr.Height, 0.30f, 0.65f, 0.92f, 0.55f, 1f);
                _text.DrawCentered(txt, cr.X + cr.Width * 0.5f, cr.Y + cr.Height * 0.5f, fSub, 0.85f, 0.95f, 1f, 1f, bold: true);
                AddHit(cr, HudActionKind.FilterUnitKind, (int)combatKinds[i]);
                cx += cw + 4f * s;
            }

            // 우측: 교전 태세 + 예약 모드 칩
            string stanceTxt = hud.CurrentStance == UnitStance.Aggressive ? "태세:공격" : (hud.CurrentStance == UnitStance.Defensive ? "태세:방어" : "태세:비공격");
            float stW = _text.Measure(stanceTxt, fSub, bold: true).Width + 14f * s;
            var stR = new RectangleF(subRect.Right - stW, subRect.Y + 1f, stW, subRect.Height - 2f);
            FillRect(stR.X, stR.Y, stR.Width, stR.Height, 0.08f, 0.18f, 0.22f, 0.9f);
            DrawRectOutline(stR.X, stR.Y, stR.Width, stR.Height, 0.28f, 0.80f, 0.58f, 0.55f, 1f);
            _text.DrawCentered(stanceTxt, stR.X + stR.Width * 0.5f, stR.Y + stR.Height * 0.5f, fSub, 0.68f, 0.98f, 0.78f, 1f, bold: true);
            AddHit(stR, HudActionKind.CycleStance, 0);

            string[] labels =
            {
                "이동", "공격이동", "집중공격", "순찰",
                "위치사수", "정지", "후퇴", hud.FormationSpread ? "대형:산개" : "대형:전열",
                "긴급회복", "산개전개", "전열정렬", "태세전환"
            };
            string[] subs =
            {
                "위치 클릭", "이동+교전", "적 지정", "왕복 경계",
                "고정 사격", "명령 중단", "본진 이탈", "산개↔전열",
                "40A 회복", "방사 분산", "진형 정렬", stanceTxt
            };
            bool[] actives =
            {
                hud.TargetMode == HudTargetMode.Move,
                hud.TargetMode == HudTargetMode.AttackMove,
                hud.TargetMode == HudTargetMode.Attack,
                hud.TargetMode == HudTargetMode.Patrol,
                false, false, false, false,
                false, false, false, false
            };

            for (int i = 0; i < 12; i++)
            {
                int r = i / 4, c = i % 4;
                var rect = new RectangleF(x0 + c * (cellW + gap), gridY + r * (cellH + gap), cellW, cellH);
                bool hover = rect.Contains(hud.MousePos.X, hud.MousePos.Y);
                DrawButton(rect, hud.GetGridKey(i), labels[i], subs[i], actives[i], false, false, hover, s);
                AddHit(rect, HudActionKind.DeckCell, i);
            }
        }

        private void DrawProdDeck(RectangleF subRect, float x0, float gridY, float cellW, float cellH, float gap, PlaytestRtsSystem rts, GlHudState hud, float s)
        {
            var auto = rts.GetPlayerAuto(hud.ControlledPlayerId);
            int fSub = Math.Max(10, (int)Math.Round(11f * s));

            float cx = subRect.X;
            DrawKeycap(cx, subRect.Y + 3f, "Tab", s);
            cx += 30f * s;
            string[] presets = { "균형", "보병돌격", "기갑화력" };
            for (int i = 0; i < presets.Length; i++)
            {
                float pw = _text.Measure(presets[i], fSub, bold: true).Width + 14f * s;
                var pr = new RectangleF(cx, subRect.Y + 1f, pw, subRect.Height - 2f);
                FillRect(pr.X, pr.Y, pr.Width, pr.Height, 0.10f, 0.18f, 0.24f, 0.9f);
                DrawRectOutline(pr.X, pr.Y, pr.Width, pr.Height, 0.28f, 0.78f, 0.56f, 0.55f, 1f);
                _text.DrawCentered(presets[i], pr.X + pr.Width * 0.5f, pr.Y + pr.Height * 0.5f, fSub, 0.78f, 0.96f, 0.88f, 1f, bold: true);
                AddHit(pr, HudActionKind.ApplyProdPreset, i);
                cx += pw + 4f * s;
            }
            if (hud.AutoReturnEnabled && hud.AutoReturnTimer > 0f)
                _text.DrawRight($"{(int)Math.Ceiling(hud.AutoReturnTimer)}s 후 전투복귀", subRect.Right, subRect.Y + 4f, fSub, 0.98f, 0.80f, 0.35f, 0.95f, mono: true);

            string[] labels =
            {
                "채집:자동", "채집:A집중", "채집:균형", "채집:B집중",
                $"보병 {(auto.InfantryWeight == 0 ? "OFF" : "x" + auto.InfantryWeight)}",
                $"원거 {(auto.RangerWeight == 0 ? "OFF" : "x" + auto.RangerWeight)}",
                $"전차 {(auto.HeavyWeight == 0 ? "OFF" : "x" + auto.HeavyWeight)}",
                auto.AutoOpsEnabled ? "자동운영:ON" : "자동운영:OFF",
                auto.AutoWorker ? "일꾼 AUTO" : "일꾼 수동",
                auto.SaveMode ? "비축:ON" : "비축:OFF",
                "전선 집결지",
                auto.AutoJoin ? "주력합류:ON" : "주력합류:OFF"
            };
            string[] subs =
            {
                "생산비중 연동", "A80 : B20", "A50 : B50", "A25 : B75",
                "클릭:OFF~x3", "클릭:OFF~x3", "클릭:OFF~x3", "전역 ON/OFF",
                "거점 자동충원", auto.SaveMode ? "생산 일시정지" : "정상 자동생산",
                "합류 지점 클릭", "신규유닛 추종"
            };
            bool[] toggles =
            {
                auto.GatherPolicy == AutoGatherPolicy.Auto,
                auto.GatherPolicy == AutoGatherPolicy.FocusA,
                auto.GatherPolicy == AutoGatherPolicy.Balanced,
                auto.GatherPolicy == AutoGatherPolicy.FocusB,
                auto.InfantryWeight > 0,
                auto.RangerWeight > 0,
                auto.HeavyWeight > 0,
                auto.AutoOpsEnabled,
                auto.AutoWorker,
                false,
                false,
                auto.AutoJoin
            };

            for (int i = 0; i < 12; i++)
            {
                int r = i / 4, c = i % 4;
                var rect = new RectangleF(x0 + c * (cellW + gap), gridY + r * (cellH + gap), cellW, cellH);
                bool hover = rect.Contains(hud.MousePos.X, hud.MousePos.Y);
                bool active = (i == 10 && hud.TargetMode == HudTargetMode.Rally);
                bool warn = (i == 9 && auto.SaveMode);
                DrawButton(rect, hud.GetGridKey(i), labels[i], subs[i], active, toggles[i], warn, hover, s);
                AddHit(rect, HudActionKind.DeckCell, i);
            }
        }

        private void DrawBuildDeck(RectangleF subRect, float x0, float gridY, float cellW, float cellH, float gap, PlaytestRtsSystem rts, GlHudState hud, float s)
        {
            int fSub = Math.Max(10, (int)Math.Round(11f * s));
            float cx = subRect.X;
            DrawKeycap(cx, subRect.Y + 3f, "Tab", s);
            cx += 30f * s;
            string[] cats = { "전체", "생산", "확장·방어" };
            for (int i = 0; i < cats.Length; i++)
            {
                float cw = _text.Measure(cats[i], fSub, bold: true).Width + 14f * s;
                var cr = new RectangleF(cx, subRect.Y + 1f, cw, subRect.Height - 2f);
                bool act = hud.BuildCat == i;
                FillRect(cr.X, cr.Y, cr.Width, cr.Height, act ? 0.65f : 0.10f, act ? 0.36f : 0.14f, act ? 0.06f : 0.20f, 0.92f);
                DrawRectOutline(cr.X, cr.Y, cr.Width, cr.Height, 0.96f, 0.72f, 0.20f, act ? 0.95f : 0.38f, 1f);
                _text.DrawCentered(cats[i], cr.X + cr.Width * 0.5f, cr.Y + cr.Height * 0.5f, fSub, 1f, 0.94f, 0.82f, 1f, bold: true);
                AddHit(cr, HudActionKind.SetBuildCat, i);
                cx += cw + 4f * s;
            }
            _text.DrawRight("배치 시 일꾼 자동 파견 → 전투 복귀", subRect.Right, subRect.Y + 4f, fSub, 0.98f, 0.84f, 0.48f, 0.92f);

            UnitKind?[] kinds = new UnitKind?[12];
            string[] names = new string[12];
            string[] costs = new string[12];

            if (hud.BuildCat == 0 || hud.BuildCat == 1)
            {
                kinds[0] = UnitKind.Barracks; names[0] = "병영"; costs[0] = "100A (보병)";
                kinds[1] = UnitKind.Range;    names[1] = "사격장"; costs[1] = "110A/20B";
                kinds[2] = UnitKind.Factory;  names[2] = "군수공장"; costs[2] = "110A/60B";
            }
            if (hud.BuildCat == 0)
            {
                kinds[4] = UnitKind.Base;     names[4] = "멀티 본진"; costs[4] = "280A (확장)";
                kinds[5] = UnitKind.Turret;   names[5] = "방어 포탑"; costs[5] = "70A/30B";
            }
            else if (hud.BuildCat == 2)
            {
                kinds[0] = UnitKind.Base;     names[0] = "멀티 본진"; costs[0] = "280A (확장)";
                kinds[1] = UnitKind.Turret;   names[1] = "방어 포탑"; costs[1] = "70A/30B";
            }
            names[11] = "철거 · 취소"; costs[11] = "아군 건물 클릭";

            for (int i = 0; i < 12; i++)
            {
                int r = i / 4, c = i % 4;
                var rect = new RectangleF(x0 + c * (cellW + gap), gridY + r * (cellH + gap), cellW, cellH);
                if (names[i] == null)
                {
                    DrawEmptySlot(rect);
                    continue;
                }
                bool hover = rect.Contains(hud.MousePos.X, hud.MousePos.Y);
                bool active = (i == 11 && hud.TargetMode == HudTargetMode.Demolish) ||
                              (kinds[i].HasValue && hud.TargetMode == HudTargetMode.Build && hud.BuildPlacementKind == kinds[i]);
                bool canAfford = !kinds[i].HasValue || rts.CanAfford(hud.ControlledPlayerId, kinds[i].Value);
                DrawButton(rect, hud.GetGridKey(i), names[i], costs[i], active, false, !canAfford, hover, s);
                AddHit(rect, HudActionKind.DeckCell, i);
            }
        }

        private void DrawResearchDeck(RectangleF subRect, float x0, float gridY, float cellW, float cellH, float gap, PlaytestRtsSystem rts, GlHudState hud, float s)
        {
            var auto = rts.GetPlayerAuto(hud.ControlledPlayerId);
            int fSub = Math.Max(10, (int)Math.Round(11f * s));
            _text.Draw($"전역 연구 · 클릭/키 즉시 착수 또는 자동 예약 ({auto.ResearchQueue.Count}/3)", subRect.X, subRect.Y + 4f, fSub, 0.84f, 0.70f, 1.0f, 1f, bold: true);
            if (hud.AutoReturnEnabled && hud.AutoReturnTimer > 0f)
                _text.DrawRight($"{(int)Math.Ceiling(hud.AutoReturnTimer)}s 후 복귀", subRect.Right, subRect.Y + 4f, fSub, 0.98f, 0.80f, 0.35f, 0.95f, mono: true);

            ResearchKind[] rKinds = { ResearchKind.Weapon, ResearchKind.Armor, ResearchKind.GatherSpeed, ResearchKind.ProductionSpeed };
            string[] rNames = { "전투 화력", "장갑 강화", "채집 효율", "생산 가속" };
            string[] rEffs = { "+15%/Lv", "피해-12%", "+18%/Lv", "+18%/Lv" };

            for (int i = 0; i < 12; i++)
            {
                int r = i / 4, c = i % 4;
                var rect = new RectangleF(x0 + c * (cellW + gap), gridY + r * (cellH + gap), cellW, cellH);
                bool hover = rect.Contains(hud.MousePos.X, hud.MousePos.Y);

                if (i < 4)
                {
                    int lv = auto.GetResearchLevel(rKinds[i]);
                    bool running = auto.ActiveResearchKind == (int)rKinds[i];
                    bool queued = auto.ResearchQueue.Contains((int)rKinds[i]);
                    string lbl = $"{rNames[i]} Lv{lv}/3";
                    string sub;
                    if (lv >= 3) sub = "최대 강화 완료";
                    else
                    {
                        PlaytestRtsSystem.GetResearchInfo(rKinds[i], lv + 1, out int cA, out int cB, out _);
                        sub = $"{cA}A{(cB > 0 ? "/" + cB + "B" : "")} · {rEffs[i]}";
                    }
                    DrawButton(rect, hud.GetGridKey(i), lbl, sub, false, queued, running, hover, s);
                    AddHit(rect, HudActionKind.DeckCell, i);
                }
                else if (i == 8)
                {
                    DrawButton(rect, hud.GetGridKey(i), "마지막 취소", "예약 1건 제거", false, false, false, hover, s);
                    AddHit(rect, HudActionKind.DeckCell, i);
                }
                else if (i == 9)
                {
                    DrawButton(rect, hud.GetGridKey(i), "예약 비우기", "대기열 초기화", false, false, false, hover, s);
                    AddHit(rect, HudActionKind.DeckCell, i);
                }
                else if (i == 11)
                {
                    DrawButton(rect, "Esc", "전투 복귀", "F1 탭 전환", false, false, false, hover, s);
                    AddHit(rect, HudActionKind.CancelOrReturn, 0);
                }
                else
                {
                    DrawEmptySlot(rect);
                }
            }
        }

        private void DrawBuildingInspectorDeck(RectangleF subRect, float x0, float gridY, float cellW, float cellH, float gap, PlaytestRtsSystem rts, GlHudState hud, float s)
        {
            var b = rts.FindUnit(hud.SelectedBuildingId);
            if (b == null || b.Hp <= 0)
            {
                DrawCombatDeck(subRect, x0, gridY, cellW, cellH, gap, rts, null, hud, s);
                return;
            }

            int fSub = Math.Max(10, (int)Math.Round(11f * s));
            string bName = GetBuildingKoreanName(b.Kind);
            string status = b.IsUnderConstruction
                ? $"건설 중 {(b.BuildTotalTicks > 0 ? b.BuildProgress * 100 / b.BuildTotalTicks : 0)}%"
                : (b.AutoProductionDisabled ? "자동 정지" : "정상 가동");

            _text.Draw($"건물: {bName}  HP {b.Hp}/{b.MaxHp}  · {status}", subRect.X, subRect.Y + 3f, fSub, 0.98f, 0.72f, 0.86f, 1f, bold: true);

            // 미니 HP 바
            float barW = 72f * s;
            float barX = subRect.Right - barW - 76f * s;
            float barY = subRect.Y + 7f;
            FillRect(barX, barY, barW, 7f, 0.08f, 0.12f, 0.18f, 0.95f);
            float ratio = Clamp((float)b.Hp / Math.Max(1, b.MaxHp), 0f, 1f);
            FillRect(barX, barY, barW * ratio, 7f, 0.28f, 0.88f, 0.52f, 0.96f);

            var retR = new RectangleF(subRect.Right - 68f * s, subRect.Y + 1f, 68f * s, subRect.Height - 2f);
            FillRect(retR.X, retR.Y, retR.Width, retR.Height, 0.12f, 0.18f, 0.26f, 0.9f);
            _text.DrawCentered("Esc 복귀", retR.X + retR.Width * 0.5f, retR.Y + retR.Height * 0.5f, fSub, 0.9f, 0.95f, 1f, 1f, bold: true);
            AddHit(retR, HudActionKind.CancelOrReturn, 0);

            string[] labels = new string[12];
            string[] subs = new string[12];
            bool[] toggles = new bool[12];
            bool[] warns = new bool[12];

            if (b.IsUnderConstruction)
            {
                labels[0] = "협동 건설 파견"; subs[0] = "여유 일꾼 +1";
                labels[11] = "건설 즉시 취소"; subs[11] = "자원 75% 환급"; warns[11] = true;
            }
            else if (b.Kind == UnitKind.Turret)
            {
                labels[0] = b.AutoProductionDisabled ? "사격:중지" : "사격:가동"; subs[0] = "교전 ON/OFF"; toggles[0] = !b.AutoProductionDisabled;
                labels[4] = "긴급 수리"; subs[4] = "30A · HP+250";
                labels[11] = "포탑 철거"; subs[11] = "즉시 해체"; warns[11] = true;
            }
            else
            {
                labels[0] = b.AutoProductionDisabled ? "자동생산:OFF" : "자동생산:ON"; subs[0] = "이 건물 토글"; toggles[0] = !b.AutoProductionDisabled;
                labels[1] = "즉시 1기 생산"; subs[1] = b.Kind == UnitKind.Base ? "일꾼 40A" : "수동 긴급 추가";
                labels[2] = "집결지 설정"; subs[2] = "합류 지점 클릭";
                labels[3] = "생산 정책 열기"; subs[3] = "생산·채집 탭";
                labels[4] = "긴급 수리"; subs[4] = "30A · HP+250";
                labels[11] = "건물 철거"; subs[11] = "최후본진 불가"; warns[11] = true;
            }

            for (int i = 0; i < 12; i++)
            {
                int r = i / 4, c = i % 4;
                var rect = new RectangleF(x0 + c * (cellW + gap), gridY + r * (cellH + gap), cellW, cellH);
                if (labels[i] == null) { DrawEmptySlot(rect); continue; }
                bool hover = rect.Contains(hud.MousePos.X, hud.MousePos.Y);
                DrawButton(rect, hud.GetGridKey(i), labels[i], subs[i], false, toggles[i], warns[i], hover, s);
                AddHit(rect, HudActionKind.DeckCell, i);
            }
        }

        #endregion

        #region ④ 우측 동적 진행 모니터 (레이아웃 점프 0% 순서: 경제 → 연구 → 생산 → 건설)

        private void DrawRightProgressMonitor(int viewW, PlaytestRtsSystem rts, GlHudState hud, float s, float pad)
        {
            int me = hud.ControlledPlayerId;
            var auto = rts.GetPlayerAuto(me);
            float monW = (float)Math.Round(246f * s);
            float innerPad = (float)Math.Round(8f * s);
            float x = viewW - pad - monW;
            float y = pad + 44f * s;
            int fTitle = Math.Max(11, (int)Math.Round(12f * s));
            int fSub = Math.Max(10, (int)Math.Round(11f * s));

            // 진행 중 건물 묶음 집계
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

            // 진행 중 생산 건물 집계
            int activeProdCount = (auto.InfantryWeight > 0 ? 1 : 0) + (auto.RangerWeight > 0 ? 1 : 0) + (auto.HeavyWeight > 0 ? 1 : 0);
            bool hasResearch = auto.ActiveResearchKind >= 0 || auto.ResearchQueue.Count > 0;
            bool hasBuild = buildGroups.Count > 0;

            // 접힘 모드
            if (hud.MonitorCollapsed)
            {
                float ch = 48f * s;
                var cr = new RectangleF(x, y, monW, ch);
                DrawGlassPanel(cr, 0.055f, 0.085f, 0.135f, 0.84f, 0.55f, 0.65f, 0.78f, 0.30f);
                AddHit(cr, HudActionKind.BlockOnly, 0);
                _text.Draw("실시간 진행 현황", cr.X + innerPad, cr.Y + 7f * s, fTitle, 0.92f, 0.96f, 1f, 1f, bold: true);
                DrawMonitorToggleBtn(cr, "펼치기", hud.MousePos, s);
                _text.Draw($"연구 {(auto.ActiveResearchKind >= 0 ? 1 : 0)} · 생산 {activeProdCount} · 건설 {buildGroups.Count}", cr.X + innerPad, cr.Y + 27f * s, fSub, 0.75f, 0.85f, 0.95f, 1f, mono: true);
                return;
            }

            // 높이 사전 계산
            float hdrH = 24f * s;
            float econH = 54f * s;
            float resH = hasResearch ? 58f * s : 0f;
            float prodRowH = 22f * s;
            float prodH = 24f * s + Math.Max(1, activeProdCount) * prodRowH;
            int bldRows = Math.Min(4, buildGroups.Count);
            float bldH = hasBuild ? (24f * s + bldRows * 22f * s) : 0f;
            float secGap = 6f * s;

            float totalH = innerPad * 2 + hdrH + secGap + econH
                + (hasResearch ? secGap + resH : 0f)
                + secGap + prodH
                + (hasBuild ? secGap + bldH : 0f);

            var panel = new RectangleF(x, y, monW, totalH);
            DrawGlassPanel(panel, 0.055f, 0.085f, 0.135f, 0.82f, 0.55f, 0.65f, 0.78f, 0.30f);
            AddHit(panel, HudActionKind.BlockOnly, 0);

            // 헤더
            FillRect(panel.X + innerPad, panel.Y + innerPad + 4f * s, 7f * s, 7f * s, 0.28f, 0.88f, 0.52f, 1f);
            _text.Draw("실시간 진행 현황", panel.X + innerPad + 12f * s, panel.Y + innerPad, fTitle, 0.92f, 0.96f, 1f, 1f, bold: true);
            DrawMonitorToggleBtn(panel, "접기", hud.MousePos, s);

            float curY = panel.Y + innerPad + hdrH + secGap;
            float boxW = monW - innerPad * 2;
            float boxX = panel.X + innerPad;

            // ① 경제 · 채집 요약 (최상단 고정)
            var econR = new RectangleF(boxX, curY, boxW, econH);
            FillRect(econR.X, econR.Y, econR.Width, econR.Height, 0.04f, 0.07f, 0.12f, 0.72f);
            DrawRectOutline(econR.X, econR.Y, econR.Width, econR.Height, 0.35f, 0.45f, 0.58f, 0.45f, 1f);
            AddHit(econR, HudActionKind.SwitchTab, (int)HudCentralTab.Prod);

            int wA = rts.CountWorkersByResourceType(me, ResourceType.TypeA);
            int wB = rts.CountWorkersByResourceType(me, ResourceType.TypeB);
            string gpName = auto.GatherPolicy == AutoGatherPolicy.FocusA ? "A집중" : (auto.GatherPolicy == AutoGatherPolicy.Balanced ? "균형" : (auto.GatherPolicy == AutoGatherPolicy.FocusB ? "B집중" : "자동맞춤"));
            _text.Draw($"채집 · {gpName}", econR.X + 7f * s, econR.Y + 5f * s, fSub, 0.72f, 0.96f, 0.82f, 1f, bold: true);
            _text.DrawRight($"A:{wA} · B:{wB}", econR.Right - 7f * s, econR.Y + 5f * s, fSub, 0.68f, 0.94f, 1f, 1f, mono: true);

            float barY = econR.Y + 24f * s;
            float barW = econR.Width - 14f * s;
            float ratioA = (wA + wB) > 0 ? (float)wA / (wA + wB) : 0.65f;
            FillRect(econR.X + 7f * s, barY, barW * ratioA, 5f * s, 0.20f, 0.85f, 0.96f, 0.95f);
            FillRect(econR.X + 7f * s + barW * ratioA, barY, barW * (1f - ratioA), 5f * s, 0.22f, 0.90f, 0.56f, 0.95f);

            int wTot = rts.CountUnitsOfKind(me, UnitKind.Worker);
            string wTxt = auto.AutoWorker ? $"일꾼 AUTO ({wTot}/24)" : $"일꾼 수동 ({wTot})";
            _text.Draw(wTxt, econR.X + 7f * s, econR.Y + 34f * s, fSub - 1, 0.68f, 0.75f, 0.84f, 0.95f);
            if (auto.SaveMode)
                _text.DrawRight("비축 중", econR.Right - 7f * s, econR.Y + 34f * s, fSub - 1, 1f, 0.78f, 0.25f, 1f, bold: true);
            curY += econH + secGap;

            // ② 연구 진행 (변동 적음 · 상단 고정)
            if (hasResearch)
            {
                var resR = new RectangleF(boxX, curY, boxW, resH);
                FillRect(resR.X, resR.Y, resR.Width, resR.Height, 0.06f, 0.06f, 0.13f, 0.76f);
                DrawRectOutline(resR.X, resR.Y, resR.Width, resR.Height, 0.68f, 0.45f, 0.96f, 0.50f, 1f);
                AddHit(resR, HudActionKind.SwitchTab, (int)HudCentralTab.Research);

                string rTitle = "자원 대기 중 (자동 착수)";
                int rPct = 0;
                if (auto.ActiveResearchKind >= 0)
                {
                    var rk = (ResearchKind)auto.ActiveResearchKind;
                    int lv = auto.GetResearchLevel(rk);
                    rTitle = $"{GetResearchKoreanName(rk)} Lv{lv}→{lv + 1}";
                    rPct = auto.ResearchTotalTicks > 0 ? ClampInt(auto.ResearchProgress * 100 / auto.ResearchTotalTicks, 0, 100) : 0;
                }
                _text.Draw("연구 진행", resR.X + 7f * s, resR.Y + 4f * s, fSub, 0.80f, 0.66f, 1f, 1f, bold: true);
                _text.DrawRight($"{rPct}%", resR.Right - 7f * s, resR.Y + 4f * s, fSub, 0.88f, 0.78f, 1f, 1f, mono: true);
                _text.Draw(rTitle, resR.X + 7f * s, resR.Y + 20f * s, fSub, 0.95f, 0.96f, 1f, 1f);
                FillRect(resR.X + 7f * s, resR.Y + 38f * s, barW, 5f * s, 0.12f, 0.14f, 0.22f, 0.95f);
                FillRect(resR.X + 7f * s, resR.Y + 38f * s, barW * (rPct / 100f), 5f * s, 0.72f, 0.48f, 0.98f, 0.95f);
                if (auto.ResearchQueue.Count > 0)
                    _text.Draw($"예약: {GetResearchKoreanName((ResearchKind)auto.ResearchQueue[0])}{(auto.ResearchQueue.Count > 1 ? " 외 " + (auto.ResearchQueue.Count - 1) : "")}", resR.X + 7f * s, resR.Y + 45f * s, fSub - 1, 0.65f, 0.72f, 0.82f, 0.9f);
                curY += resH + secGap;
            }

            // ③ 자동 생산 진행 (중단 고정)
            var prodR = new RectangleF(boxX, curY, boxW, prodH);
            FillRect(prodR.X, prodR.Y, prodR.Width, prodR.Height, 0.04f, 0.07f, 0.12f, 0.72f);
            DrawRectOutline(prodR.X, prodR.Y, prodR.Width, prodR.Height, 0.30f, 0.55f, 0.50f, 0.45f, 1f);
            AddHit(prodR, HudActionKind.SwitchTab, (int)HudCentralTab.Prod);

            _text.Draw("자동 생산 진행", prodR.X + 7f * s, prodR.Y + 5f * s, fSub, 0.45f, 0.92f, 0.68f, 1f, bold: true);
            string pStat = !auto.AutoOpsEnabled ? "자동 꺼짐" : (auto.SaveMode ? "비축 정지" : $"{activeProdCount}종 가동");
            _text.DrawRight(pStat, prodR.Right - 7f * s, prodR.Y + 5f * s, fSub, 0.72f, 0.80f, 0.88f, 0.95f);

            float py = prodR.Y + 23f * s;
            if (activeProdCount == 0)
            {
                _text.Draw("생산 슬롯 비활성 (G 눌러 설정)", prodR.X + 7f * s, py, fSub - 1, 0.58f, 0.65f, 0.74f, 0.9f);
            }
            else
            {
                UnitKind[] pKinds = { UnitKind.Infantry, UnitKind.Ranger, UnitKind.Heavy };
                int[] pWts = { auto.InfantryWeight, auto.RangerWeight, auto.HeavyWeight };
                string[] pNames = { "보병", "원거리", "중전차" };
                for (int k = 0; k < 3; k++)
                {
                    if (pWts[k] <= 0) continue;
                    int pct = GetMaxTrainProgressPct(rts, me, pKinds[k], out int qTotal);
                    _text.Draw($"{pNames[k]} x{pWts[k]}{(qTotal > 0 ? $" (큐{qTotal})" : "")}", prodR.X + 7f * s, py, fSub - 1, 0.90f, 0.94f, 0.98f, 1f);
                    _text.DrawRight($"{pct}%", prodR.Right - 7f * s, py, fSub - 1, 0.78f, 0.86f, 0.94f, 0.95f, mono: true);
                    FillRect(prodR.X + 7f * s, py + 14f * s, barW, 4f * s, 0.12f, 0.16f, 0.24f, 0.95f);
                    float cr = k == 0 ? 0.28f : (k == 1 ? 0.18f : 0.68f);
                    float cg = k == 0 ? 0.62f : (k == 1 ? 0.84f : 0.42f);
                    float cb = k == 0 ? 0.98f : (k == 1 ? 0.96f : 0.98f);
                    FillRect(prodR.X + 7f * s, py + 14f * s, barW * (pct / 100f), 4f * s, cr, cg, cb, 0.95f);
                    py += prodRowH;
                }
            }
            curY += prodH + secGap;

            // ④ 건설 진행 (최하단 · 동일 건물 자동 묶음 → 점프 0%!)
            if (hasBuild)
            {
                var bldR = new RectangleF(boxX, curY, boxW, bldH);
                FillRect(bldR.X, bldR.Y, bldR.Width, bldR.Height, 0.08f, 0.07f, 0.05f, 0.78f);
                DrawRectOutline(bldR.X, bldR.Y, bldR.Width, bldR.Height, 0.96f, 0.72f, 0.20f, 0.55f, 1f);
                _text.Draw("건설 진행 중", bldR.X + 7f * s, bldR.Y + 5f * s, fSub, 0.98f, 0.78f, 0.28f, 1f, bold: true);

                float by = bldR.Y + 23f * s;
                int shown = 0;
                foreach (var kv in buildGroups)
                {
                    if (shown++ >= 4) break;
                    string bLbl = GetBuildingKoreanName(kv.Key) + (kv.Value.count > 1 ? $" x{kv.Value.count}" : "");
                    var rowR = new RectangleF(bldR.X + 5f * s, by - 1f, barW + 4f * s, 20f * s);
                    AddHit(rowR, HudActionKind.InspectBuilding, kv.Value.sampleId);
                    _text.Draw(bLbl, bldR.X + 7f * s, by, fSub - 1, 1f, 0.92f, 0.72f, 1f);
                    _text.DrawRight($"{kv.Value.maxPct}%", bldR.Right - 7f * s, by, fSub - 1, 0.98f, 0.82f, 0.36f, 1f, mono: true);
                    FillRect(bldR.X + 7f * s, by + 14f * s, barW, 4f * s, 0.14f, 0.14f, 0.18f, 0.95f);
                    FillRect(bldR.X + 7f * s, by + 14f * s, barW * (kv.Value.maxPct / 100f), 4f * s, 0.98f, 0.74f, 0.20f, 0.96f);
                    by += 22f * s;
                }
            }
        }

        private void DrawMonitorToggleBtn(RectangleF panel, string text, Point mouse, float s)
        {
            float bw = 54f * s, bh = 20f * s;
            var r = new RectangleF(panel.Right - bw - 7f * s, panel.Y + 6f * s, bw, bh);
            bool hover = r.Contains(mouse.X, mouse.Y);
            FillRect(r.X, r.Y, r.Width, r.Height, hover ? 0.22f : 0.12f, hover ? 0.30f : 0.18f, hover ? 0.42f : 0.26f, 0.92f);
            DrawRectOutline(r.X, r.Y, r.Width, r.Height, 0.55f, 0.65f, 0.78f, 0.40f, 1f);
            _text.DrawCentered($"O {text}", r.X + r.Width * 0.5f, r.Y + r.Height * 0.5f, Math.Max(9, (int)Math.Round(10f * s)), 0.88f, 0.94f, 1f, 1f, bold: true);
            AddHit(r, HudActionKind.ToggleMonitor, 0);
        }

        #endregion

        #region ⑤ 우하단 카메라 미니바 & ⑥ 세션·프리셋 팝업 & 커서 배지

        private void DrawBottomRightCameraBar(int viewW, int viewH, GlHudState hud, float s, float pad)
        {
            float barW = (float)Math.Round(246f * s);
            float barH = (float)Math.Round(36f * s);
            var barR = new RectangleF(viewW - pad - barW, viewH - pad - barH, barW, barH);
            DrawGlassPanel(barR, 0.055f, 0.085f, 0.135f, 0.84f, 0.55f, 0.65f, 0.78f, 0.30f);
            AddHit(barR, HudActionKind.BlockOnly, 0);

            float gap = 4f * s;
            float ip = 5f * s;
            float bh = barH - ip * 2;
            float y = barR.Y + ip;

            HudActionKind[] acts = { HudActionKind.CameraFocusSquad, HudActionKind.CameraHome, HudActionKind.CameraRotLeft, HudActionKind.CameraRotRight, HudActionKind.CancelOrReturn };
            string[] texts = { "Spc 부대", "Home 본진", "<", ">", "Esc 복귀" };
            float[] weights = { 1.35f, 1.45f, 0.62f, 0.62f, 1.30f };
            float wSum = 5.34f;
            float avail = barW - ip * 2 - gap * 4;
            float cx = barR.X + ip;
            int f = Math.Max(9, (int)Math.Round(10.5f * s));

            for (int i = 0; i < 5; i++)
            {
                float w = avail * (weights[i] / wSum);
                var r = new RectangleF(cx, y, w, bh);
                bool hover = r.Contains(hud.MousePos.X, hud.MousePos.Y);
                FillRect(r.X, r.Y, r.Width, r.Height, hover ? 0.22f : 0.12f, hover ? 0.30f : 0.17f, hover ? 0.42f : 0.25f, 0.90f);
                DrawRectOutline(r.X, r.Y, r.Width, r.Height, 0.50f, 0.60f, 0.74f, 0.35f, 1f);
                _text.DrawCentered(texts[i], r.X + r.Width * 0.5f, r.Y + r.Height * 0.5f, f, i == 4 ? 1f : 0.90f, i == 4 ? 0.75f : 0.94f, i == 4 ? 0.78f : 1f, 1f, bold: true);
                AddHit(r, acts[i], 0);
                cx += w + gap;
            }
        }

        private void DrawSessionPopup(int viewW, int viewH, GlHudState hud, float s)
        {
            // 반투명 딤 배경 (바깥 클릭 시 닫힘)
            FillRect(0, 0, viewW, viewH, 0.02f, 0.04f, 0.08f, 0.58f);
            AddHit(new RectangleF(0, 0, viewW, viewH), HudActionKind.ToggleSessionPopup, 0);

            float pw = (float)Math.Round(460f * s);
            float ph = (float)Math.Round((hud.IsNetworkMode ? 350f : 400f) * s);
            var pr = new RectangleF((viewW - pw) * 0.5f, (viewH - ph) * 0.5f, pw, ph);
            DrawGlassPanel(pr, 0.06f, 0.09f, 0.15f, 0.95f, 0.45f, 0.68f, 0.92f, 0.55f);
            AddHit(pr, HudActionKind.BlockOnly, 0);

            float ip = 16f * s;
            int fH = Math.Max(13, (int)Math.Round(15f * s));
            int fSub = Math.Max(10, (int)Math.Round(11.5f * s));
            float x = pr.X + ip;
            float cw = pw - ip * 2;
            float y = pr.Y + ip;

            _text.Draw("세션 · 조작 프리셋 설정", x, y, fH, 0.95f, 0.98f, 1f, 1f, bold: true);
            var closeR = new RectangleF(pr.Right - ip - 78f * s, y - 2f, 78f * s, 26f * s);
            DrawButton(closeR, "Esc", "닫기", null, false, false, false, closeR.Contains(hud.MousePos.X, hud.MousePos.Y), s);
            AddHit(closeR, HudActionKind.ToggleSessionPopup, 0);
            y += 32f * s;

            // 조작 프리셋 2종
            _text.Draw("키보드 조작 프리셋 (전환 시 모든 HUD 키캡 즉시 갱신)", x, y, fSub, 0.52f, 0.84f, 1f, 1f, bold: true);
            y += 18f * s;
            float halfW = (cw - 8f * s) * 0.5f;
            float preH = 48f * s;
            var p1R = new RectangleF(x, y, halfW, preH);
            var p2R = new RectangleF(x + halfW + 8f * s, y, halfW, preH);
            DrawButton(p1R, "A", "명령 중심 (권장)", "QWER/ASDF · 탭 G·B·T", hud.Preset == HudControlPreset.CommandFirst, false, false, p1R.Contains(hud.MousePos.X, hud.MousePos.Y), s);
            DrawButton(p2R, "B", "WASD 카메라", "WASD이동 · RTYU/FGHJ", hud.Preset == HudControlPreset.WasdCamera, false, false, p2R.Contains(hud.MousePos.X, hud.MousePos.Y), s);
            AddHit(p1R, HudActionKind.SetPreset, 0);
            AddHit(p2R, HudActionKind.SetPreset, 1);
            y += preH + 8f * s;

            // 5초 자동 복귀 토글
            var arR = new RectangleF(x, y, cw, 28f * s);
            DrawButton(arR, "옵션", $"생산·연구 5초 무조작 시 전투 자동복귀: {(hud.AutoReturnEnabled ? "ON" : "OFF")}", null, false, hud.AutoReturnEnabled, false, arR.Contains(hud.MousePos.X, hud.MousePos.Y), s);
            AddHit(arR, HudActionKind.ToggleAutoReturn, 0);
            y += 36f * s;

            // 2×2 세션 제어 버튼
            float btnH = 40f * s;
            var bSpd = new RectangleF(x, y, halfW, btnH);
            var bPau = new RectangleF(x + halfW + 8f * s, y, halfW, btnH);
            DrawButton(bSpd, "F9", $"게임 배속: {hud.SpeedMultiplier}x", "1x / 2x / 4x / 8x", false, hud.SpeedMultiplier > 1, false, bSpd.Contains(hud.MousePos.X, hud.MousePos.Y), s);
            DrawButton(bPau, "P", hud.IsPaused ? "재개하기" : "일시정지", hud.IsPaused ? "현재 일시정지" : "진행 중", false, false, hud.IsPaused, bPau.Contains(hud.MousePos.X, hud.MousePos.Y), s);
            AddHit(bSpd, HudActionKind.ToggleSpeed, 0);
            AddHit(bPau, HudActionKind.TogglePause, 0);
            y += btnH + 8f * s;

            var bRep = new RectangleF(x, y, halfW, btnH);
            var bFF = new RectangleF(x + halfW + 8f * s, y, halfW, btnH);
            DrawButton(bRep, "F10", "리플레이 검증", hud.HasRecordedReplay ? "현재 경기 재생" : "녹화 데이터 없음", hud.IsReplay, false, false, bRep.Contains(hud.MousePos.X, hud.MousePos.Y), s);
            DrawButton(bFF, "F11", $"FlowField: {(hud.ShowFlowField ? "ON" : "OFF")}", "길찾기 벡터 오버레이", hud.ShowFlowField, false, false, bFF.Contains(hud.MousePos.X, hud.MousePos.Y), s);
            AddHit(bRep, HudActionKind.StartReplay, 0);
            AddHit(bFF, HudActionKind.ToggleFlowField, 0);
            y += btnH + 8f * s;

            // 로컬/네트워크 전용 보조 버튼 행
            if (hud.IsNetworkMode)
            {
                var bAi = new RectangleF(x, y, cw, 34f * s);
                DrawButton(bAi, "AI", $"내 자동 AI 대리조작: {(hud.NetAiEnabled ? "ON" : "OFF")}", null, false, hud.NetAiEnabled, false, bAi.Contains(hud.MousePos.X, hud.MousePos.Y), s);
                AddHit(bAi, HudActionKind.ToggleNetAi, 0);
                y += 42f * s;
            }
            else
            {
                float w5 = (cw - 16f * s) / 5f;
                float rh = 34f * s;
                HudActionKind[] acts = { HudActionKind.ToggleView, HudActionKind.ToggleP1Ai, HudActionKind.ToggleP2Ai, HudActionKind.StartAiVsAi, HudActionKind.StartNewMatch };
                string[] txts = { $"시점:P{hud.ViewedPlayerId}", $"P1 AI:{(hud.P1AiEnabled ? "ON" : "OFF")}", $"P2 AI:{(hud.P2AiEnabled ? "ON" : "OFF")}", "AI vs AI", "새 판" };
                for (int i = 0; i < 5; i++)
                {
                    var r = new RectangleF(x + i * (w5 + 4f * s), y, w5, rh);
                    bool hover = r.Contains(hud.MousePos.X, hud.MousePos.Y);
                    bool tog = (i == 1 && hud.P1AiEnabled) || (i == 2 && hud.P2AiEnabled);
                    bool warn = (i == 4);
                    DrawCompactSlotButton(r, null, txts[i], null, tog, hover, s, warn);
                    AddHit(r, acts[i], 0);
                }
                y += rh + 10f * s;
            }

            // 동기화 상세 바
            var syncR = new RectangleF(x, pr.Bottom - ip - 38f * s, cw, 38f * s);
            FillRect(syncR.X, syncR.Y, syncR.Width, syncR.Height, 0.03f, 0.05f, 0.09f, 0.88f);
            DrawRectOutline(syncR.X, syncR.Y, syncR.Width, syncR.Height, hud.SyncOk ? 0.25f : 0.95f, hud.SyncOk ? 0.80f : 0.30f, hud.SyncOk ? 0.48f : 0.30f, 0.55f, 1f);
            _text.Draw(hud.SyncText, syncR.X + 10f * s, syncR.Y + 11f * s, fSub, hud.SyncOk ? 0.45f : 1f, hud.SyncOk ? 0.96f : 0.45f, hud.SyncOk ? 0.62f : 0.45f, 1f, bold: true, mono: true);
        }

        private void DrawCursorModeBadge(int viewW, int viewH, GlHudState hud, float s)
        {
            string badge = null;
            float r = 0.24f, g = 0.74f, b = 0.98f;
            if (hud.TargetMode != HudTargetMode.None)
            {
                switch (hud.TargetMode)
                {
                    case HudTargetMode.Move: badge = "[이동] 지점 좌클릭"; break;
                    case HudTargetMode.AttackMove: badge = "[공격이동] 진격 지점 좌클릭"; r = 0.98f; g = 0.58f; b = 0.22f; break;
                    case HudTargetMode.Attack: badge = "[집중공격] 적 클릭"; r = 0.98f; g = 0.36f; b = 0.36f; break;
                    case HudTargetMode.Patrol: badge = "[순찰] 지점 좌클릭"; r = 0.76f; g = 0.52f; b = 0.98f; break;
                    case HudTargetMode.Rally: badge = "[집결지] 합류 지점 좌클릭"; break;
                    case HudTargetMode.Build: badge = $"[건설: {(hud.BuildPlacementKind.HasValue ? GetBuildingKoreanName(hud.BuildPlacementKind.Value) : "")}] 지면 좌클릭"; r = 0.98f; g = 0.76f; b = 0.22f; break;
                    case HudTargetMode.Demolish: badge = "[철거·취소] 아군 건물 클릭"; r = 0.98f; g = 0.36f; b = 0.48f; break;
                }
            }
            else if (hud.CentralTab != HudCentralTab.Combat)
            {
                switch (hud.CentralTab)
                {
                    case HudCentralTab.Prod: badge = "[생산·채집] 우클릭=전투복귀"; r = 0.22f; g = 0.86f; b = 0.58f; break;
                    case HudCentralTab.Build: badge = "[건설] 우클릭=전투복귀"; r = 0.98f; g = 0.76f; b = 0.22f; break;
                    case HudCentralTab.Research: badge = "[연구] 우클릭=전투복귀"; r = 0.76f; g = 0.52f; b = 0.98f; break;
                    case HudCentralTab.Building: badge = "[건물 선택] 우클릭=전투복귀"; r = 0.96f; g = 0.46f; b = 0.72f; break;
                }
            }
            if (string.IsNullOrEmpty(badge)) return;

            int f = Math.Max(10, (int)Math.Round(11f * s));
            float bw = _text.Measure(badge, f, bold: true).Width + 14f * s;
            float bh = 22f * s;
            float bx = Clamp(hud.MousePos.X + 16f, 6f, viewW - bw - 6f);
            float by = Clamp(hud.MousePos.Y + 16f, 6f, viewH - bh - 6f);
            DrawGlassPanel(new RectangleF(bx, by, bw, bh), 0.04f, 0.07f, 0.12f, 0.92f, r, g, b, 0.85f);
            _text.DrawCentered(badge, bx + bw * 0.5f, by + bh * 0.5f, f, Math.Min(1f, r + 0.25f), Math.Min(1f, g + 0.25f), Math.Min(1f, b + 0.25f), 1f, bold: true);
        }

        #endregion

        #region 2D 그리기 프리미티브 & 헬퍼

        private void DrawTabPill(RectangleF r, string key, string label, HudCentralTab tab, bool active, bool hover, float s)
        {
            float ar = 0.12f, ag = 0.45f, ab = 0.62f;
            if (tab == HudCentralTab.Prod) { ar = 0.08f; ag = 0.54f; ab = 0.36f; }
            else if (tab == HudCentralTab.Build) { ar = 0.65f; ag = 0.36f; ab = 0.06f; }
            else if (tab == HudCentralTab.Research) { ar = 0.46f; ag = 0.20f; ab = 0.70f; }

            if (active)
                FillRect(r.X, r.Y, r.Width, r.Height, ar, ag, ab, 0.92f);
            else
                FillRect(r.X, r.Y, r.Width, r.Height, hover ? 0.16f : 0.08f, hover ? 0.22f : 0.12f, hover ? 0.32f : 0.20f, 0.85f);

            DrawRectOutline(r.X, r.Y, r.Width, r.Height, active ? Math.Min(1f, ar + 0.35f) : 0.45f, active ? Math.Min(1f, ag + 0.35f) : 0.55f, active ? Math.Min(1f, ab + 0.35f) : 0.68f, active ? 0.92f : 0.30f, 1.2f);

            int f = Math.Max(10, (int)Math.Round(12f * s));
            float kw = DrawKeycap(r.X + 6f * s, r.Y + (r.Height - 16f * s) * 0.5f, key, s);
            _text.Draw(label, r.X + 6f * s + kw + 6f * s, r.Y + (r.Height - f) * 0.5f - 1f, f, active ? 1f : 0.78f, active ? 1f : 0.84f, active ? 1f : 0.92f, 1f, bold: true);
        }

        private void DrawButton(RectangleF r, string key, string title, string sub, bool active, bool toggleOn, bool warn, bool hover, float s)
        {
            float bgR = 0.12f, bgG = 0.16f, bgB = 0.24f, bgA = 0.88f;
            float bdR = 0.50f, bdG = 0.60f, bdB = 0.74f, bdA = 0.32f;

            if (active) { bgR = 0.08f; bgG = 0.45f; bgB = 0.62f; bgA = 0.95f; bdR = 0.28f; bdG = 0.80f; bdB = 1.0f; bdA = 0.95f; }
            else if (warn) { bgR = 0.52f; bgG = 0.24f; bgB = 0.08f; bgA = 0.90f; bdR = 0.98f; bdG = 0.70f; bdB = 0.22f; bdA = 0.85f; }
            else if (toggleOn) { bgR = 0.10f; bgG = 0.42f; bgB = 0.24f; bgA = 0.88f; bdR = 0.30f; bdG = 0.88f; bdB = 0.52f; bdA = 0.85f; }
            else if (hover) { bgR = 0.20f; bgG = 0.26f; bgB = 0.37f; bgA = 0.95f; bdR = 0.48f; bdG = 0.82f; bdB = 0.98f; bdA = 0.72f; }

            FillRect(r.X, r.Y, r.Width, r.Height, bgR, bgG, bgB, bgA);
            DrawRectOutline(r.X, r.Y, r.Width, r.Height, bdR, bdG, bdB, bdA, active ? 1.5f : 1f);

            float textX = r.X + 7f * s;
            if (!string.IsNullOrEmpty(key))
            {
                float kw = DrawKeycap(r.X + 6f * s, r.Y + (r.Height - 16f * s) * 0.5f, key, s);
                textX = r.X + 6f * s + kw + 6f * s;
            }

            int fTitle = Math.Max(10, (int)Math.Round(12f * s));
            int fSub = Math.Max(9, (int)Math.Round(9.5f * s));
            if (string.IsNullOrEmpty(sub))
            {
                _text.Draw(title, textX, r.Y + (r.Height - fTitle) * 0.5f - 1f, fTitle, 0.95f, 0.97f, 1f, 1f, bold: true);
            }
            else
            {
                _text.Draw(title, textX, r.Y + 4f * s, fTitle, 0.95f, 0.97f, 1f, 1f, bold: true);
                _text.Draw(sub, textX, r.Y + 21f * s, fSub, 0.68f, 0.78f, 0.88f, 0.95f);
            }
        }

        private void DrawCompactSlotButton(RectangleF r, string key, string label, string sub, bool toggleOn, bool hover, float s, bool warn = false)
        {
            float bgR = toggleOn ? 0.10f : (warn ? 0.50f : (hover ? 0.20f : 0.12f));
            float bgG = toggleOn ? 0.42f : (warn ? 0.16f : (hover ? 0.26f : 0.16f));
            float bgB = toggleOn ? 0.24f : (warn ? 0.16f : (hover ? 0.37f : 0.24f));
            FillRect(r.X, r.Y, r.Width, r.Height, bgR, bgG, bgB, 0.90f);
            DrawRectOutline(r.X, r.Y, r.Width, r.Height, toggleOn ? 0.30f : 0.50f, toggleOn ? 0.88f : 0.60f, toggleOn ? 0.52f : 0.74f, toggleOn ? 0.85f : 0.34f, 1f);

            if (!string.IsNullOrEmpty(key))
                DrawKeycap(r.X + 3f, r.Y + 3f, key, s * 0.88f);

            int f = Math.Max(10, (int)Math.Round(11f * s));
            if (string.IsNullOrEmpty(sub))
            {
                _text.DrawCentered(label, r.X + r.Width * 0.5f, r.Y + r.Height * 0.62f, f, 0.94f, 0.97f, 1f, 1f, bold: true);
            }
            else
            {
                _text.DrawCentered(label, r.X + r.Width * 0.5f, r.Y + r.Height * 0.50f, f, 0.94f, 0.97f, 1f, 1f, bold: true);
                _text.DrawCentered(sub, r.X + r.Width * 0.5f, r.Y + r.Height * 0.82f, Math.Max(9, f - 1), 0.55f, 0.88f, 1f, 1f, bold: true, mono: true);
            }
        }

        private float DrawKeycap(float x, float y, string key, float s)
        {
            int f = Math.Max(9, (int)Math.Round(10f * s));
            float tw = _text.Measure(key, f, bold: true, mono: true).Width;
            float w = Math.Max(16f * s, tw + 6f * s);
            float h = 16f * s;
            FillRect(x, y, w, h, 0.02f, 0.04f, 0.08f, 0.92f);
            DrawRectOutline(x, y, w, h, 0.55f, 0.68f, 0.82f, 0.52f, 1f);
            _text.DrawCentered(key, x + w * 0.5f, y + h * 0.5f, f, 0.72f, 0.92f, 1f, 1f, bold: true, mono: true);
            return w;
        }

        private static void DrawEmptySlot(RectangleF r)
        {
            FillRect(r.X, r.Y, r.Width, r.Height, 0.04f, 0.06f, 0.10f, 0.35f);
            DrawRectOutline(r.X, r.Y, r.Width, r.Height, 0.35f, 0.42f, 0.52f, 0.22f, 1f);
        }

        private static void DrawGlassPanel(RectangleF r, float bgR, float bgG, float bgB, float bgA, float bdR, float bdG, float bdB, float bdA)
        {
            FillRect(r.X, r.Y, r.Width, r.Height, bgR, bgG, bgB, bgA);
            DrawRectOutline(r.X, r.Y, r.Width, r.Height, bdR, bdG, bdB, bdA, 1.2f);
        }

        private static void FillRect(float x, float y, float w, float h, float r, float g, float b, float a)
        {
            GlNative.glColor4f(r, g, b, a);
            GlNative.glBegin(GlNative.GL_QUADS);
            GlNative.glVertex2f(x, y);
            GlNative.glVertex2f(x + w, y);
            GlNative.glVertex2f(x + w, y + h);
            GlNative.glVertex2f(x, y + h);
            GlNative.glEnd();
        }

        private static void DrawRectOutline(float x, float y, float w, float h, float r, float g, float b, float a, float lineWidth)
        {
            GlNative.glLineWidth(lineWidth);
            GlNative.glColor4f(r, g, b, a);
            GlNative.glBegin(GlNative.GL_LINE_LOOP);
            GlNative.glVertex2f(x + 0.5f, y + 0.5f);
            GlNative.glVertex2f(x + w - 0.5f, y + 0.5f);
            GlNative.glVertex2f(x + w - 0.5f, y + h - 0.5f);
            GlNative.glVertex2f(x + 0.5f, y + h - 0.5f);
            GlNative.glEnd();
        }

        private void AddHit(RectangleF r, HudActionKind action, int param)
            => _hits.Add(new HudHitRegion { Bounds = r, Action = action, Param = param });

        private static int GetMaxTrainProgressPct(PlaytestRtsSystem rts, int ownerId, UnitKind unitKind, out int totalQueued)
        {
            totalQueued = 0;
            int maxPct = 0;
            for (int i = 0; i < rts.Units.Count; i++)
            {
                var u = rts.Units[i];
                if (u.OwnerId != ownerId || u.Hp <= 0 || u.IsUnderConstruction || u.TrainQueue.Count == 0) continue;
                for (int q = 0; q < u.TrainQueue.Count; q++)
                    if (u.TrainQueue[q] == unitKind) totalQueued++;
                if (u.TrainQueue[0] == unitKind && u.TrainTotalTicks > 0)
                {
                    int pct = ClampInt(u.TrainProgress * 100 / u.TrainTotalTicks, 0, 100);
                    if (pct > maxPct) maxPct = pct;
                }
            }
            return maxPct;
        }

        public static string GetBuildingKoreanName(UnitKind kind)
        {
            switch (kind)
            {
                case UnitKind.Base: return "본진";
                case UnitKind.Barracks: return "병영";
                case UnitKind.Range: return "사격장";
                case UnitKind.Factory: return "군수공장";
                case UnitKind.Turret: return "방어포탑";
                default: return kind.ToString();
            }
        }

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
            if (_minimapTerrainTex != 0)
            {
                _texTmp[0] = _minimapTerrainTex;
                GlNative.glDeleteTextures(1, _texTmp);
                _minimapTerrainTex = 0;
            }
            _cachedMiniTerrainRev = -1;
        }

        public void Dispose()
        {
            ReleaseGlResources();
            _text.Dispose();
        }

        #endregion
    }
}
