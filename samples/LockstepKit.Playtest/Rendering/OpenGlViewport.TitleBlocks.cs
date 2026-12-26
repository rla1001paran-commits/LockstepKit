using System;

namespace LockstepKit.Playtest.Rendering
{
    public sealed partial class OpenGlViewport
    {
        /// <summary>타이틀 블럭 착지 순간 GLSL 공간 왜곡 충격파 + 미세 섬광/진동 임팩트를 발동합니다.</summary>
        public void TriggerTitleShockwave(float wx, float wy, float wz)
        {
            _miniShader.AddShockwave(wx, wy, wz, maxUvRadius: 0.28f, strength: 0.036f, duration: 0.72f);
            if (_flashAlpha < 0.22f) _flashAlpha = 0.22f;
            if (_shakeAmp < 0.24f) _shakeAmp = 0.24f;
        }

        /// <summary>
        /// 타이틀 화면 전용 3D 블럭 조립 모뉴먼트: "1MEGA SHOCK" / ".VOL 1 : RTS".
        /// 4단계 연출(받침대 상승 → 서브타이틀 중앙 전개 → 메인 블럭 스카이 드롭 & 바운스 → 메탈릭 글린트 스윕)을 포함합니다.
        /// </summary>
        private void DrawTitleBlockMonument3D(TerrainMap terrain, float animTime, bool shadowPass)
        {
            if (terrain == null) return;

            const float centerX = 128.0f;
            const float centerZ = 121.2f;
            float groundY = terrain.GetVisualHeightM(centerX, centerZ);

            // Phase 1 (0.00s ~ 0.60s): 2단 받침대가 지면에서 탄성 있게 솟아오름
            float plinthT = Clamp(animTime / 0.58f, 0f, 1f);
            float plinthEase = EaseOutBack(plinthT);

            GlNative.glPushMatrix();
            GlNative.glTranslatef(centerX, groundY, centerZ);
            // 카메라 시선(약 24.5°)에 정면이 자연스럽게 보이도록 살짝 뒤로 기울임
            GlNative.glRotatef(-10f, 1f, 0f, 0f);

            // ── 1) 2단 인터로킹 3D 블럭 받침대 (다크 스틸 + 3진영 컬러 액센트 블럭) ──
            float plinthW = 19.6f;
            if (plinthEase > 0.01f)
            {
                float pyScale = Math.Max(0.05f, plinthEase);
                float pwScale = 0.72f + 0.28f * Clamp(plinthT * 1.4f, 0f, 1f);
                DrawBox(0f, 0.22f * pyScale, 0f, plinthW * pwScale, 0.44f * pyScale, 1.85f, 0.14f, 0.17f, 0.23f);
                DrawBox(0f, 0.56f * pyScale, 0.04f, (plinthW - 0.8f) * pwScale, 0.26f * pyScale, 1.38f, 0.20f, 0.24f, 0.31f);

                if (!shadowPass && plinthT > 0.35f)
                {
                    // 3진영 컬러 조립 스트립 순차 글로우 (테란 블루 → 프로토스 골드 → 저그 퍼플)
                    float p0 = 0.82f + 0.18f * (float)Math.Sin(animTime * 3.2f);
                    float p1 = 0.82f + 0.18f * (float)Math.Sin(animTime * 3.2f - 1.1f);
                    float p2 = 0.82f + 0.18f * (float)Math.Sin(animTime * 3.2f - 2.2f);
                    DrawBox(-5.6f * pwScale, 0.56f * pyScale, 0.74f, 4.6f * pwScale, 0.14f, 0.14f, 0.22f * p0, 0.64f * p0, 1.00f);
                    DrawBox( 0.0f,           0.56f * pyScale, 0.74f, 4.6f * pwScale, 0.14f, 0.14f, 1.00f, 0.82f * p1, 0.24f * p1);
                    DrawBox( 5.6f * pwScale, 0.56f * pyScale, 0.74f, 4.6f * pwScale, 0.14f, 0.14f, 0.84f * p2, 0.36f * p2, 1.00f);

                    // 받침대 양 끝 코너 기둥 블럭
                    DrawBox((-plinthW * 0.5f + 0.55f) * pwScale, 0.88f * pyScale, 0f, 0.75f, 0.46f * pyScale, 1.10f, 0.28f, 0.34f, 0.44f);
                    DrawBox(( plinthW * 0.5f - 0.55f) * pwScale, 0.88f * pyScale, 0f, 0.75f, 0.46f * pyScale, 1.10f, 0.28f, 0.34f, 0.44f);
                }
            }

            // ── 2) 하단 서브 타이틀: ".VOL 1 : RTS" (Phase 2: 0.42s ~ 1.35s 중앙→양옆 전개) ──
            float backT = Clamp((animTime - 0.35f) / 0.42f, 0f, 1f);
            if (backT > 0.01f)
            {
                float backW = 13.8f * EaseOutCubic(backT);
                DrawBox(0f, 1.46f, -0.18f, backW, 1.48f, 0.32f, 0.11f, 0.14f, 0.20f);
            }
            DrawVoxelTextLine(
                ".VOL 1 : RTS",
                baseY: 0.86f,
                zOffset: 0.10f,
                cell: 0.23f,
                depth: 0.34f,
                animTime: animTime,
                staggerBase: 0.48f,
                shadowPass: shadowPass,
                isMainRow: false);

            // ── 3) 상단 메인 타이틀: "1MEGA SHOCK" (Phase 3: 0.92s ~ 2.45s 하늘 낙하 조립 + 착지 섬광) ──
            DrawVoxelTextLine(
                "1MEGA SHOCK",
                baseY: 2.38f,
                zOffset: 0.12f,
                cell: 0.355f,
                depth: 0.56f,
                animTime: animTime,
                staggerBase: 0.92f,
                shadowPass: shadowPass,
                isMainRow: true);

            // ── 4) SHOCK 착지 완료 시점(2.22s ~ 3.10s) 받침대에서 튀어 오르는 3D 복셀 스파크 파편 ──
            if (!shadowPass && animTime >= 2.22f && animTime <= 3.12f)
            {
                float spT = (animTime - 2.22f) / 0.90f;
                float fade = 1f - spT;
                float sz = 0.18f * fade;
                if (sz > 0.02f)
                {
                    for (int k = 0; k < 18; k++)
                    {
                        float seed = k * 1.6180339f;
                        float ang = (k / 18f) * (float)(Math.PI * 2.0) + 0.25f;
                        float speedX = (float)Math.Cos(ang) * (2.6f + (k % 4) * 1.15f);
                        float speedZ = (float)Math.Sin(ang) * (1.2f + (k % 3) * 0.65f);
                        float speedY = 3.2f + (k % 5) * 0.95f;
                        float startX = ((k % 9) - 4) * 1.75f;
                        float px = startX + speedX * spT;
                        float py = 1.6f + speedY * spT - 4.8f * spT * spT;
                        float pz = 0.45f + speedZ * spT;
                        if (py < 0.25f) continue;

                        if (k % 3 == 0) DrawBox(px, py, pz, sz, sz, sz, 0.26f, 0.88f, 1.00f);
                        else if (k % 3 == 1) DrawBox(px, py, pz, sz, sz, sz, 1.00f, 0.78f, 0.18f);
                        else DrawBox(px, py, pz, sz, sz, sz, 1.00f, 0.48f, 0.14f);
                    }
                }
            }

            GlNative.glPopMatrix();
        }

