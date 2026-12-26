using System;
using System.Drawing;

namespace LockstepKit.Playtest.Rendering
{
    internal sealed partial class GlHudRenderer
    {
        private uint _lobbyPreviewTex;
        private int _cachedLobbyPreviewRev = -1;

        private void RenderFrontendScreen(int viewW, int viewH, GlHudState hud, float s)
        {
            switch (hud.Screen)
            {
                case AppScreen.Title:
                    RenderTitleScreen(viewW, viewH, hud, s);
                    break;
                case AppScreen.CampaignCutscene:
                    RenderCutsceneOverlay(viewW, viewH, hud, s);
                    break;
                case AppScreen.MultiMenu:
                    RenderMultiMenu(viewW, viewH, hud, s);
                    break;
                case AppScreen.MatchLobby:
                    RenderMatchLobby(viewW, viewH, hud, s);
                    break;
                case AppScreen.CampaignSelect:
                    RenderCampaignSelect(viewW, viewH, hud, s);
                    break;
            }

            if (!string.IsNullOrEmpty(hud.ToastText) && hud.ToastTimer > 0f)
                DrawToast(16f * s, 16f * s, hud.ToastText, s);
        }

        private void RenderTitleScreen(int viewW, int viewH, GlHudState hud, float s)
        {
            // 최초 진입 0.40초 시네마틱 페이드인 (어둠에서 디오라마가 서서히 열림)
            if (hud.TitleAnimTime < 0.42f)
            {
                float fadeA = Clamp(1f - hud.TitleAnimTime / 0.42f, 0f, 1f);
                FillRect(0, 0, viewW, viewH, 0.02f, 0.03f, 0.06f, fadeA * fadeA);
            }

            // 3진영 그랜드 등장 정렬 완료(3.85s~4.50s)에 맞춰 하단 메뉴가 부드럽게 슬라이드 업!
            float uiT = Clamp((hud.TitleAnimTime - 3.85f) / 0.65f, 0f, 1f);
            float uiEase = 1f - (1f - uiT) * (1f - uiT) * (1f - uiT);
            if (uiEase <= 0.01f) return;

            float slideOffset = (1f - uiEase) * 116f * s;
            FillRect(0, viewH - 116f * s + slideOffset, viewW, 116f * s, 0.02f, 0.04f, 0.08f, 0.56f * uiEase);

            // ── 하단 중앙 메인 메뉴 버튼 (캠페인 / 멀티플레이 / 빠른 관전 / 종료) ──
            float btnW = 176f * s;
            float btnH = 48f * s;
            float gap = 14f * s;
            float totalW = btnW * 4f + gap * 3f;
            float bx = (viewW - totalW) * 0.5f;
            float by = viewH - 84f * s + slideOffset;

            DrawTitleMenuButton(new RectangleF(bx, by, btnW, btnH), "캠페인", "3종족 미션 · 트리거 작전",
                hud.MousePos, s, 0.28f, 0.86f, 1.0f, HudActionKind.GoToScreen, (int)AppScreen.CampaignSelect);
            DrawTitleMenuButton(new RectangleF(bx + (btnW + gap), by, btnW, btnH), "멀티플레이", "매칭 로비 · 리플레이",
                hud.MousePos, s, 0.96f, 0.80f, 0.26f, HudActionKind.GoToScreen, (int)AppScreen.MultiMenu);
            DrawTitleMenuButton(new RectangleF(bx + (btnW + gap) * 2f, by, btnW, btnH), "빠른 관전", "8인 헌터 AI 대전",
                hud.MousePos, s, 0.48f, 0.94f, 0.58f, HudActionKind.StartAiVsAi, 0);
            DrawTitleMenuButton(new RectangleF(bx + (btnW + gap) * 3f, by, btnW, btnH), "종료", "프로그램 종료",
                hud.MousePos, s, 0.94f, 0.42f, 0.36f, HudActionKind.ExitApp, 0);
        }

