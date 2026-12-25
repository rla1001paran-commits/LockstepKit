using System;
using System.Drawing;

namespace LockstepKit.Playtest.Rendering
{
    /// <summary>제로 이미지 2D 벡터 글리프 (선·삼각형만으로 그리는 HUD 기호).</summary>
    internal enum HudGlyph : byte
    {
        Move, Attack, Spread, Hold, Retreat, Special,
        Hammer, HammerPlus, Flag, Flask, Menu, Demolish, Cross, Repair, PlusOne,
        Sword, Shield, Mineral, Gas, Speed,
        Early, Mid, Air, Balance,
    }

    internal sealed partial class GlHudRenderer
    {
        #region 3D 아이콘 예약 헬퍼

        private void QueueUnitIcon(UnitKind kind, int owner, float cx, float cy, float sz,
            bool ghost = false, float build01 = 1f, int layer = 0, bool turntable = false, int sourceUnitId = 0, bool highlighted = false)
        {
            _iconSlots3D.Add(new Hud3DIconSlot
            {
                Kind = Hud3DIconKind.Unit,
                UnitKind = kind,
                OwnerId = owner,
                CenterX = cx,
                CenterY = cy,
                SizePx = sz,
                Ghost = ghost,
                UnderConstruction = build01 < 0.999f,
                Build01 = build01,
                Layer = layer,
                Turntable = turntable,
                SourceUnitId = sourceUnitId,
                Highlighted = highlighted,
            });
        }

        /// <summary>앵커 영역에 마우스가 올라가 있으면 이름표(툴팁 필)를 예약 (먼저 예약된 것 우선).</summary>
        private void RequestHoverPill(RectangleF anchor, string text, float r, float g, float b, GlHudState hud)
        {
            if (_hoverPillValid || hud.SessionPopupOpen || string.IsNullOrEmpty(text)) return;
            if (!anchor.Contains(hud.MousePos.X, hud.MousePos.Y)) return;
            _hoverPillValid = true;
            _hoverPillText = text;
            _hoverPillX = anchor.X + anchor.Width * 0.5f;
            _hoverPillBelow = anchor.Y < 70f;
            _hoverPillY = _hoverPillBelow ? anchor.Bottom + 6f : anchor.Y - 6f;
            _hoverPillR = r; _hoverPillG = g; _hoverPillB = b;
        }

        /// <summary>[미네랄 글리프] cA  [가스 글리프] cB 를 한 줄로 그리고 전체 폭을 반환.</summary>
        private float DrawCostInline(float x, float cy, int cA, int cB, int font, float s, bool afford = true)
        {
            float gsz = font + 3f * s;
            float tr = afford ? 0.80f : 1f, tg = afford ? 0.94f : 0.52f, tb = afford ? 1f : 0.48f;
            float cx = x;
            DrawGlyph(HudGlyph.Mineral, cx + gsz * 0.5f, cy, gsz, 0.24f, 0.86f, 1f, 1f);
            cx += gsz + 1f * s;
            string a = cA.ToString();
            _text.Draw(a, cx, cy - font * 0.55f, font, tr, tg, tb, 1f, bold: true, mono: true);
            cx += _text.Measure(a, font, bold: true, mono: true).Width + 4f * s;
            if (cB > 0)
            {
                DrawGlyph(HudGlyph.Gas, cx + gsz * 0.5f, cy, gsz, 0.24f, 0.92f, 0.56f, 1f);
                cx += gsz + 1f * s;
                string bS = cB.ToString();
                _text.Draw(bS, cx, cy - font * 0.55f, font, tr, tg, tb, 1f, bold: true, mono: true);
                cx += _text.Measure(bS, font, bold: true, mono: true).Width;
            }
            return cx - x;
        }

        #endregion

        #region 글리프 버튼

        #region 둥근 미니어쳐 토이-블록 프레임 프리미티브 (이미지 0장)