        private static float EaseOutCubic(float t)
        {
            float u = 1f - Clamp(t, 0f, 1f);
            return 1f - u * u * u;
        }

        private static float EaseOutBack(float t)
        {
            t = Clamp(t, 0f, 1f);
            const float c1 = 1.70158f;
            const float c3 = c1 + 1f;
            float u = t - 1f;
            return 1f + c3 * u * u * u + c1 * u * u;
        }

        private static void DrawVoxelTextLine(
            string text,
            float baseY,
            float zOffset,
            float cell,
            float depth,
            float animTime,
            float staggerBase,
            bool shadowPass,
            bool isMainRow)
        {
            int totalCols = 0;
            for (int i = 0; i < text.Length; i++)
            {
                if (i > 0) totalCols += 1;
                totalCols += GetGlyphWidth(text[i]);
            }

            float startX = -totalCols * 0.5f * cell;
            float blockSz = cell * 0.91f;
            int curCol = 0;

            // 완성 후 3.6초 주기로 왼쪽→오른쪽으로 미끄러지는 메탈릭 글린트(빛 스윕) 위치
            float glintCycle = (animTime - 2.6f) % 3.6f;
            float glintCol = (animTime > 2.6f && glintCycle >= 0f && glintCycle < 1.15f)
                ? (glintCycle / 1.15f) * (totalCols + 10f) - 5f
                : -999f;

            for (int i = 0; i < text.Length; i++)
            {
                char ch = text[i];
                string[] rows = GetGlyphRows(ch);
                int gw = GetGlyphWidth(ch);

                if (rows != null)
                {
                    for (int r = 0; r < 5; r++)
                    {
                        string rowStr = rows[r];
                        int invR = 4 - r;
                        for (int c = 0; c < gw && c < rowStr.Length; c++)
                        {
                            if (rowStr[c] != '#') continue;

                            int colIdx = curCol + c;
                            float bx = startX + (colIdx + 0.5f) * cell;
                            float by = baseY + (invR + 0.5f) * cell;

                            // 메인 행("1MEGA SHOCK")은 좌→우 순차 하늘 낙하 + SHOCK 구간은 살짝 임팩트 강조!
                            // 서브 행(".VOL 1 : RTS")은 중앙에서 양옆으로 빠르게 조립!
                            float delay;
                            if (isMainRow)
                            {
                                float shockExtra = i >= 6 ? 0.14f : 0f;
                                delay = staggerBase + shockExtra + colIdx * 0.017f + invR * 0.036f;
                            }
                            else
                            {
                                float distFromCenter = Math.Abs(colIdx - totalCols * 0.5f);
                                delay = staggerBase + distFromCenter * 0.016f + invR * 0.025f;
                            }

                            float dur = isMainRow ? 0.38f : 0.28f;
                            float rawT = (animTime - delay) / dur;
                            if (rawT <= 0.001f) continue;

                            float t = Clamp(rawT, 0f, 1f);
                            float dropY = 0f;
                            float scale = 1f;
                            float landFlash = 0f;

                            if (t < 1f)
                            {
                                float u = 1f - t;
                                float dropH = isMainRow ? (i >= 6 ? 5.6f : 4.2f) : 1.6f;
                                dropY = u * u * u * dropH;
                                scale = 0.25f + 0.75f * EaseOutCubic(t);
                            }
                            else
                            {
                                // 착지 직후 0.24초 동안 쫀득한 탄성 바운스 + 하이라이트 섬광!
                                float post = animTime - (delay + dur);
                                if (post >= 0f && post < 0.26f)
                                {
                                    float pn = post / 0.26f;
                                    dropY = (float)Math.Sin(pn * Math.PI) * (isMainRow ? 0.18f : 0.08f) * (1f - pn);
                                    landFlash = (1f - pn) * (isMainRow ? 0.42f : 0.25f);
                                }
                                else if (!shadowPass)
                                {
                                    // 정착 후 글린트 스윕에 맞춰 살짝 들썩이는 리빙 블럭 감성
                                    float dg = Math.Abs(colIdx - glintCol);
                                    if (dg < 3.5f)
                                    {
                                        float gFactor = 1f - dg / 3.5f;
                                        dropY = gFactor * gFactor * (isMainRow ? 0.10f : 0.05f);
                                        landFlash = gFactor * 0.34f;
                                    }
                                }
                            }

                            GetTitleBlockColor(isMainRow, i, invR, out float cr, out float cg, out float cb);
                            if (!shadowPass && landFlash > 0.005f)
                            {
                                cr = Math.Min(1f, cr + landFlash);
                                cg = Math.Min(1f, cg + landFlash * 0.92f);
                                cb = Math.Min(1f, cb + landFlash * 0.85f);
                            }

                            if (isMainRow && !shadowPass)
                            {
                                DrawBox(bx, by + dropY, zOffset - depth * 0.34f,
                                    blockSz * 1.12f * scale, blockSz * 1.12f * scale, depth * 0.70f * scale,
                                    0.07f, 0.10f, 0.16f);
                            }

                            DrawBox(bx, by + dropY, zOffset,
                                blockSz * scale, blockSz * scale, depth * scale,
                                cr, cg, cb);

                            // 상단 노출 블럭 위에 레고 스타일 스터드 돌기
                            if (!shadowPass && t >= 0.98f && (r == 0 || rows[r - 1][c] != '#'))
                            {
                                DrawBox(bx, by + blockSz * 0.5f + cell * 0.09f + dropY, zOffset,
                                    blockSz * 0.46f, cell * 0.16f, blockSz * 0.46f,
                                    Math.Min(1f, cr * 1.08f), Math.Min(1f, cg * 1.08f), Math.Min(1f, cb * 1.08f));
                            }
                        }
                    }
                }

                curCol += gw + 1;
            }
        }