        private void DrawTitleMenuButton(RectangleF r, string title, string sub, Point mouse, float s,
            float acR, float acG, float acB, HudActionKind action, int param)
        {
            bool hov = r.Contains(mouse.X, mouse.Y);
            DrawGlassPanel(r,
                hov ? 0.10f : 0.05f, hov ? 0.15f : 0.08f, hov ? 0.24f : 0.14f, hov ? 0.95f : 0.86f,
                acR, acG, acB, hov ? 1.0f : 0.62f);
            FillRect(r.X + 4f * s, r.Y + 4f * s, 4f * s, r.Height - 8f * s, acR, acG, acB, hov ? 1f : 0.72f);

            int fT = Math.Max(13, (int)Math.Round(15f * s));
            int fS = Math.Max(9, (int)Math.Round(10f * s));
            _text.DrawCentered(title, r.X + r.Width * 0.5f + 2f * s, r.Y + r.Height * 0.38f, fT, 0.96f, 0.98f, 1f, 1f, bold: true);
            _text.DrawCentered(sub, r.X + r.Width * 0.5f + 2f * s, r.Y + r.Height * 0.73f, fS, acR * 0.85f + 0.15f, acG * 0.85f + 0.15f, acB * 0.85f + 0.15f, 0.92f);
            AddHit(r, action, param);
        }

        private void RenderCutsceneOverlay(int viewW, int viewH, GlHudState hud, float s)
        {
            // 대사 없이 순수 시네마틱 레터박스 + 우하단 건너뛰기 버튼만 표시
            float barH = 74f * s * Clamp(hud.CutsceneLetterbox01, 0f, 1f);
            if (barH > 1f)
            {
                FillRect(0, 0, viewW, barH, 0.01f, 0.015f, 0.025f, 0.96f);
                FillRect(0, viewH - barH, viewW, barH, 0.01f, 0.015f, 0.025f, 0.96f);
            }

            float bw = 156f * s, bh = 32f * s;
            var skipR = new RectangleF(viewW - bw - 20f * s, viewH - Math.Max(barH * 0.5f + bh * 0.5f, bh + 16f * s), bw, bh);
            bool hov = skipR.Contains(hud.MousePos.X, hud.MousePos.Y);
            DrawGlassPanel(skipR, 0.06f, 0.10f, 0.16f, hov ? 0.95f : 0.75f, 0.36f, 0.88f, 1f, hov ? 0.95f : 0.55f);
            int f = Math.Max(10, (int)Math.Round(11f * s));
            _text.DrawCentered("[ESC / SPACE] 건너뛰기", skipR.X + skipR.Width * 0.5f, skipR.Y + skipR.Height * 0.5f, f, 0.92f, 0.96f, 1f, 0.95f, bold: true);
            AddHit(skipR, HudActionKind.SkipCutscene, 0);
        }

        private void DrawCampaignObjectivesPanel(float x, float y, GlHudState hud, float s)
        {
            var objs = hud.CampaignObjectives;
            if (objs == null || objs.Count == 0) return;

            float w = 310f * s;
            float rowH = 22f * s;
            float h = 34f * s + objs.Count * rowH + 8f * s;
            var panel = new RectangleF(x, y, w, h);
            DrawGlassPanel(panel, 0.04f, 0.07f, 0.13f, 0.86f, 0.30f, 0.84f, 1.0f, 0.78f);
            FillRect(x, y, w, 2.5f * s, 0.30f, 0.88f, 1.0f, 0.92f);

            int fTitle = Math.Max(10, (int)Math.Round(11.5f * s));
            int fRow = Math.Max(9, (int)Math.Round(10.5f * s));
            _text.Draw(hud.CampaignMissionTitle ?? "CAMPAIGN", x + 10f * s, y + 8f * s, fTitle, 0.98f, 0.84f, 0.28f, 1f, bold: true);

            float cy = y + 31f * s;
            for (int i = 0; i < objs.Count; i++)
            {
                var o = objs[i];
                float boxSz = 11f * s;
                float bx = x + 11f * s;
                float by = cy + 3f * s;
                if (o.IsCompleted)
                {
                    FillRect(bx, by, boxSz, boxSz, 0.24f, 0.88f, 0.52f, 0.95f);
                    _text.Draw(o.Text, x + 28f * s, cy, fRow, 0.58f, 0.94f, 0.72f, 0.92f);
                }
                else
                {
                    DrawRectOutline(bx, by, boxSz, boxSz, 0.42f, 0.84f, 1.0f, 0.88f, 1.2f);
                    _text.Draw(o.Text, x + 28f * s, cy, fRow, 0.92f, 0.96f, 1.0f, 0.98f, bold: true);
                }
                cy += rowH;
            }
        }