        private static void EmitRoundedPerimeter(float x, float y, float w, float h, float rad, float rTop, float gTop, float bTop, float aTop, float rBot, float gBot, float bBot, float aBot)
        {
            float r = Math.Min(rad, Math.Min(w, h) * 0.48f);
            if (r < 1f) r = 1f;
            float invH = 1f / Math.Max(1f, h);
            const int segs = 5;
            float[] cx = { x + w - r, x + w - r, x + r, x + r };
            float[] cy = { y + r, y + h - r, y + h - r, y + r };
            float[] a0 = { -1.5707963f, 0f, 1.5707963f, 3.1415926f };
            for (int c = 0; c < 4; c++)
            {
                for (int i = 0; i <= segs; i++)
                {
                    float ang = a0[c] + (1.5707963f * i / segs);
                    float px = cx[c] + (float)Math.Cos(ang) * r;
                    float py = cy[c] + (float)Math.Sin(ang) * r;
                    float t = Clamp((py - y) * invH, 0f, 1f);
                    GlNative.glColor4f(rTop + (rBot - rTop) * t, gTop + (gBot - gTop) * t, bTop + (bBot - bTop) * t, aTop + (aBot - aTop) * t);
                    GlNative.glVertex2f(px, py);
                }
            }
        }

        private static void FillRoundedRect(float x, float y, float w, float h, float rad,
            float rTop, float gTop, float bTop, float aTop,
            float rBot, float gBot, float bBot, float aBot)
        {
            GlNative.glBegin(GlNative.GL_TRIANGLE_FAN);
            GlNative.glColor4f((rTop + rBot) * 0.5f, (gTop + gBot) * 0.5f, (bTop + bBot) * 0.5f, (aTop + aBot) * 0.5f);
            GlNative.glVertex2f(x + w * 0.5f, y + h * 0.5f);
            EmitRoundedPerimeter(x, y, w, h, rad, rTop, gTop, bTop, aTop, rBot, gBot, bBot, aBot);
            // 마지막 점 닫기
            float r = Math.Min(rad, Math.Min(w, h) * 0.48f);
            GlNative.glColor4f(rTop, gTop, bTop, aTop);
            GlNative.glVertex2f(x + w - r, y);
            GlNative.glEnd();
        }

        private static void DrawRoundedOutline(float x, float y, float w, float h, float rad,
            float rTop, float gTop, float bTop, float aTop,
            float rBot, float gBot, float bBot, float aBot, float lw)
        {
            GlNative.glLineWidth(lw);
            GlNative.glBegin(GlNative.GL_LINE_LOOP);
            EmitRoundedPerimeter(x, y, w, h, rad, rTop, gTop, bTop, aTop, rBot, gBot, bBot, aBot);
            GlNative.glEnd();
        }