        private static void GetTitleBlockColor(bool isMainRow, int charIndex, int invRow, out float r, out float g, out float b)
        {
            float rowBoost = 0.88f + invRow * 0.035f;
            if (isMainRow)
            {
                if (charIndex == 0)
                {
                    r = 0.22f * rowBoost; g = 0.84f * rowBoost; b = 1.00f;
                }
                else if (charIndex <= 4)
                {
                    r = 0.92f * rowBoost; g = 0.95f * rowBoost; b = 1.00f;
                }
                else
                {
                    float t = invRow / 4f;
                    r = 1.00f;
                    g = 0.46f + 0.38f * t;
                    b = 0.10f + 0.16f * t;
                }
            }
            else
            {
                if (charIndex <= 5)
                {
                    r = 0.98f; g = 0.78f * rowBoost; b = 0.22f * rowBoost;
                }
                else if (charIndex == 7)
                {
                    r = 0.30f; g = 0.92f; b = 1.00f;
                }
                else
                {
                    r = 0.92f * rowBoost; g = 0.96f * rowBoost; b = 1.00f;
                }
            }
        }

        private static int GetGlyphWidth(char ch)
        {
            switch (ch)
            {
                case ' ': return 2;
                case '.': return 2;
                case ':': return 2;
                case '1': return 3;
                case 'M': return 5;
                case 'V': return 5;
                case 'T': return 5;
                default: return 4;
            }
        }