        private void DrawCampaignResultModal(int viewW, int viewH, GlHudState hud, float s)
        {
            FillRect(0, 0, viewW, viewH, 0.01f, 0.02f, 0.05f, 0.52f);
            bool win = hud.CampaignResult == 1;
            float pw = 420f * s, ph = 200f * s;
            var panel = new RectangleF((viewW - pw) * 0.5f, (viewH - ph) * 0.5f, pw, ph);
            DrawGlassPanel(panel, 0.04f, 0.07f, 0.13f, 0.95f,
                win ? 0.30f : 0.96f, win ? 0.90f : 0.36f, win ? 0.58f : 0.36f, 0.95f);

            int fH = Math.Max(18, (int)Math.Round(22f * s));
            int fSub = Math.Max(11, (int)Math.Round(12.5f * s));
            _text.DrawCentered(win ? "MISSION COMPLETE" : "MISSION FAILED",
                panel.X + pw * 0.5f, panel.Y + 42f * s, fH,
                win ? 0.42f : 1.0f, win ? 0.98f : 0.44f, win ? 0.66f : 0.40f, 1f, bold: true);
            _text.DrawCentered(hud.CampaignMissionTitle ?? "캠페인 작전",
                panel.X + pw * 0.5f, panel.Y + 78f * s, fSub, 0.90f, 0.95f, 1.0f, 0.95f);

            float bw = 164f * s, bh = 42f * s, gap = 16f * s;
            float bx = panel.X + (pw - (bw * 2 + gap)) * 0.5f;
            float by = panel.Bottom - bh - 24f * s;

            DrawTitleMenuButton(new RectangleF(bx, by, bw, bh), "다시 도전", "미션 처음부터 재시작",
                hud.MousePos, s, 0.28f, 0.86f, 1.0f, HudActionKind.StartCampaign, hud.CampaignMissionIndex);
            DrawTitleMenuButton(new RectangleF(bx + bw + gap, by, bw, bh), "미션 선택", "캠페인 목록으로",
                hud.MousePos, s, 0.96f, 0.80f, 0.26f, HudActionKind.GoToScreen, (int)AppScreen.CampaignSelect);
        }