        private static void DrawButtonBg(RectangleF r, bool active, bool toggleOn, bool warn, bool hover)
        {
            float bgR = 0.14f, bgG = 0.18f, bgB = 0.26f, bgA = 0.92f;
            float bdR = 0.78f, bdG = 0.76f, bdB = 0.70f, bdA = 0.52f;
            if (active) { bgR = 0.10f; bgG = 0.48f; bgB = 0.66f; bgA = 0.96f; bdR = 0.38f; bdG = 0.88f; bdB = 1.0f; bdA = 0.96f; }
            else if (warn) { bgR = 0.54f; bgG = 0.25f; bgB = 0.10f; bgA = 0.94f; bdR = 1.0f; bdG = 0.78f; bdB = 0.30f; bdA = 0.92f; }
            else if (toggleOn) { bgR = 0.12f; bgG = 0.45f; bgB = 0.26f; bgA = 0.94f; bdR = 0.36f; bdG = 0.92f; bdB = 0.58f; bdA = 0.90f; }
            else if (hover) { bgR = 0.22f; bgG = 0.28f; bgB = 0.39f; bgA = 0.96f; bdR = 0.92f; bdG = 0.88f; bdB = 0.78f; bdA = 0.85f; }

            float rad = Math.Min(7f, Math.Min(r.Width, r.Height) * 0.24f);
            // 입체 키캡 하단 턱 (장난감 버튼 두께감!)
            FillRoundedRect(r.X, r.Y + 1.5f, r.Width, r.Height + 1.5f, rad,
                bgR * 0.40f, bgG * 0.40f, bgB * 0.45f, 0.92f,
                0.03f, 0.05f, 0.09f, 0.95f);
            // 상단 따뜻한 광택 → 하단 깊은 음영 그라데이션 본체
            FillRoundedRect(r.X, r.Y, r.Width, r.Height - 1.5f, rad,
                Math.Min(1f, bgR + 0.08f), Math.Min(1f, bgG + 0.08f), Math.Min(1f, bgB + 0.06f), bgA,
                bgR * 0.72f, bgG * 0.74f, bgB * 0.78f, bgA);
            // 둥근 베벨 테두리 (상단 밝음 → 하단 어두움)
            DrawRoundedOutline(r.X + 0.5f, r.Y + 0.5f, r.Width - 1f, r.Height - 2.5f, rad,
                bdR, bdG, bdB, bdA,
                bdR * 0.25f, bdG * 0.28f, bdB * 0.35f, bdA * 0.8f, active ? 1.8f : 1.3f);
        }

        #endregion

        /// <summary>키캡 + 중앙 벡터 글리프 버튼. 이름·설명은 호버 이름표로만 표시.</summary>
        private void DrawGlyphButton(RectangleF r, string key, HudGlyph glyph, string pill, bool active, bool toggleOn, bool warn, GlHudState hud, float s,
            float gr = 0.92f, float gg = 0.96f, float gb = 1f, string caption = null)
        {
            bool hover = r.Contains(hud.MousePos.X, hud.MousePos.Y);
            DrawButtonBg(r, active, toggleOn, warn, hover);
            float left = r.X + 4f * s;
            if (!string.IsNullOrEmpty(key))
                left += DrawKeycap(r.X + 5f * s, r.Y + (r.Height - 16f * s) * 0.5f, key, s) + 3f * s;
            float areaW = r.Right - left;
            float gsz = Math.Min(areaW - 4f * s, r.Height - 12f * s) * (hover ? 1.08f : 1f);
            float gcx = left + areaW * 0.5f;
            float gcy = r.Y + r.Height * (caption != null ? 0.40f : 0.5f);
            if (caption != null) gsz *= 0.82f;
            DrawGlyph(glyph, gcx, gcy, gsz, gr, gg, gb, 1f);
            if (caption != null)
            {
                int f = Math.Max(8, (int)Math.Round(9f * s));
                _text.DrawCentered(caption, gcx, r.Bottom - f * 0.5f - 4f * s, f, 0.80f, 0.88f, 0.96f, 1f, bold: true, mono: true);
            }
            RequestHoverPill(r, pill, gr, gg, gb, hud);
        }

        /// <summary>작은 프리셋 슬롯: 모서리 키캡 + 중앙 글리프.</summary>
        private void DrawGlyphSlot(RectangleF r, string key, HudGlyph glyph, string pill, GlHudState hud, float s)
        {
            bool hover = r.Contains(hud.MousePos.X, hud.MousePos.Y);
            DrawCompactSlotBg(r, hover, s, key);
            DrawGlyph(glyph, r.X + r.Width * 0.5f + 5f * s, r.Y + r.Height * 0.5f, r.Height - 9f * s, 0.92f, 0.86f, 0.52f, 1f);
            RequestHoverPill(r, pill, 0.98f, 0.80f, 0.30f, hud);
        }

        private void DrawCompactSlotBg(RectangleF r, bool hover, float s, string key)
        {
            DrawButtonBg(r, false, false, false, hover);
            if (!string.IsNullOrEmpty(key))
                DrawKeycap(r.X + 3f, r.Y + (r.Height - 16f * s * 0.82f) * 0.5f, key, s * 0.82f);
        }