        private static string[] GetGlyphRows(char ch)
        {
            switch (ch)
            {
                case '1': return new[] { ".#.", "##.", ".#.", ".#.", "###" };
                case 'M': return new[] { "#...#", "##.##", "#.#.#", "#...#", "#...#" };
                case 'E': return new[] { "####", "#...", "###.", "#...", "####" };
                case 'G': return new[] { ".###", "#...", "#.##", "#..#", ".###" };
                case 'A': return new[] { ".##.", "#..#", "####", "#..#", "#..#" };
                case 'S': return new[] { ".###", "#...", ".##.", "...#", "###." };
                case 'H': return new[] { "#..#", "#..#", "####", "#..#", "#..#" };
                case 'O': return new[] { ".##.", "#..#", "#..#", "#..#", ".##." };
                case 'C': return new[] { ".###", "#...", "#...", "#...", ".###" };
                case 'K': return new[] { "#..#", "#.#.", "##..", "#.#.", "#..#" };
                case '.': return new[] { "..", "..", "..", "##", "##" };
                case 'V': return new[] { "#...#", "#...#", "#...#", ".#.#.", "..#.." };
                case 'L': return new[] { "#...", "#...", "#...", "#...", "####" };
                case ':': return new[] { "..", "##", "..", "##", ".." };
                case 'R': return new[] { "###.", "#..#", "###.", "#.#.", "#..#" };
                case 'T': return new[] { "#####", "..#..", "..#..", "..#..", "..#.." };
                default: return null;
            }
        }
    }
}