        private void RenderCampaignSelect(int viewW, int viewH, GlHudState hud, float s)
        {
            FillRect(0, 0, viewW, viewH, 0.02f, 0.04f, 0.08f, 0.56f);

            float pw = Math.Min(viewW - 40f * s, 940f * s);
            float ph = Math.Min(viewH - 40f * s, 460f * s);
            var panel = new RectangleF((viewW - pw) * 0.5f, (viewH - ph) * 0.5f, pw, ph);
            DrawGlassPanel(panel, 0.04f, 0.07f, 0.12f, 0.94f, 0.32f, 0.86f, 1.0f, 0.92f);

            int fH = Math.Max(16, (int)Math.Round(19f * s));
            int fSub = Math.Max(10, (int)Math.Round(11f * s));
            _text.Draw("캠페인 작전 선택  ·  3 FACTION CAMPAIGN", panel.X + 22f * s, panel.Y + 18f * s, fH, 0.96f, 0.98f, 1f, 1f, bold: true);
            _text.Draw("각 미션은 트리거 이벤트 · 오프닝 컷신 · 실시간 증원 · 클리어 저장을 지원합니다",
                panel.X + 22f * s, panel.Y + 46f * s, fSub, 0.62f, 0.84f, 0.96f, 0.92f);
            FillRect(panel.X + 20f * s, panel.Y + 68f * s, pw - 40f * s, 1.5f, 0.30f, 0.82f, 1f, 0.40f);

            string[] titles = { "MISSION 01", "MISSION 02", "MISSION 03" };
            string[] names = { "협곡 전초기지", "십자 성소의 탈환", "군단의 대공세" };
            string[] races = { "테란 (수비 · 증원)", "프로토스 (성소 점령)", "저그 (군단 총력전)" };
            string[] maps = { "협곡 전초기지 (3P)", "십자 고지 전장 (4P)", "더 헌터 (4P)" };
            string[] desc1 = { "1차 연합 침공 방어 시", "중앙 십자 성소 점령 시", "저그 병력 20기 집결 시" };
            string[] desc2 = { "배틀크루저·탱크 증원!", "캐리어·아콘 워프인!", "울트라·가디언 각성!" };
            float[,] cols = { { 0.26f, 0.72f, 1.0f }, { 0.98f, 0.80f, 0.24f }, { 0.84f, 0.38f, 1.0f } };

            float cardGap = 16f * s;
            float cardW = (pw - 44f * s - cardGap * 2f) / 3f;
            float cardH = ph - 166f * s;
            float cx0 = panel.X + 22f * s;
            float cy0 = panel.Y + 84f * s;

            int fCardT = Math.Max(11, (int)Math.Round(12f * s));
            int fCardN = Math.Max(15, (int)Math.Round(17f * s));
            int fBody = Math.Max(10, (int)Math.Round(11f * s));

            for (int i = 0; i < 3; i++)
            {
                var cr = new RectangleF(cx0 + i * (cardW + cardGap), cy0, cardW, cardH);
                bool hov = cr.Contains(hud.MousePos.X, hud.MousePos.Y);
                bool cleared = (hud.CampaignClearedMask & (1 << i)) != 0;
                float r = cols[i, 0], g = cols[i, 1], b = cols[i, 2];

                DrawGlassPanel(cr,
                    hov ? 0.08f : 0.04f, hov ? 0.13f : 0.07f, hov ? 0.21f : 0.13f, hov ? 0.96f : 0.88f,
                    r, g, b, hov ? 1.0f : 0.65f);
                FillRect(cr.X, cr.Y, cr.Width, 4f * s, r, g, b, 0.96f);

                _text.Draw(titles[i], cr.X + 14f * s, cr.Y + 14f * s, fCardT, r, g, b, 1f, bold: true, mono: true);
                if (cleared)
                    _text.DrawRight("CLEARED", cr.Right - 14f * s, cr.Y + 14f * s, fCardT, 0.34f, 0.96f, 0.60f, 1f, bold: true, mono: true);

                _text.Draw(names[i], cr.X + 14f * s, cr.Y + 38f * s, fCardN, 0.96f, 0.98f, 1f, 1f, bold: true);
                _text.Draw(races[i], cr.X + 14f * s, cr.Y + 68f * s, fBody, r * 0.85f + 0.15f, g * 0.85f + 0.15f, b * 0.85f + 0.15f, 0.95f, bold: true);
                _text.Draw($"맵: {maps[i]}", cr.X + 14f * s, cr.Y + 90f * s, fBody, 0.72f, 0.84f, 0.94f, 0.90f);

                FillRect(cr.X + 14f * s, cr.Y + 116f * s, cr.Width - 28f * s, 1f, r, g, b, 0.30f);
                _text.Draw("트리거 이벤트", cr.X + 14f * s, cr.Y + 126f * s, fBody, 0.62f, 0.78f, 0.90f, 0.90f);
                _text.Draw(desc1[i], cr.X + 14f * s, cr.Y + 148f * s, fBody, 0.92f, 0.96f, 1f, 0.96f, bold: true);
                _text.Draw(desc2[i], cr.X + 14f * s, cr.Y + 168f * s, fBody, 0.98f, 0.88f, 0.44f, 0.98f, bold: true);

                var startBtn = new RectangleF(cr.X + 14f * s, cr.Bottom - 44f * s, cr.Width - 28f * s, 32f * s);
                FillRect(startBtn.X, startBtn.Y, startBtn.Width, startBtn.Height, r * (hov ? 0.34f : 0.22f), g * (hov ? 0.34f : 0.22f), b * (hov ? 0.34f : 0.22f), 0.92f);
                DrawRectOutline(startBtn.X, startBtn.Y, startBtn.Width, startBtn.Height, r, g, b, hov ? 1f : 0.75f, 1.2f);
                _text.DrawCentered(cleared ? "다시 출격" : "작전 출격", startBtn.X + startBtn.Width * 0.5f, startBtn.Y + startBtn.Height * 0.5f, fCardT, 0.98f, 0.99f, 1f, 1f, bold: true);

                AddHit(cr, HudActionKind.StartCampaign, i);
            }

            var backR = new RectangleF(panel.X + 22f * s, panel.Bottom - 56f * s, 130f * s, 36f * s);
            DrawCompactSlot(backR, "ESC", "타이틀로", false, backR.Contains(hud.MousePos.X, hud.MousePos.Y), s);
            AddHit(backR, HudActionKind.GoToScreen, (int)AppScreen.Title);
        }