        #endregion

        #region 2D 벡터 글리프 (선·삼각형만 사용)

        private static void ThickLine(float x0, float y0, float x1, float y1, float th)
        {
            float dx = x1 - x0, dy = y1 - y0;
            float len = (float)Math.Sqrt(dx * dx + dy * dy);
            if (len < 0.001f) return;
            float nx = -dy / len * th * 0.5f, ny = dx / len * th * 0.5f;
            GlNative.glBegin(GlNative.GL_QUADS);
            GlNative.glVertex2f(x0 + nx, y0 + ny); GlNative.glVertex2f(x1 + nx, y1 + ny);
            GlNative.glVertex2f(x1 - nx, y1 - ny); GlNative.glVertex2f(x0 - nx, y0 - ny);
            GlNative.glEnd();
        }

        private static void FillTri(float ax, float ay, float bx, float by, float cx, float cy)
        {
            GlNative.glBegin(GlNative.GL_TRIANGLES);
            GlNative.glVertex2f(ax, ay); GlNative.glVertex2f(bx, by); GlNative.glVertex2f(cx, cy);
            GlNative.glEnd();
        }

        /// <summary>단위 좌표(-1..1) 다각형을 중심 팬으로 채움.</summary>
        private static void FillPolyFan(float cx, float cy, float h, float[] pts, float fx = 0f, float fy = 0f)
        {
            GlNative.glBegin(GlNative.GL_TRIANGLES);
            int n = pts.Length / 2;
            for (int i = 0; i < n; i++)
            {
                int j = (i + 1) % n;
                GlNative.glVertex2f(cx + fx * h, cy + fy * h);
                GlNative.glVertex2f(cx + pts[i * 2] * h, cy + pts[i * 2 + 1] * h);
                GlNative.glVertex2f(cx + pts[j * 2] * h, cy + pts[j * 2 + 1] * h);
            }
            GlNative.glEnd();
        }

        private static void OutlinePoly(float cx, float cy, float h, float[] pts, float th)
        {
            int n = pts.Length / 2;
            for (int i = 0; i < n; i++)
            {
                int j = (i + 1) % n;
                ThickLine(cx + pts[i * 2] * h, cy + pts[i * 2 + 1] * h, cx + pts[j * 2] * h, cy + pts[j * 2 + 1] * h, th);
            }
        }

        private static void Arrow(float x0, float y0, float x1, float y1, float th, float head)
        {
            float dx = x1 - x0, dy = y1 - y0;
            float len = (float)Math.Sqrt(dx * dx + dy * dy);
            if (len < 0.001f) return;
            float ux = dx / len, uy = dy / len;
            float bx = x1 - ux * head, by = y1 - uy * head;
            ThickLine(x0, y0, bx, by, th);
            FillTri(x1, y1, bx - uy * head * 0.62f, by + ux * head * 0.62f, bx + uy * head * 0.62f, by - ux * head * 0.62f);
        }

        private static void Chevron(float cx, float cy, float h, float th)
        {
            ThickLine(cx - h, cy + h * 0.5f, cx, cy - h * 0.5f, th);
            ThickLine(cx, cy - h * 0.5f, cx + h, cy + h * 0.5f, th);
        }

        private static readonly float[] ShieldPts = { -0.58f, -0.70f, 0.58f, -0.70f, 0.58f, -0.05f, 0f, 0.78f, -0.58f, -0.05f };
        private static readonly float[] HexPts = { 0f, -0.72f, 0.62f, -0.36f, 0.62f, 0.36f, 0f, 0.72f, -0.62f, 0.36f, -0.62f, -0.36f };
        private static readonly float[] SparklePts = { 0f, -0.85f, 0.2f, -0.2f, 0.85f, 0f, 0.2f, 0.2f, 0f, 0.85f, -0.2f, 0.2f, -0.85f, 0f, -0.2f, -0.2f };
        private static readonly float[] JetPts = { 0f, -0.80f, 0.72f, 0.58f, 0f, 0.26f, -0.72f, 0.58f };
        private static readonly float[] FlaskPts = { -0.16f, -0.78f, 0.16f, -0.78f, 0.16f, -0.22f, 0.62f, 0.70f, -0.62f, 0.70f, -0.16f, -0.22f };
        private static readonly float[] FlaskLiquid = { -0.40f, 0.26f, 0.40f, 0.26f, 0.62f, 0.70f, -0.62f, 0.70f };
        private static readonly float[] BurstPts = BuildStar(8, 0.86f, 0.38f);