        private void RenderMultiMenu(int viewW, int viewH, GlHudState hud, float s)
        {
            FillRect(0, 0, viewW, viewH, 0.02f, 0.04f, 0.08f, 0.52f);

            float pw = 420f * s, ph = 290f * s;
            var panel = new RectangleF((viewW - pw) * 0.5f, (viewH - ph) * 0.5f, pw, ph);
            DrawGlassPanel(panel, 0.04f, 0.07f, 0.12f, 0.94f, 0.34f, 0.86f, 1.0f, 0.90f);

            int fH = Math.Max(16, (int)Math.Round(19f * s));
            _text.DrawCentered("멀티플레이", panel.X + pw * 0.5f, panel.Y + 32f * s, fH, 0.96f, 0.98f, 1f, 1f, bold: true);
            FillRect(panel.X + 24f * s, panel.Y + 54f * s, pw - 48f * s, 1.5f, 0.30f, 0.82f, 1f, 0.45f);

            float bw = pw - 56f * s, bh = 52f * s, bx = panel.X + 28f * s, by = panel.Y + 72f * s;
            DrawTitleMenuButton(new RectangleF(bx, by, bw, bh), "매칭 로비", "방 설정 · 팀/종족 · 실시간 맵 미리보기",
                hud.MousePos, s, 0.30f, 0.92f, 0.64f, HudActionKind.GoToScreen, (int)AppScreen.MatchLobby);

            string repSub = hud.HasRecordedReplay ? "최근 경기 락스텝 리플레이 재생" : "최근 경기 기록 없음 (대전 후 재생 가능)";
            DrawTitleMenuButton(new RectangleF(bx, by + bh + 12f * s, bw, bh), "리플레이 보기", repSub,
                hud.MousePos, s, 0.36f, 0.84f, 1.0f, HudActionKind.StartReplay, 0);

            DrawTitleMenuButton(new RectangleF(bx, by + (bh + 12f * s) * 2f, bw, 42f * s), "타이틀로 돌아가기", "메인 화면",
                hud.MousePos, s, 0.62f, 0.70f, 0.82f, HudActionKind.GoToScreen, (int)AppScreen.Title);
        }