        private static float[] BuildStar(int points, float outer, float inner)
        {
            var p = new float[points * 4];
            for (int i = 0; i < points * 2; i++)
            {
                double a = -Math.PI / 2 + i * Math.PI / points;
                float rr = (i & 1) == 0 ? outer : inner;
                p[i * 2] = (float)Math.Cos(a) * rr;
                p[i * 2 + 1] = (float)Math.Sin(a) * rr;
            }
            return p;
        }

        /// <summary>sz = 글리프 전체 크기(px). 이미지 0장, 선·삼각형 몇 개로 그림.</summary>
        private static void DrawGlyph(HudGlyph g, float cx, float cy, float sz, float r, float gg, float b, float a)
        {
            float h = sz * 0.5f;
            float th = Math.Max(1.6f, sz * 0.11f);
            GlNative.glColor4f(r, gg, b, a);
            switch (g)
            {
                case HudGlyph.Move:
                    Arrow(cx - h * 0.62f, cy + h * 0.62f, cx + h * 0.70f, cy - h * 0.70f, th, h * 0.62f);
                    GlNative.glColor4f(r, gg, b, a * 0.55f);
                    DrawCircleOutline2D(cx - h * 0.62f, cy + h * 0.62f, h * 0.22f, r, gg, b, a * 0.8f, 1.4f);
                    break;
                case HudGlyph.Attack:
                    DrawCircleOutline2D(cx, cy, h * 0.56f, r, gg, b, a, Math.Max(1.4f, th * 0.75f));
                    GlNative.glColor4f(r, gg, b, a);
                    ThickLine(cx, cy - h * 0.92f, cx, cy - h * 0.30f, th);
                    ThickLine(cx, cy + h * 0.30f, cx, cy + h * 0.92f, th);
                    ThickLine(cx - h * 0.92f, cy, cx - h * 0.30f, cy, th);
                    ThickLine(cx + h * 0.30f, cy, cx + h * 0.92f, cy, th);
                    DrawDisc2D(cx, cy, h * 0.12f, r, gg, b, a);
                    break;
                case HudGlyph.Spread:
                    DrawDisc2D(cx, cy, h * 0.14f, r, gg, b, a);
                    GlNative.glColor4f(r, gg, b, a);
                    for (int i = 0; i < 4; i++)
                    {
                        float dx = (i & 1) == 0 ? -1f : 1f, dy = i < 2 ? -1f : 1f;
                        Arrow(cx + dx * h * 0.22f, cy + dy * h * 0.22f, cx + dx * h * 0.82f, cy + dy * h * 0.82f, th * 0.85f, h * 0.34f);
                    }
                    break;
                case HudGlyph.Hold:
                case HudGlyph.Shield:
                    GlNative.glColor4f(r, gg, b, a * 0.28f);
                    FillPolyFan(cx, cy, h, ShieldPts);
                    GlNative.glColor4f(r, gg, b, a);
                    OutlinePoly(cx, cy, h, ShieldPts, th * 0.85f);
                    break;
                case HudGlyph.Retreat:
                    ThickLine(cx - h * 0.78f, cy - h * 0.02f, cx, cy - h * 0.74f, th);
                    ThickLine(cx, cy - h * 0.74f, cx + h * 0.78f, cy - h * 0.02f, th);
                    ThickLine(cx - h * 0.52f, cy - h * 0.20f, cx - h * 0.52f, cy + h * 0.74f, th);
                    ThickLine(cx + h * 0.52f, cy - h * 0.20f, cx + h * 0.52f, cy + h * 0.74f, th);
                    ThickLine(cx - h * 0.52f, cy + h * 0.74f, cx + h * 0.52f, cy + h * 0.74f, th);
                    FillTri(cx - h * 0.16f, cy + h * 0.74f, cx - h * 0.16f, cy + h * 0.22f, cx + h * 0.16f, cy + h * 0.22f);
                    FillTri(cx - h * 0.16f, cy + h * 0.74f, cx + h * 0.16f, cy + h * 0.22f, cx + h * 0.16f, cy + h * 0.74f);
                    break;
                case HudGlyph.Special:
                    FillPolyFan(cx, cy, h, SparklePts);
                    DrawDisc2D(cx + h * 0.62f, cy - h * 0.62f, h * 0.12f, r, gg, b, a);
                    break;
                case HudGlyph.Hammer:
                case HudGlyph.HammerPlus:
                {
                    float k = g == HudGlyph.HammerPlus ? 0.78f : 1f;
                    float ox = g == HudGlyph.HammerPlus ? -h * 0.16f : 0f, oy = g == HudGlyph.HammerPlus ? -h * 0.12f : 0f;
                    float hh = h * k;
                    ThickLine(cx + ox - hh * 0.66f, cy + oy + hh * 0.70f, cx + ox + hh * 0.18f, cy + oy - hh * 0.14f, th * 1.05f);
                    ThickLine(cx + ox - hh * 0.10f, cy + oy - hh * 0.62f, cx + ox + hh * 0.62f, cy + oy + hh * 0.10f, th * 2.6f);
                    if (g == HudGlyph.HammerPlus)
                    {
                        ThickLine(cx + h * 0.62f, cy + h * 0.30f, cx + h * 0.62f, cy + h * 0.90f, th);
                        ThickLine(cx + h * 0.32f, cy + h * 0.60f, cx + h * 0.92f, cy + h * 0.60f, th);
                    }
                    break;
                }
                case HudGlyph.Flag:
                    ThickLine(cx - h * 0.48f, cy - h * 0.80f, cx - h * 0.48f, cy + h * 0.82f, th);
                    FillTri(cx - h * 0.48f, cy - h * 0.80f, cx + h * 0.66f, cy - h * 0.46f, cx - h * 0.48f, cy - h * 0.10f);
                    ThickLine(cx - h * 0.80f, cy + h * 0.82f, cx - h * 0.16f, cy + h * 0.82f, th);
                    break;
                case HudGlyph.Flask:
                    GlNative.glColor4f(r, gg, b, a * 0.55f);
                    FillPolyFan(cx, cy, h, FlaskLiquid, 0f, 0.48f);
                    GlNative.glColor4f(r, gg, b, a);
                    OutlinePoly(cx, cy, h, FlaskPts, th * 0.85f);
                    break;
                case HudGlyph.Menu:
                    for (int i = -1; i <= 1; i++)
                        ThickLine(cx - h * 0.62f, cy + i * h * 0.46f, cx + h * 0.62f, cy + i * h * 0.46f, th * 1.1f);
                    break;
                case HudGlyph.Demolish:
                    FillPolyFan(cx, cy, h, BurstPts);
                    DrawDisc2D(cx, cy, h * 0.24f, 0.10f, 0.06f, 0.06f, a * 0.85f);
                    break;
                case HudGlyph.Cross:
                    ThickLine(cx - h * 0.62f, cy - h * 0.62f, cx + h * 0.62f, cy + h * 0.62f, th * 1.25f);
                    ThickLine(cx + h * 0.62f, cy - h * 0.62f, cx - h * 0.62f, cy + h * 0.62f, th * 1.25f);
                    break;
                case HudGlyph.Repair:
                    DrawCircleOutline2D(cx, cy, h * 0.78f, r, gg, b, a, Math.Max(1.4f, th * 0.7f));
                    GlNative.glColor4f(r, gg, b, a);
                    ThickLine(cx, cy - h * 0.48f, cx, cy + h * 0.48f, th * 1.4f);
                    ThickLine(cx - h * 0.48f, cy, cx + h * 0.48f, cy, th * 1.4f);
                    break;
                case HudGlyph.PlusOne:
                    ThickLine(cx - h * 0.40f, cy - h * 0.36f, cx - h * 0.40f, cy + h * 0.36f, th * 1.1f);
                    ThickLine(cx - h * 0.76f, cy, cx - h * 0.04f, cy, th * 1.1f);
                    ThickLine(cx + h * 0.48f, cy - h * 0.70f, cx + h * 0.48f, cy + h * 0.70f, th * 1.15f);
                    ThickLine(cx + h * 0.48f, cy - h * 0.70f, cx + h * 0.22f, cy - h * 0.44f, th);
                    break;
                case HudGlyph.Sword:
                    ThickLine(cx - h * 0.40f, cy + h * 0.40f, cx + h * 0.72f, cy - h * 0.72f, th * 1.15f);
                    ThickLine(cx - h * 0.66f, cy + h * 0.06f, cx - h * 0.06f, cy + h * 0.66f, th);
                    ThickLine(cx - h * 0.40f, cy + h * 0.40f, cx - h * 0.74f, cy + h * 0.74f, th * 1.3f);
                    break;
                case HudGlyph.Mineral:
                    GlNative.glColor4f(r * 0.80f, gg * 0.85f, b, a);
                    FillTri(cx - h * 0.78f, cy + h * 0.70f, cx - h * 0.40f, cy - h * 0.30f, cx - h * 0.04f, cy + h * 0.70f);
                    GlNative.glColor4f(r * 0.70f, gg * 0.80f, b * 0.95f, a);
                    FillTri(cx + h * 0.10f, cy + h * 0.70f, cx + h * 0.46f, cy - h * 0.16f, cx + h * 0.80f, cy + h * 0.70f);
                    GlNative.glColor4f(Math.Min(1f, r + 0.15f), Math.Min(1f, gg + 0.1f), b, a);
                    FillTri(cx - h * 0.36f, cy + h * 0.70f, cx + h * 0.04f, cy - h * 0.86f, cx + h * 0.42f, cy + h * 0.70f);
                    break;
                case HudGlyph.Gas:
                    GlNative.glColor4f(r * 0.55f, gg * 0.55f, b * 0.55f, a);
                    FillPolyFan(cx, cy, h, HexPts);
                    GlNative.glColor4f(r, gg, b, a);
                    FillPolyFan(cx, cy, h * 0.55f, HexPts);
                    break;
                case HudGlyph.Speed:
                    ThickLine(cx - h * 0.72f, cy - h * 0.56f, cx - h * 0.12f, cy, th);
                    ThickLine(cx - h * 0.12f, cy, cx - h * 0.72f, cy + h * 0.56f, th);
                    ThickLine(cx + h * 0.02f, cy - h * 0.56f, cx + h * 0.62f, cy, th);
                    ThickLine(cx + h * 0.62f, cy, cx + h * 0.02f, cy + h * 0.56f, th);
                    break;
                case HudGlyph.Early:
                    Chevron(cx, cy, h * 0.62f, th * 1.1f);
                    break;
                case HudGlyph.Mid:
                    Chevron(cx, cy - h * 0.26f, h * 0.58f, th);
                    Chevron(cx, cy + h * 0.30f, h * 0.58f, th);
                    break;
                case HudGlyph.Air:
                    FillPolyFan(cx, cy, h, JetPts, 0f, 0.1f);
                    break;
                case HudGlyph.Balance:
                    OutlinePoly(cx, cy, h, HexPts, th * 0.8f);
                    DrawDisc2D(cx, cy, h * 0.16f, r, gg, b, a);
                    break;
            }
        }

        #endregion
    }
}