        private void RenderMatchLobby(int viewW, int viewH, GlHudState hud, float s)
        {
            FillRect(0, 0, viewW, viewH, 0.02f, 0.04f, 0.08f, 0.62f);

            float pw = Math.Min(viewW - 36f * s, 940f * s);
            float ph = Math.Min(viewH - 36f * s, 600f * s);
            var panel = new RectangleF((viewW - pw) * 0.5f, (viewH - ph) * 0.5f, pw, ph);
            DrawGlassPanel(panel, 0.04f, 0.07f, 0.12f, 0.95f, 0.34f, 0.86f, 1.0f, 0.92f);

            int fTitle = Math.Max(15, (int)Math.Round(18f * s));
            int fSub = Math.Max(10, (int)Math.Round(11.5f * s));
            int fSmall = Math.Max(9, (int)Math.Round(10.5f * s));

            _text.Draw("매칭 로비 · 방 설정", panel.X + 22f * s, panel.Y + 16f * s, fTitle, 0.96f, 0.98f, 1f, 1f, bold: true);
            _text.Draw("맵·팀·종족을 설정하고 즉시 대전을 시작하세요", panel.X + 206f * s, panel.Y + 21f * s, fSmall, 0.64f, 0.78f, 0.90f, 0.9f);
            FillRect(panel.X + 18f * s, panel.Y + 48f * s, pw - 36f * s, 1.5f, 0.28f, 0.76f, 0.95f, 0.42f);

            float leftW = pw * 0.58f;
            float rightW = pw - leftW - 48f * s;
            float lx = panel.X + 20f * s;
            float rx = lx + leftW + 14f * s;
            float topY = panel.Y + 60f * s;

            // ── 좌측 상단: 방 설정 5버튼 (맵 · 인원 · 팀전 프리셋 · 속도 · 안개) ──
            float optH = 34f * s;
            float halfW = (leftW - 8f * s) * 0.5f;
            var rMap = new RectangleF(lx, topY, leftW, optH);
            DrawCompactSlot(rMap, "MAP", $"맵: {TerrainMap.GetMapKoreanName(hud.LobbyMap)}", true, rMap.Contains(hud.MousePos.X, hud.MousePos.Y), s);
            AddHit(rMap, HudActionKind.LobbyCycleMap, 0);

            float y2 = topY + optH + 6f * s;
            var rPop = new RectangleF(lx, y2, halfW, optH);
            DrawCompactSlot(rPop, null, $"인원: {hud.LobbyPlayerCount}인", false, rPop.Contains(hud.MousePos.X, hud.MousePos.Y), s);
            AddHit(rPop, HudActionKind.LobbyCyclePlayers, 0);

            bool isTeamMode = hud.LobbyTeams[1] > 0;
            var rTeam = new RectangleF(lx + halfW + 8f * s, y2, halfW, optH);
            DrawCompactSlot(rTeam, null, isTeamMode ? "모드: 팀전 (1팀 vs 2팀)" : "모드: 개인전 (FFA)", isTeamMode, rTeam.Contains(hud.MousePos.X, hud.MousePos.Y), s);
            AddHit(rTeam, HudActionKind.LobbyToggleTeamPreset, 0);

            float y3 = y2 + optH + 6f * s;
            var rSpd = new RectangleF(lx, y3, halfW, optH);
            DrawCompactSlot(rSpd, null, $"게임 속도: {hud.LobbySpeed}x", hud.LobbySpeed > 1, rSpd.Contains(hud.MousePos.X, hud.MousePos.Y), s);
            AddHit(rSpd, HudActionKind.LobbyToggleSpeed, 0);

            var rFog = new RectangleF(lx + halfW + 8f * s, y3, halfW, optH);
            DrawCompactSlot(rFog, null, $"전장의 안개: {(hud.LobbyFog ? "ON" : "OFF")}", hud.LobbyFog, rFog.Contains(hud.MousePos.X, hud.MousePos.Y), s);
            AddHit(rFog, HudActionKind.LobbyToggleFog, 0);

            // ── 좌측 하단: 플레이어 슬롯 (P1..PN) — 종족 / 팀 개별 설정 ──
            float slotTop = y3 + optH + 14f * s;
            _text.Draw("플레이어 슬롯 (종족 · 팀 클릭 변경)", lx, slotTop, fSub, 0.72f, 0.86f, 0.98f, 1f, bold: true);
            slotTop += 20f * s;

            float rowH = 34f * s;
            float rowGap = 4f * s;
            int maxSlots = Math.Max(2, Math.Min(PlaytestRtsSystem.MaxPlayers, hud.LobbyPlayerCount));
            for (int p = 1; p <= maxSlots; p++)
            {
                float ry = slotTop + (p - 1) * (rowH + rowGap);
                if (ry + rowH > panel.Bottom - 62f * s) break;

                OpenGlViewport.GetPlayerRgb(p, out float pr, out float pg, out float pb);
                var rowR = new RectangleF(lx, ry, leftW, rowH);
                FillRect(rowR.X, rowR.Y, rowR.Width, rowR.Height, 0.07f, 0.11f, 0.18f, 0.86f);
                FillRect(rowR.X + 4f * s, rowR.Y + 5f * s, 5f * s, rowH - 10f * s, pr, pg, pb, 0.98f);
                _text.Draw(p == 1 ? "P1  나 (플레이어)" : $"P{p}  AI 사령관", rowR.X + 16f * s, ry + 8f * s, fSub, 0.94f, 0.97f, 1f, 1f, bold: p == 1);

                // 종족 버튼
                float raceW = 112f * s;
                float teamW = 88f * s;
                var raceR = new RectangleF(rowR.Right - raceW - teamW - 12f * s, ry + 3f * s, raceW, rowH - 6f * s);
                var teamR = new RectangleF(rowR.Right - teamW - 4f * s, ry + 3f * s, teamW, rowH - 6f * s);

                string raceName = StarCraftSpecs.GetRaceKoreanName(hud.LobbyRaces[p]);
                DrawCompactSlot(raceR, null, raceName, true, raceR.Contains(hud.MousePos.X, hud.MousePos.Y), s);
                AddHit(raceR, HudActionKind.LobbyCycleSlotRace, p);

                int tm = hud.LobbyTeams[p];
                string tmName = tm == 0 ? "FFA" : $"{tm}팀";
                DrawCompactSlot(teamR, null, tmName, tm > 0, teamR.Contains(hud.MousePos.X, hud.MousePos.Y), s, warn: tm == 2);
                AddHit(teamR, HudActionKind.LobbyCycleSlotTeam, p);
            }

            // ── 우측: 실시간 맵 미리보기 (TerrainMap + 스타팅 포인트) ──
            float mapSz = Math.Min(rightW, ph - 210f * s);
            var mapBox = new RectangleF(rx + (rightW - mapSz) * 0.5f, topY, mapSz, mapSz);
            DrawLobbyMapPreview(mapBox, hud);

            float infoY = mapBox.Bottom + 12f * s;
            _text.Draw(TerrainMap.GetMapKoreanName(hud.LobbyMap), rx, infoY, fSub, 0.95f, 0.98f, 1f, 1f, bold: true);
            string mapDesc = hud.LobbyMap == MapKind.CanyonOutpost
                ? "256×256 · 북쪽 고지대 요새 vs 남쪽 협곡 침공"
                : (hud.LobbyMap == MapKind.CrossArena4P
                    ? "256×256 · 4방 대칭 고지대 · 중앙 왕좌 고지"
                    : "256×256 · 8인 방사형 해안 군도 · 중앙 리치 자원");
            _text.Draw(mapDesc, rx, infoY + 20f * s, fSmall, 0.68f, 0.80f, 0.92f, 0.92f);

            // ── 하단 액션 바: 뒤로 / 게임 시작 ──
            float footY = panel.Bottom - 54f * s;
            var backR = new RectangleF(panel.X + 20f * s, footY, 130f * s, 40f * s);
            DrawCompactSlot(backR, "ESC", "뒤로", false, backR.Contains(hud.MousePos.X, hud.MousePos.Y), s);
            AddHit(backR, HudActionKind.GoToScreen, (int)AppScreen.MultiMenu);

            var startR = new RectangleF(panel.Right - 210f * s, footY, 190f * s, 40f * s);
            DrawTitleMenuButton(startR, "게임 시작", "락스텝 매치 진입",
                hud.MousePos, s, 0.28f, 0.95f, 0.58f, HudActionKind.LobbyStartMatch, 0);
        }

        private void DrawLobbyMapPreview(RectangleF box, GlHudState hud)
        {
            FillRect(box.X - 3, box.Y - 3, box.Width + 6, box.Height + 6, 0.02f, 0.04f, 0.07f, 0.95f);
            DrawRectOutline(box.X - 3, box.Y - 3, box.Width + 6, box.Height + 6, 0.34f, 0.84f, 1.0f, 0.85f, 1.5f);

            var terrain = hud.LobbyPreviewTerrain;
            if (terrain != null)
            {
                if (_lobbyPreviewTex == 0 || _cachedLobbyPreviewRev != terrain.Revision)
                    UploadLobbyPreviewTexture(terrain);

                if (_lobbyPreviewTex != 0)
                {
                    GlNative.glEnable(GlNative.GL_TEXTURE_2D);
                    GlNative.glBindTexture(GlNative.GL_TEXTURE_2D, _lobbyPreviewTex);
                    GlNative.glColor4f(1f, 1f, 1f, 1f);
                    GlNative.glBegin(GlNative.GL_QUADS);
                    GlNative.glTexCoord2f(0f, 0f); GlNative.glVertex2f(box.X, box.Y);
                    GlNative.glTexCoord2f(1f, 0f); GlNative.glVertex2f(box.Right, box.Y);
                    GlNative.glTexCoord2f(1f, 1f); GlNative.glVertex2f(box.Right, box.Bottom);
                    GlNative.glTexCoord2f(0f, 1f); GlNative.glVertex2f(box.X, box.Bottom);
                    GlNative.glEnd();
                    GlNative.glBindTexture(GlNative.GL_TEXTURE_2D, 0);
                    GlNative.glDisable(GlNative.GL_TEXTURE_2D);
                }
            }

            // 스타팅 포인트 마커 표시 (플레이어 컬러 + 번호)
            int players = Math.Max(2, Math.Min(PlaytestRtsSystem.MaxPlayers, hud.LobbyPlayerCount));
            int[,] canyonPts = { { 128, 50 }, { 74, 204 }, { 182, 204 }, { 42, 52 }, { 214, 52 }, { 42, 210 }, { 214, 210 }, { 128, 214 } };
            int[] hunterSlots = players <= 2 ? new[] { 0, 4 } : (players <= 4 ? new[] { 0, 2, 4, 6 } : new[] { 0, 1, 2, 3, 4, 5, 6, 7 });

            for (int i = 0; i < players; i++)
            {
                int pid = i + 1;
                float tx, tz;
                if (hud.LobbyMap == MapKind.CanyonOutpost)
                {
                    tx = canyonPts[i, 0]; tz = canyonPts[i, 1];
                }
                else
                {
                    var hb = TerrainMap.HuntersBases[hunterSlots[i % hunterSlots.Length]];
                    tx = hb.MainX; tz = hb.MainY;
                }
                float px = box.X + (tx / TerrainMap.Width) * box.Width;
                float py = box.Y + (tz / TerrainMap.Height) * box.Height;
                OpenGlViewport.GetPlayerRgb(pid, out float pr, out float pg, out float pb);
                FillRect(px - 6f, py - 6f, 12f, 12f, 0.02f, 0.04f, 0.08f, 0.88f);
                FillRect(px - 4.5f, py - 4.5f, 9f, 9f, pr, pg, pb, 1f);
                _text.DrawCentered(pid.ToString(), px, py, 9, 0.04f, 0.06f, 0.10f, 1f, bold: true, mono: true);
            }
        }

        private void UploadLobbyPreviewTexture(TerrainMap terrain)
        {
            _cachedLobbyPreviewRev = terrain.Revision;
            if (_lobbyPreviewTex == 0)
            {
                GlNative.glGenTextures(1, _texTmp);
                _lobbyPreviewTex = _texTmp[0];
            }
            const int w = TerrainMap.Width, h = TerrainMap.Height;
            var rgba = new byte[w * h * 4];
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    var t = terrain.GetTile(x, y);
                    int lv = terrain.GetHeight(x, y);
                    byte r, g, b;
                    if (t == TileTerrain.DeepWater) { r = 18; g = 42; b = 68; }
                    else if (t == TileTerrain.ShallowWater) { r = 38; g = 74; b = 98; }
                    else if (t == TileTerrain.Obstacle) { r = 112; g = 118; b = 126; }
                    else if (t == TileTerrain.Ramp) { r = 104; g = 156; b = 72; }
                    else if (lv >= 2) { r = 108; g = 166; b = 74; }
                    else { r = 86; g = 136; b = 60; }
                    int idx = (y * w + x) * 4;
                    rgba[idx] = r; rgba[idx + 1] = g; rgba[idx + 2] = b; rgba[idx + 3] = 255;
                }
            }
            GlNative.glBindTexture(GlNative.GL_TEXTURE_2D, _lobbyPreviewTex);
            GlNative.glTexParameteri(GlNative.GL_TEXTURE_2D, GlNative.GL_TEXTURE_MIN_FILTER, GlNative.GL_LINEAR);
            GlNative.glTexParameteri(GlNative.GL_TEXTURE_2D, GlNative.GL_TEXTURE_MAG_FILTER, GlNative.GL_LINEAR);
            GlNative.glTexParameteri(GlNative.GL_TEXTURE_2D, GlNative.GL_TEXTURE_WRAP_S, GlNative.GL_CLAMP_TO_EDGE);
            GlNative.glTexParameteri(GlNative.GL_TEXTURE_2D, GlNative.GL_TEXTURE_WRAP_T, GlNative.GL_CLAMP_TO_EDGE);
            var pin = System.Runtime.InteropServices.GCHandle.Alloc(rgba, System.Runtime.InteropServices.GCHandleType.Pinned);
            try
            {
                GlNative.glTexImage2D(GlNative.GL_TEXTURE_2D, 0, (int)GlNative.GL_RGBA, w, h, 0, GlNative.GL_RGBA, GlNative.GL_UNSIGNED_BYTE, pin.AddrOfPinnedObject());
            }
            finally
            {
                pin.Free();
            }
            GlNative.glBindTexture(GlNative.GL_TEXTURE_2D, 0);
        }
    }
}
