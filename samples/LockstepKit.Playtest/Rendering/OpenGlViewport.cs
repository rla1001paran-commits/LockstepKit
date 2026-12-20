using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace LockstepKit.Playtest.Rendering
{
    public struct GlClickPulse
    {
        public int Xmm, Ymm;
        public float R, G, B;
        public float Age;
    }

    public struct GlBuildGhost
    {
        public UnitKind Kind;
        public int Xmm, Ymm;
        public bool CanPlace;
    }

    /// <summary>
    /// Windows 내장 opengl32.dll(WGL) 기반 3D 쿼터뷰 RTS 뷰포트 컨트롤.
    /// 3D 조명·깊이 버퍼·카메라 팬/줌/회전·지면(Y=0) 정확 레이캐스트·2D 오소그래픽 HP 바/드래그 박스를 포함합니다.
    /// </summary>
    public sealed class OpenGlViewport : Control
    {
        private const int CS_OWNDC = 0x0020;

        private IntPtr _hdc;
        private IntPtr _hglrc;
        private bool _glReady;

        private int _cachedTerrainRev = -1;
        private TerrainMap _lastTerrain;
        private uint _terrainMeshList;
        private uint _terrainGridList;

        // 3D 쿼터뷰 카메라 상태 (256x256 월드: 1.0 = 1000mm = 1m)
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public float CamX { get; set; } = PlaytestRtsSystem.MapWidthMm / 2000f;
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public float CamZ { get; set; } = PlaytestRtsSystem.MapHeightMm / 2000f;
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public float CamDist { get; set; } = 215f;
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public float CamPitchDeg { get; set; } = 54f;
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public float CamYawDeg { get; set; } = 0f;

        private GlMat4 _proj;
        private GlMat4 _view;
        private GlMat4 _viewProj;
        private GlMat4 _invViewProj;
        private bool _matricesValid;
        private float _animTime;

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public Color BorderAccent { get; set; } = Color.FromArgb(71, 85, 105);

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public bool ShowFlowFieldDebug { get; set; }

        private string _pendingCapturePath;
        private string _pendingCaptureBanner;
        private readonly GlHudRenderer _hudRenderer = new GlHudRenderer();

        public bool HitTestHud(Point screenPt, out HudHitRegion hit) => _hudRenderer.HitTest(screenPt, out hit);
        public bool MinimapScreenToWorldMm(Point screenPt, out int wxMm, out int wyMm) => _hudRenderer.MinimapScreenToWorldMm(screenPt, out wxMm, out wyMm);

        /// <summary>다음 RenderFrame 직후 OpenGL 백버퍼를 PNG로 직접 저장합니다 (화면 잠금 중에도 동작).</summary>
        public void RequestScreenshot(string pngPath, string hudBanner = null)
        {
            _pendingCapturePath = pngPath;
            _pendingCaptureBanner = hudBanner;
        }

        public OpenGlViewport()
        {
            SetStyle(ControlStyles.Opaque | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);
            DoubleBuffered = false;
            TabStop = true;
            BackColor = Color.FromArgb(13, 18, 27);
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ClassStyle |= CS_OWNDC;
                return cp;
            }
        }

        protected override void OnPaintBackground(PaintEventArgs pevent)
        {
            // OpenGL이 직접 백버퍼를 채우므로 GDI 배경 지우기 생략 (깜빡임 방지)
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            InitGl();
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            DestroyGl();
            base.OnHandleDestroyed(e);
        }

        private void InitGl()
        {
            if (_glReady || !IsHandleCreated) return;
            _hdc = GlNative.GetDC(Handle);
            if (_hdc == IntPtr.Zero) return;

            var pfd = new GlNative.PIXELFORMATDESCRIPTOR
            {
                nSize = (ushort)Marshal.SizeOf<GlNative.PIXELFORMATDESCRIPTOR>(),
                nVersion = 1,
                dwFlags = GlNative.PFD_DRAW_TO_WINDOW | GlNative.PFD_SUPPORT_OPENGL | GlNative.PFD_DOUBLEBUFFER,
                iPixelType = GlNative.PFD_TYPE_RGBA,
                cColorBits = 32,
                cDepthBits = 24,
                cStencilBits = 8,
                iLayerType = GlNative.PFD_MAIN_PLANE
            };

            int fmt = GlNative.ChoosePixelFormat(_hdc, ref pfd);
            if (fmt == 0 || !GlNative.SetPixelFormat(_hdc, fmt, ref pfd)) return;

            _hglrc = GlNative.wglCreateContext(_hdc);
            if (_hglrc == IntPtr.Zero) return;
            if (!GlNative.wglMakeCurrent(_hdc, _hglrc)) return;

            GlNative.glEnable(GlNative.GL_DEPTH_TEST);
            GlNative.glDepthFunc(GlNative.GL_LEQUAL);
            GlNative.glEnable(GlNative.GL_BLEND);
            GlNative.glBlendFunc(GlNative.GL_SRC_ALPHA, GlNative.GL_ONE_MINUS_SRC_ALPHA);
            GlNative.glEnable(GlNative.GL_LINE_SMOOTH);
            GlNative.glShadeModel(GlNative.GL_SMOOTH);
            GlNative.glEnable(GlNative.GL_NORMALIZE);
            GlNative.glEnable(GlNative.GL_COLOR_MATERIAL);
            GlNative.glColorMaterial(GlNative.GL_FRONT_AND_BACK, GlNative.GL_AMBIENT_AND_DIFFUSE);

            GlNative.glLightfv(GlNative.GL_LIGHT0, GlNative.GL_AMBIENT, new[] { 0.34f, 0.38f, 0.46f, 1f });
            GlNative.glLightfv(GlNative.GL_LIGHT0, GlNative.GL_DIFFUSE, new[] { 0.90f, 0.92f, 0.96f, 1f });

            _glReady = true;
            UpdateCameraMatrices();
        }

        private void DestroyGl()
        {
            _glReady = false;
            if (_hglrc != IntPtr.Zero)
            {
                if (_hdc != IntPtr.Zero && GlNative.wglMakeCurrent(_hdc, _hglrc))
                {
                    if (_terrainMeshList != 0) { GlNative.glDeleteLists(_terrainMeshList, 1); _terrainMeshList = 0; }
                    if (_terrainGridList != 0) { GlNative.glDeleteLists(_terrainGridList, 1); _terrainGridList = 0; }
                    _hudRenderer.ReleaseGlResources();
                }
                _cachedTerrainRev = -1;
                GlNative.wglMakeCurrent(IntPtr.Zero, IntPtr.Zero);
                GlNative.wglDeleteContext(_hglrc);
                _hglrc = IntPtr.Zero;
            }
            if (_hdc != IntPtr.Zero && IsHandleCreated)
            {
                GlNative.ReleaseDC(Handle, _hdc);
                _hdc = IntPtr.Zero;
            }
        }

        #region 카메라 제어 & 레이캐스트

        public void ResetCamera()
        {
            CamX = PlaytestRtsSystem.MapWidthMm / 2000f;
            CamZ = PlaytestRtsSystem.MapHeightMm / 2000f;
            CamDist = 215f;
            CamPitchDeg = 54f;
            CamYawDeg = 0f;
            UpdateCameraMatrices();
        }

        public void Pan(float rightDelta, float forwardDelta)
        {
            float yawRad = CamYawDeg * (float)Math.PI / 180f;
            float cos = (float)Math.Cos(yawRad);
            float sin = (float)Math.Sin(yawRad);

            CamX += rightDelta * cos - forwardDelta * sin;
            CamZ += -rightDelta * sin - forwardDelta * cos;

            CamX = Clamp(CamX, 4f, PlaytestRtsSystem.MapWidthMm / 1000f - 4f);
            CamZ = Clamp(CamZ, 4f, PlaytestRtsSystem.MapHeightMm / 1000f - 4f);
            UpdateCameraMatrices();
        }

        public void Zoom(float delta)
        {
            CamDist = Clamp(CamDist + delta, 18f, 380f);
            UpdateCameraMatrices();
        }

        public void RotateYaw(float degDelta)
        {
            CamYawDeg = (CamYawDeg + degDelta) % 360f;
            UpdateCameraMatrices();
        }

        public void UpdateCameraMatrices()
        {
            int w = Math.Max(1, ClientSize.Width);
            int h = Math.Max(1, ClientSize.Height);

            float pitchRad = CamPitchDeg * (float)Math.PI / 180f;
            float yawRad = CamYawDeg * (float)Math.PI / 180f;

            float horiz = CamDist * (float)Math.Cos(pitchRad);
            float eyeX = CamX + horiz * (float)Math.Sin(yawRad);
            float eyeY = CamDist * (float)Math.Sin(pitchRad);
            float eyeZ = CamZ + horiz * (float)Math.Cos(yawRad);

            _proj = GlMat4.Perspective(44f, (float)w / h, 1.0f, 920f);
            _view = GlMat4.LookAt(eyeX, eyeY, eyeZ, CamX, 0f, CamZ, 0f, 1f, 0f);
            _viewProj = GlMat4.Multiply(_proj, _view);
            _matricesValid = _viewProj.TryInvert(out _invViewProj);
        }

        /// <summary>화면 픽셀 좌표를 3D 고도 지형(고지대·경사로·평지·수면) 교차 월드 좌표(mm)로 정확히 역투영합니다.</summary>
        public bool ScreenToWorldMm(Point screenPt, out int wxMm, out int wyMm)
        {
            wxMm = 0; wyMm = 0;
            if (!_matricesValid) UpdateCameraMatrices();
            if (!_matricesValid) return false;

            int w = Math.Max(1, ClientSize.Width);
            int h = Math.Max(1, ClientSize.Height);
            float ndcX = (2f * screenPt.X / w) - 1f;
            float ndcY = 1f - (2f * screenPt.Y / h);

            _invViewProj.Transform4(ndcX, ndcY, -1f, 1f, out float nx, out float ny, out float nz, out float nw);
            _invViewProj.Transform4(ndcX, ndcY, 1f, 1f, out float fx, out float fy, out float fz, out float fw);
            if (Math.Abs(nw) < 1e-6f || Math.Abs(fw) < 1e-6f) return false;

            nx /= nw; ny /= nw; nz /= nw;
            fx /= fw; fy /= fw; fz /= fw;

            float dx = fx - nx;
            float dy = fy - ny;
            float dz = fz - nz;
            if (Math.Abs(dy) < 1e-5f) return false;

            float hitX, hitZ;
            if (_lastTerrain != null && dy < -1e-5f)
            {
                float tTop = Math.Max(0f, (6.4f - ny) / dy);
                float tBot = Math.Max(tTop, (TerrainMap.DeepWaterY - 0.2f - ny) / dy);
                bool found = false;
                float prevT = tTop;
                const int steps = 64;
                for (int i = 0; i <= steps; i++)
                {
                    float t = tTop + (tBot - tTop) * (i / (float)steps);
                    float rx = nx + dx * t;
                    float ry = ny + dy * t;
                    float rz = nz + dz * t;
                    if (rx >= 0f && rx <= TerrainMap.Width && rz >= 0f && rz <= TerrainMap.Height)
                    {
                        float surfY = _lastTerrain.GetVisualHeightM(rx, rz);
                        if (ry <= surfY)
                        {
                            // 이진 탐색으로 교차점 정밀 보정
                            float lo = prevT, hi = t;
                            for (int b = 0; b < 6; b++)
                            {
                                float mid = (lo + hi) * 0.5f;
                                float mx = nx + dx * mid;
                                float my = ny + dy * mid;
                                float mz = nz + dz * mid;
                                if (my <= _lastTerrain.GetVisualHeightM(mx, mz)) hi = mid;
                                else lo = mid;
                            }
                            float bestT = (lo + hi) * 0.5f;
                            hitX = nx + dx * bestT;
                            hitZ = nz + dz * bestT;
                            wxMm = (int)Clamp(hitX * 1000f, 0f, PlaytestRtsSystem.MapWidthMm);
                            wyMm = (int)Clamp(hitZ * 1000f, 0f, PlaytestRtsSystem.MapHeightMm);
                            found = true;
                            break;
                        }
                    }
                    prevT = t;
                }
                if (found) return true;
            }

            float tPlane = -ny / dy;
            if (tPlane < 0f) return false;

            hitX = nx + dx * tPlane;
            hitZ = nz + dz * tPlane;

            wxMm = (int)Clamp(hitX * 1000f, 0f, PlaytestRtsSystem.MapWidthMm);
            wyMm = (int)Clamp(hitZ * 1000f, 0f, PlaytestRtsSystem.MapHeightMm);
            return true;
        }

        /// <summary>3D 월드 좌표를 2D 화면 픽셀 좌표로 투영합니다 (드래그 박스·HP 바 오버레이용).</summary>
        public bool WorldToScreen(float wx, float wy, float wz, out PointF screenPt)
        {
            screenPt = PointF.Empty;
            if (!_matricesValid) return false;

            _viewProj.Transform4(wx, wy, wz, 1f, out float cx, out float cy, out float cz, out float cw);
            if (cw <= 0.01f) return false;

            float ndcX = cx / cw;
            float ndcY = cy / cw;
            int w = Math.Max(1, ClientSize.Width);
            int h = Math.Max(1, ClientSize.Height);

            screenPt = new PointF((ndcX * 0.5f + 0.5f) * w, (0.5f - ndcY * 0.5f) * h);
            return true;
        }

        #endregion

        #region 3D 렌더링

        public void RenderFrame(
            PlaytestRtsSystem rts,
            float alpha,
            float dt,
            HashSet<int> selectedIds,
            List<GlClickPulse> pulses,
            bool isDragging,
            Rectangle dragRect,
            GlBuildGhost? buildGhost = null,
            GlHudState hudState = null)
        {
            if (!_glReady || ClientSize.Width <= 0 || ClientSize.Height <= 0) return;
            if (!GlNative.wglMakeCurrent(_hdc, _hglrc)) return;

            _animTime += dt;
            UpdateCameraMatrices();

            int w = ClientSize.Width;
            int h = ClientSize.Height;

            GlNative.glViewport(0, 0, w, h);
            GlNative.glClearColor(0.055f, 0.075f, 0.115f, 1f);
            GlNative.glClear(GlNative.GL_COLOR_BUFFER_BIT | GlNative.GL_DEPTH_BUFFER_BIT);

            // ── 3D 투영/뷰 행렬 설정 ──
            GlNative.glMatrixMode(GlNative.GL_PROJECTION);
            GlNative.glLoadMatrixf(_proj.M);
            GlNative.glMatrixMode(GlNative.GL_MODELVIEW);
            GlNative.glLoadMatrixf(_view.M);

            // 태양광 방향 (월드 좌표계 고정)
            GlNative.glEnable(GlNative.GL_LIGHTING);
            GlNative.glEnable(GlNative.GL_LIGHT0);
            GlNative.glLightfv(GlNative.GL_LIGHT0, GlNative.GL_POSITION, new[] { 18f, 38f, 22f, 0f });

            // 1) 전장 입체 지형 (해저 · 수면 · 평지 · 고지대 절벽 · 계단 경사로 · 3D 산악 바위)
            _lastTerrain = rts?.Terrain;
            DrawTerrain(_lastTerrain);

            if (rts != null)
            {
                // 1.5) 광물 자원 노드 (일반 시안 / 고지대 황금 수정 클러스터)
                DrawResourceNodes3D(rts);

                // 2) 유닛 & 건물 (고도·회전·건설 진행도 반영 3D 조명 메시 + 접지 그림자 + 얕은 물 물결)
                for (int i = 0; i < rts.Units.Count; i++)
                    DrawUnit3D(rts.Units[i], rts.Terrain, alpha, selectedIds != null && selectedIds.Contains(rts.Units[i].Id));

                // 3) 비조명 3D 전술 오버레이 (플로우필드 디버그 · 건설 고스트 · 경로선 · 채굴/용접 빔 · 공격 빔 · 클릭 펄스)
                GlNative.glDisable(GlNative.GL_LIGHTING);
                if (ShowFlowFieldDebug)
                    DrawFlowFieldDebug3D(rts, selectedIds);
                if (buildGhost.HasValue)
                    DrawBuildGhost3D(buildGhost.Value, rts.Terrain);
                DrawOrderLines3D(rts, alpha, selectedIds);
                DrawWorkEffects3D(rts);
                DrawAttackBeams3D(rts);
                DrawClickPulses3D(pulses, rts.Terrain);
            }
            else
            {
                GlNative.glDisable(GlNative.GL_LIGHTING);
            }

            // 4) 2D 오소그래픽 HUD 오버레이 (선명한 HP 바 + 드래그 선택 박스 + OpenGL v3.1 플로팅 HUD)
            BeginOrtho2D(w, h);
            if (rts != null)
                DrawHealthBars2D(rts, alpha, selectedIds);
            if (isDragging)
                DrawDragBox2D(dragRect);
            if (hudState != null)
                _hudRenderer.Render(w, h, rts, selectedIds, hudState, CamX, CamZ, CamDist);
            EndOrtho2D();

            if (!string.IsNullOrEmpty(_pendingCapturePath))
            {
                string savePath = _pendingCapturePath;
                string banner = _pendingCaptureBanner;
                _pendingCapturePath = null;
                _pendingCaptureBanner = null;
                SaveBackbufferPng(w, h, savePath, banner);
            }

            GlNative.SwapBuffers(_hdc);
        }

        private static void SaveBackbufferPng(int w, int h, string path, string bannerText)
        {
            try
            {
                GlNative.glFinish();
                GlNative.glReadBuffer(GlNative.GL_BACK);
                GlNative.glPixelStorei(GlNative.GL_PACK_ALIGNMENT, 1);
                byte[] pixels = new byte[w * h * 4];
                GlNative.glReadPixels(0, 0, w, h, GlNative.GL_BGRA_EXT, GlNative.GL_UNSIGNED_BYTE, pixels);

                using (var bmp = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppRgb))
                {
                    var bd = bmp.LockBits(new Rectangle(0, 0, w, h), System.Drawing.Imaging.ImageLockMode.WriteOnly, bmp.PixelFormat);
                    int stride = bd.Stride;
                    for (int y = 0; y < h; y++)
                    {
                        int srcRow = (h - 1 - y) * w * 4;
                        Marshal.Copy(pixels, srcRow, bd.Scan0 + y * stride, w * 4);
                    }
                    bmp.UnlockBits(bd);

                    if (!string.IsNullOrEmpty(bannerText))
                    {
                        using (var g = Graphics.FromImage(bmp))
                        using (var bg = new SolidBrush(Color.FromArgb(205, 15, 23, 42)))
                        using (var fg = new SolidBrush(Color.FromArgb(241, 245, 249)))
                        using (var font = new Font("Malgun Gothic", 11f, FontStyle.Bold))
                        {
                            g.FillRectangle(bg, 0, 0, w, 34);
                            g.DrawString(bannerText, font, fg, 12f, 7f);
                        }
                    }

                    string dir = System.IO.Path.GetDirectoryName(path);
                    if (!string.IsNullOrEmpty(dir)) System.IO.Directory.CreateDirectory(dir);
                    bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
                }
            }
            catch { }
        }

        private void RebuildTerrainCache(TerrainMap terrain)
        {
            _cachedTerrainRev = terrain.Revision;

            if (_terrainMeshList != 0) { GlNative.glDeleteLists(_terrainMeshList, 1); _terrainMeshList = 0; }
            if (_terrainGridList != 0) { GlNative.glDeleteLists(_terrainGridList, 1); _terrainGridList = 0; }

            // 1) 각 1x1 타일을 4개 대칭 삼각형으로 분할하되, 타일 고유 재질 색 + 삼각형 플랫 법선으로
            //    부드럽게 연결된 3D 경사면과 선명한 타일 경계를 동시에 구현 (Display List 1회 호출)
            _terrainMeshList = GlNative.glGenLists(1);
            GlNative.glNewList(_terrainMeshList, GlNative.GL_COMPILE);

            GlNative.glBegin(GlNative.GL_TRIANGLES);
            for (int z = 0; z < TerrainMap.Height; z++)
            {
                for (int x = 0; x < TerrainMap.Width; x++)
                {
                    var tile = terrain.GetTile(x, z);
                    int lh = terrain.GetHeight(x, z);
                    GetTileBaseColor(tile, lh, x, z, out float r, out float g, out float b, out float checker);

                    float h00 = terrain.GetVertexHeightM(x, z);
                    float h10 = terrain.GetVertexHeightM(x + 1, z);
                    float h01 = terrain.GetVertexHeightM(x, z + 1);
                    float h11 = terrain.GetVertexHeightM(x + 1, z + 1);

                    float cx = x + 0.5f;
                    float cz = z + 0.5f;
                    float hC = (h00 + h10 + h01 + h11) * 0.25f;

                    // 북쪽 삼각형 (00, C, 10) — CCW (+Y)
                    EmitTileTri(x, h00, z, cx, hC, cz, x + 1, h10, z, tile, r, g, b, checker);
                    // 동쪽 삼각형 (10, C, 11) — CCW (+Y)
                    EmitTileTri(x + 1, h10, z, cx, hC, cz, x + 1, h11, z + 1, tile, r, g, b, checker);
                    // 남쪽 삼각형 (11, C, 01) — CCW (+Y)
                    EmitTileTri(x + 1, h11, z + 1, cx, hC, cz, x, h01, z + 1, tile, r, g, b, checker);
                    // 서쪽 삼각형 (01, C, 00) — CCW (+Y)
                    EmitTileTri(x, h01, z + 1, cx, hC, cz, x, h00, z, tile, r, g, b, checker);
                }
            }
            GlNative.glEnd();

            // 2) 지형 외곽 4면 디오라마 스커트 (Y = -2.4m 까지 자연스럽게 마감)
            const float baseY = -2.4f;
            GlNative.glBegin(GlNative.GL_QUADS);
            GlNative.glColor3f(0.08f, 0.11f, 0.15f);
            // 남쪽 (+Z)
            GlNative.glNormal3f(0f, 0f, 1f);
            for (int x = 0; x < TerrainMap.Width; x++)
            {
                float h0 = terrain.GetVertexHeightM(x, TerrainMap.Height);
                float h1 = terrain.GetVertexHeightM(x + 1, TerrainMap.Height);
                GlNative.glVertex3f(x, h0, TerrainMap.Height);
                GlNative.glVertex3f(x, baseY, TerrainMap.Height);
                GlNative.glVertex3f(x + 1, baseY, TerrainMap.Height);
                GlNative.glVertex3f(x + 1, h1, TerrainMap.Height);
            }
            // 북쪽 (-Z)
            GlNative.glNormal3f(0f, 0f, -1f);
            for (int x = 0; x < TerrainMap.Width; x++)
            {
                float h0 = terrain.GetVertexHeightM(x, 0);
                float h1 = terrain.GetVertexHeightM(x + 1, 0);
                GlNative.glVertex3f(x + 1, h1, 0f);
                GlNative.glVertex3f(x + 1, baseY, 0f);
                GlNative.glVertex3f(x, baseY, 0f);
                GlNative.glVertex3f(x, h0, 0f);
            }
            // 서쪽 (-X)
            GlNative.glNormal3f(-1f, 0f, 0f);
            for (int z = 0; z < TerrainMap.Height; z++)
            {
                float h0 = terrain.GetVertexHeightM(0, z);
                float h1 = terrain.GetVertexHeightM(0, z + 1);
                GlNative.glVertex3f(0f, h0, z);
                GlNative.glVertex3f(0f, baseY, z);
                GlNative.glVertex3f(0f, baseY, z + 1);
                GlNative.glVertex3f(0f, h1, z + 1);
            }
            // 동쪽 (+X)
            GlNative.glNormal3f(1f, 0f, 0f);
            for (int z = 0; z < TerrainMap.Height; z++)
            {
                float h0 = terrain.GetVertexHeightM(TerrainMap.Width, z);
                float h1 = terrain.GetVertexHeightM(TerrainMap.Width, z + 1);
                GlNative.glVertex3f(TerrainMap.Width, h1, z + 1);
                GlNative.glVertex3f(TerrainMap.Width, baseY, z + 1);
                GlNative.glVertex3f(TerrainMap.Width, baseY, z);
                GlNative.glVertex3f(TerrainMap.Width, h0, z);
            }
            GlNative.glEnd();
            GlNative.glEndList();

            // 3) 지형 밀착 16m 전술 섹터 격자 + 타일 타입/고도 경계선 Display List
            _terrainGridList = GlNative.glGenLists(1);
            GlNative.glNewList(_terrainGridList, GlNative.GL_COMPILE);

            GlNative.glLineWidth(1f);
            GlNative.glColor4f(0.32f, 0.46f, 0.58f, 0.24f);
            GlNative.glBegin(GlNative.GL_LINES);
            for (int x = 16; x < TerrainMap.Width; x += 16)
            {
                for (int z = 0; z < TerrainMap.Height; z++)
                {
                    float y0 = Math.Max(terrain.GetVertexHeightM(x, z), TerrainMap.WaterSurfaceY) + 0.045f;
                    float y1 = Math.Max(terrain.GetVertexHeightM(x, z + 1), TerrainMap.WaterSurfaceY) + 0.045f;
                    GlNative.glVertex3f(x, y0, z);
                    GlNative.glVertex3f(x, y1, z + 1);
                }
            }
            for (int z = 16; z < TerrainMap.Height; z += 16)
            {
                for (int x = 0; x < TerrainMap.Width; x++)
                {
                    float y0 = Math.Max(terrain.GetVertexHeightM(x, z), TerrainMap.WaterSurfaceY) + 0.045f;
                    float y1 = Math.Max(terrain.GetVertexHeightM(x + 1, z), TerrainMap.WaterSurfaceY) + 0.045f;
                    GlNative.glVertex3f(x, y0, z);
                    GlNative.glVertex3f(x + 1, y1, z);
                }
            }
            GlNative.glEnd();

            // 논리 타일 경계 윤곽선 (지형 종류나 고도 레벨이 바뀌는 경계마다 선명하게 표시)
            GlNative.glLineWidth(1.3f);
            GlNative.glColor4f(0.05f, 0.08f, 0.11f, 0.52f);
            GlNative.glBegin(GlNative.GL_LINES);
            for (int z = 0; z < TerrainMap.Height; z++)
            {
                for (int x = 1; x < TerrainMap.Width; x++)
                {
                    if (terrain.GetTile(x - 1, z) != terrain.GetTile(x, z) ||
                        terrain.GetHeight(x - 1, z) != terrain.GetHeight(x, z))
                    {
                        float y0 = Math.Max(terrain.GetVertexHeightM(x, z), TerrainMap.WaterSurfaceY) + 0.032f;
                        float y1 = Math.Max(terrain.GetVertexHeightM(x, z + 1), TerrainMap.WaterSurfaceY) + 0.032f;
                        GlNative.glVertex3f(x, y0, z);
                        GlNative.glVertex3f(x, y1, z + 1);
                    }
                }
            }
            for (int z = 1; z < TerrainMap.Height; z++)
            {
                for (int x = 0; x < TerrainMap.Width; x++)
                {
                    if (terrain.GetTile(x, z - 1) != terrain.GetTile(x, z) ||
                        terrain.GetHeight(x, z - 1) != terrain.GetHeight(x, z))
                    {
                        float y0 = Math.Max(terrain.GetVertexHeightM(x, z), TerrainMap.WaterSurfaceY) + 0.032f;
                        float y1 = Math.Max(terrain.GetVertexHeightM(x + 1, z), TerrainMap.WaterSurfaceY) + 0.032f;
                        GlNative.glVertex3f(x, y0, z);
                        GlNative.glVertex3f(x + 1, y1, z);
                    }
                }
            }
            GlNative.glEnd();
            GlNative.glEndList();
        }

        private static void GetTileBaseColor(TileTerrain tile, int heightLv, int x, int z, out float r, out float g, out float b, out float checker)
        {
            checker = ((x + z) & 1) == 0 ? 0.018f : -0.018f;
            switch (tile)
            {
                case TileTerrain.Ramp:
                    // 따뜻한 사암 경사로 (통행로 경계가 한눈에 들어오도록 선명한 대비)
                    r = 0.56f + checker; g = 0.47f + checker; b = 0.30f + checker * 0.7f;
                    break;
                case TileTerrain.Obstacle:
                    // 산악 화강암 바위
                    r = 0.40f + checker * 0.8f; g = 0.43f + checker * 0.8f; b = 0.49f + checker * 0.8f;
                    break;
                case TileTerrain.ShallowWater:
                    // 얕은 물 청록 모래바닥
                    r = 0.13f + checker * 0.6f; g = 0.46f + checker * 0.6f; b = 0.56f + checker * 0.6f;
                    break;
                case TileTerrain.DeepWater:
                    // 깊은 물 짙은 해저
                    r = 0.04f + checker * 0.3f; g = 0.12f + checker * 0.3f; b = 0.28f + checker * 0.4f;
                    break;
                default:
                    if (heightLv >= 2)
                    {
                        // Level 2 고지대 선명한 에메랄드 초원
                        r = 0.22f + checker; g = 0.36f + checker; b = 0.25f + checker * 0.8f;
                    }
                    else
                    {
                        // Level 1 평지 짙은 전술 슬레이트
                        r = 0.13f + checker; g = 0.20f + checker; b = 0.22f + checker * 0.8f;
                    }
                    break;
            }
        }

        private static void EmitTileTri(
            float x0, float y0, float z0,
            float x1, float y1, float z1,
            float x2, float y2, float z2,
            TileTerrain tile, float r, float g, float b, float checker)
        {
            float ux = x1 - x0, uy = y1 - y0, uz = z1 - z0;
            float vx = x2 - x0, vy = y2 - y0, vz = z2 - z0;
            float nx = uy * vz - uz * vy;
            float ny = uz * vx - ux * vz;
            float nz = ux * vy - uy * vx;
            float inv = 1f / Math.Max(1e-6f, (float)Math.Sqrt(nx * nx + ny * ny + nz * nz));
            nx *= inv; ny *= inv; nz *= inv;

            float tr = r, tg = g, tb = b;
            if (tile == TileTerrain.Ground && ny < 0.78f)
            {
                // 고지대·평지 사이 급경사 절벽 삼각형은 암벽 바위 색으로 선명하게 구분
                tr = 0.29f + checker;
                tg = 0.27f + checker;
                tb = 0.25f + checker * 0.8f;
            }
            else if (tile == TileTerrain.Obstacle && ny > 0.82f)
            {
                // 산악 봉우리 상단면은 밝은 화강암 능선 강조
                tr = 0.58f + checker;
                tg = 0.62f + checker;
                tb = 0.68f + checker;
            }

            GlNative.glNormal3f(nx, ny, nz);
            GlNative.glColor3f(tr, tg, tb);
            GlNative.glVertex3f(x0, y0, z0);
            GlNative.glVertex3f(x1, y1, z1);
            GlNative.glVertex3f(x2, y2, z2);
        }

        private void DrawTerrain(TerrainMap terrain)
        {
            float mw = PlaytestRtsSystem.MapWidthMm / 1000f;
            float mh = PlaytestRtsSystem.MapHeightMm / 1000f;

            if (terrain != null)
            {
                if (_cachedTerrainRev != terrain.Revision || _terrainMeshList == 0)
                    RebuildTerrainCache(terrain);

                // 1) 부드러운 삼각형 분할 3D 지형 메시 (단일 Display List 호출 · 조명 ON)
                GlNative.glCallList(_terrainMeshList);

                // 2) 반투명 출렁이는 연속 수면 (깊이 버퍼로 자연스러운 곡선 해안선 자동 클리핑!)
                GlNative.glDisable(GlNative.GL_LIGHTING);
                DrawWaterSurface(terrain);

                // 3) 곡면 밀착 8m 전술 섹터 격자
                GlNative.glCallList(_terrainGridList);
            }
            else
            {
                GlNative.glDisable(GlNative.GL_LIGHTING);
                GlNative.glBegin(GlNative.GL_QUADS);
                GlNative.glColor3f(0.11f, 0.15f, 0.20f);
                GlNative.glVertex3f(0f, 0f, 0f);
                GlNative.glVertex3f(mw, 0f, 0f);
                GlNative.glVertex3f(mw, 0f, mh);
                GlNative.glVertex3f(0f, 0f, mh);
                GlNative.glEnd();
            }

            // 외곽 진영 강조 테두리
            GlNative.glLineWidth(2.4f);
            GlNative.glColor3f(BorderAccent.R / 255f, BorderAccent.G / 255f, BorderAccent.B / 255f);
            GlNative.glBegin(GlNative.GL_LINE_LOOP);
            GlNative.glVertex3f(0f, 0.12f, 0f);
            GlNative.glVertex3f(mw, 0.12f, 0f);
            GlNative.glVertex3f(mw, 0.12f, mh);
            GlNative.glVertex3f(0f, 0.12f, mh);
            GlNative.glEnd();

            GlNative.glEnable(GlNative.GL_LIGHTING);
        }

        /// <summary>얕은 물/깊은 물 타일에만 정확히 맞춰 그리는 반투명 수면(수평 런 병합으로 고속·선명한 해안 경계 유지).</summary>
        private void DrawWaterSurface(TerrainMap terrain)
        {
            float baseWy = TerrainMap.WaterSurfaceY;
            float t = _animTime * 2.1f;

            GlNative.glDepthMask(false);
            GlNative.glBegin(GlNative.GL_QUADS);
            for (int z = 0; z < TerrainMap.Height; z++)
            {
                int x = 0;
                while (x < TerrainMap.Width)
                {
                    var tile = terrain.GetTile(x, z);
                    if (tile != TileTerrain.ShallowWater && tile != TileTerrain.DeepWater)
                    {
                        x++;
                        continue;
                    }

                    int x0 = x;
                    while (x < TerrainMap.Width && terrain.GetTile(x, z) == tile)
                        x++;

                    float shimmer = (float)Math.Sin((x0 + x) * 0.14f + z * 0.24f + t) * 0.025f;
                    float wy = baseWy + shimmer * 0.45f;
                    if (tile == TileTerrain.ShallowWater)
                        GlNative.glColor4f(0.12f + shimmer, 0.62f + shimmer, 0.78f + shimmer, 0.52f);
                    else
                        GlNative.glColor4f(0.03f + shimmer * 0.4f, 0.15f + shimmer * 0.5f, 0.37f + shimmer * 0.5f, 0.84f);

                    GlNative.glVertex3f(x0, wy, z);
                    GlNative.glVertex3f(x, wy, z);
                    GlNative.glVertex3f(x, wy, z + 1);
                    GlNative.glVertex3f(x0, wy, z + 1);
                }
            }
            GlNative.glEnd();
            GlNative.glDepthMask(true);
        }

        private static void GetPlayerRgb(int ownerId, out float r, out float g, out float b)
        {
            switch (ownerId)
            {
                case 1: r = 0.24f; g = 0.53f; b = 0.96f; break; // P1 파랑 (FFA)
                case 2: r = 0.93f; g = 0.27f; b = 0.27f; break; // P2 빨강 (FFA)
                case 3: r = 0.06f; g = 0.78f; b = 0.88f; break; // P3 시안 (FFA)
                default: r = 0.98f; g = 0.54f; b = 0.16f; break; // P4 주황 (FFA)
            }
        }

        private void DrawResourceNodes3D(PlaytestRtsSystem rts)
        {
            var nodes = rts.ResourceNodes;
            var terrain = rts.Terrain;
            float pulse = 0.08f * (float)Math.Sin(_animTime * 3.0f);

            for (int i = 0; i < nodes.Count; i++)
            {
                var n = nodes[i];
                if (n.Remaining <= 0) continue;

                float x = n.Xmm / 1000f;
                float z = n.Ymm / 1000f;
                float gy = terrain.GetVisualHeightM(x, z);
                float ratio = Clamp((float)n.Remaining / Math.Max(1, n.MaxAmount), 0.15f, 1f);
                float s = 0.55f + 0.55f * ratio;
                bool occupied = n.OccupiedByUnitId >= 0;

                if (n.Type == ResourceType.TypeB)
                {
                    // B타입(기계/에너지 코어): 산업용 간헐천 기단 + 부유하는 에메랄드/보라 에너지 코어!
                    float r = n.IsRich ? Math.Min(1f, 0.78f + pulse) : Math.Min(1f, 0.14f + pulse * 0.5f);
                    float g = n.IsRich ? Math.Min(1f, 0.34f + pulse) : Math.Min(1f, 0.94f + pulse);
                    float b = n.IsRich ? 0.98f : Math.Min(1f, 0.42f + pulse * 0.5f);

                    GlNative.glDisable(GlNative.GL_LIGHTING);
                    DrawRing(x, gy + 0.06f, z, 1.65f * s, occupied ? 2.4f : 1.5f, r, g, b, occupied ? 0.92f : 0.48f);
                    GlNative.glEnable(GlNative.GL_LIGHTING);

                    GlNative.glPushMatrix();
                    GlNative.glTranslatef(x, gy, z);
                    DrawBox(0f, 0.32f * s, 0f, 2.25f * s, 0.64f * s, 2.25f * s, 0.20f, 0.24f, 0.28f);
                    DrawBox(0f, 0.78f * s, 0f, 1.45f * s, 0.40f * s, 1.45f * s, r * 0.55f, g * 0.55f, b * 0.55f);
                    GlNative.glTranslatef(0f, 1.95f * s + (float)Math.Sin(_animTime * 3.5f + n.Id) * 0.18f, 0f);
                    GlNative.glRotatef(_animTime * 65f + n.Id * 25f, 0f, 1f, 0f);
                    DrawOctahedron(0.85f * s, r, g, b);
                    GlNative.glPopMatrix();
                }
                else
                {
                    // A타입(생체/미네랄): 시안/황금 수정 기둥 클러스터
                    float r = n.IsRich ? Math.Min(1f, 0.96f + pulse) : Math.Min(1f, 0.16f + pulse);
                    float g = n.IsRich ? Math.Min(1f, 0.74f + pulse) : Math.Min(1f, 0.80f + pulse);
                    float b = n.IsRich ? 0.16f : 1.0f;

                    GlNative.glDisable(GlNative.GL_LIGHTING);
                    DrawRing(x, gy + 0.05f, z, 1.50f * s, occupied ? 2.4f : 1.5f, r, g, b, occupied ? 0.92f : 0.45f);
                    GlNative.glEnable(GlNative.GL_LIGHTING);

                    GlNative.glPushMatrix();
                    GlNative.glTranslatef(x, gy, z);
                    DrawPyramid(0f, 0f, 0f, 1.35f * s, 2.55f * s, r, g, b);
                    DrawPyramid(-0.68f * s, 0f, 0.45f * s, 0.88f * s, 1.65f * s, r * 0.85f, g * 0.92f, Math.Min(1f, b + 0.1f));
                    DrawPyramid(0.65f * s, 0f, -0.40f * s, 0.92f * s, 1.85f * s, Math.Min(1f, r + 0.12f), Math.Min(1f, g + 0.12f), b);
                    GlNative.glPopMatrix();
                }
            }
        }

        private void DrawUnit3D(PlaytestRtsSystem.UnitState u, TerrainMap terrain, float alpha, bool selected)
        {
            float x = Lerp(u.PrevXmm, u.Xmm, alpha) / 1000f;
            float z = Lerp(u.PrevYmm, u.Ymm, alpha) / 1000f;
            float groundY = terrain != null ? terrain.GetVisualHeightM(x, z) : 0f;
            float r = u.RadiusMm / 1000f;

            // 접지 그림자 · 얕은 물 물결 링 · 고지대 우위 링 · 선택 링 (비조명)
            GlNative.glDisable(GlNative.GL_LIGHTING);
            DrawFilledDisc(x, groundY + 0.03f, z, r * 1.1f, 0f, 0f, 0f, 0.44f);
            if (u.InShallowWater && !PlaytestRtsSystem.IsBuilding(u.Kind))
            {
                float ripple = r * (1.2f + 0.35f * (float)((_animTime * 2.2f + u.Id * 0.3f) % 1.0));
                float rippleY = Math.Max(groundY + 0.05f, TerrainMap.WaterSurfaceY + 0.03f);
                DrawRing(x, rippleY, z, ripple, 1.8f, 0.55f, 0.92f, 1.0f, 0.80f);
            }
            else if (u.HeightLevel >= 2 && !PlaytestRtsSystem.IsBuilding(u.Kind))
            {
                // 고지대 점령 유닛 은은한 황금빛 오라 링
                DrawRing(x, groundY + 0.045f, z, r * 1.18f, 1.4f, 0.98f, 0.82f, 0.28f, 0.42f);
            }
            if (selected)
                DrawRing(x, groundY + 0.065f, z, r * 1.38f, 2.2f, 0.29f, 0.87f, 0.50f, 0.95f);

            // 건설 중 건물: 하늘색 와이어프레임 비계(Scaffold) 표시
            if (u.IsUnderConstruction)
            {
                float fullH = u.Kind == UnitKind.Base ? 4.4f : (u.Kind == UnitKind.Factory ? 3.5f : 3.1f);
                DrawWireBox(x, groundY + fullH * 0.5f, z, r * 2.0f, fullH, r * 2.0f, 0.30f, 0.88f, 1.0f, 0.85f);
            }
            // 자원 대기 중 일꾼: 은은한 흰/시안 대기 링 표시
            if (u.Kind == UnitKind.Worker && u.IsWaitingForResource)
            {
                DrawRing(x, groundY + 0.055f, z, r * 1.25f, 1.5f, 0.90f, 0.96f, 1.0f, 0.60f);
            }
            GlNative.glEnable(GlNative.GL_LIGHTING);

            GetPlayerRgb(u.OwnerId, out float cr, out float cg, out float cb);

            GlNative.glPushMatrix();
            GlNative.glTranslatef(x, groundY, z);

            if (u.IsUnderConstruction)
            {
                float prog = Clamp((float)u.BuildProgress / Math.Max(1, u.BuildTotalTicks), 0.12f, 1f);
                GlNative.glScalef(1f, prog, 1f);
            }

            if (!PlaytestRtsSystem.IsBuilding(u.Kind))
            {
                float facingDeg = LerpAngleDeg(u.PrevFacingDeg, u.FacingDeg, alpha);
                GlNative.glRotatef(facingDeg, 0f, 1f, 0f);
            }

            switch (u.Kind)
            {
                case UnitKind.Base:
                    DrawBox(0f, 0.9f, 0f, r * 1.9f, 1.8f, r * 1.9f, cr * 0.72f, cg * 0.72f, cb * 0.72f);
                    DrawBox(0f, 2.5f, 0f, r * 1.05f, 1.6f, r * 1.05f, cr, cg, cb);
                    GlNative.glPushMatrix();
                    GlNative.glTranslatef(0f, 4.4f + (float)Math.Sin(_animTime * 3.0f) * 0.25f, 0f);
                    GlNative.glRotatef(_animTime * 70f, 0f, 1f, 0f);
                    DrawOctahedron(1.0f, Math.Min(1f, cr + 0.35f), Math.Min(1f, cg + 0.35f), Math.Min(1f, cb + 0.35f));
                    GlNative.glPopMatrix();
                    break;

                case UnitKind.Barracks:
                    // 병영(보병 생산): 넓은 군수 기단 + 팀 컬러 본관 + 지붕 능선 + 출격 게이트
                    DrawBox(0f, 0.35f, 0f, r * 1.95f, 0.70f, r * 1.85f, 0.22f, 0.26f, 0.32f);
                    DrawBox(0f, 1.45f, 0f, r * 1.68f, 1.60f, r * 1.48f, cr * 0.78f, cg * 0.78f, cb * 0.78f);
                    DrawBox(0f, 2.48f, 0f, r * 1.25f, 0.55f, r * 1.08f, cr, cg, cb);
                    DrawBox(0f, 1.05f, r * 0.78f, r * 0.75f, 0.95f, 0.22f, 0.95f, 0.86f, 0.42f);
                    break;

                case UnitKind.Range:
                    // 사격장(원거리 생산): 정밀 관측탑 + 레이더 안테나 + 청록 조준 링
                    DrawBox(0f, 0.35f, 0f, r * 1.85f, 0.70f, r * 1.85f, 0.20f, 0.28f, 0.34f);
                    DrawBox(0f, 1.35f, 0f, r * 1.45f, 1.35f, r * 1.45f, cr * 0.72f, cg * 0.82f, cb * 0.88f);
                    DrawPyramid(0f, 2.02f, 0f, r * 1.15f, 1.15f, cr, cg, cb);
                    DrawBox(0f, 3.35f, 0f, 0.22f, 0.90f, 0.22f, 0.45f, 0.96f, 1.0f);
                    DrawBox(0f, 1.15f, r * 0.74f, r * 0.65f, 0.55f, 0.22f, 0.35f, 0.95f, 1.0f);
                    break;

                case UnitKind.Factory:
                    // 군수공장(기계 전차 생산): 대형 강철 격납고 + 쌍굴뚝 + 에메랄드 에너지 램프
                    DrawBox(0f, 0.40f, 0f, r * 2.05f, 0.80f, r * 1.95f, 0.24f, 0.26f, 0.30f);
                    DrawBox(0f, 1.65f, 0f, r * 1.80f, 1.75f, r * 1.60f, cr * 0.66f, cg * 0.68f, cb * 0.72f);
                    DrawBox(-r * 0.58f, 3.05f, -r * 0.42f, 0.48f, 1.45f, 0.48f, 0.35f, 0.38f, 0.44f);
                    DrawBox(r * 0.58f, 3.05f, -r * 0.42f, 0.48f, 1.45f, 0.48f, 0.35f, 0.38f, 0.44f);
                    DrawBox(0f, 2.65f, r * 0.15f, r * 1.15f, 0.42f, r * 0.85f, cr, cg, cb);
                    DrawBox(0f, 1.10f, r * 0.82f, r * 0.95f, 1.10f, 0.24f, 0.22f, 0.95f, 0.52f);
                    break;

                case UnitKind.Turret:
                    // 방어 포탑: 고정 콘크리트 포대 + 적을 향해 회전하는 쌍열 포탑 헤드!
                    DrawBox(0f, 0.65f, 0f, r * 1.65f, 1.30f, r * 1.65f, 0.30f, 0.34f, 0.40f);
                    DrawBox(0f, 1.45f, 0f, r * 1.20f, 0.42f, r * 1.20f, cr * 0.8f, cg * 0.8f, cb * 0.8f);
                    GlNative.glPushMatrix();
                    float turretYaw = LerpAngleDeg(u.PrevFacingDeg, u.FacingDeg, alpha);
                    GlNative.glRotatef(turretYaw, 0f, 1f, 0f);
                    DrawBox(0f, 2.05f, -0.10f, r * 1.05f, 0.78f, r * 1.15f, cr, cg, cb);
                    DrawBox(-0.26f, 2.10f, r * 0.95f, 0.20f, 0.20f, r * 1.25f, 0.88f, 0.92f, 0.98f);
                    DrawBox(0.26f, 2.10f, r * 0.95f, 0.20f, 0.20f, r * 1.25f, 0.88f, 0.92f, 0.98f);
                    GlNative.glPopMatrix();
                    break;

                case UnitKind.Worker:
                    // 일꾼/수확기: 노란 작업 캡 + 전방 채굴 집게 + 적재 광물 수정 표시!
                    DrawBox(0f, 0.48f, 0f, r * 1.35f, 0.74f, r * 1.55f, cr * 0.85f, cg * 0.85f, cb * 0.85f);
                    DrawBox(0f, 1.05f, r * 0.18f, r * 0.85f, 0.48f, r * 0.75f, 0.96f, 0.80f, 0.22f);
                    DrawBox(-r * 0.44f, 0.48f, r * 0.92f, 0.16f, 0.20f, r * 0.65f, 0.85f, 0.90f, 0.96f);
                    DrawBox(r * 0.44f, 0.48f, r * 0.92f, 0.16f, 0.20f, r * 0.65f, 0.85f, 0.90f, 0.96f);
                    if (u.CarryAmount > 0)
                    {
                        bool richCargo = u.CarryAmount > 20;
                        bool isB = u.CarryType == ResourceType.TypeB;
                        GlNative.glPushMatrix();
                        GlNative.glTranslatef(0f, 1.42f, -r * 0.28f);
                        GlNative.glRotatef(_animTime * 90f, 0f, 1f, 0f);
                        if (isB)
                            DrawOctahedron(0.44f, richCargo ? 0.82f : 0.18f, richCargo ? 0.38f : 0.96f, richCargo ? 1.0f : 0.45f);
                        else
                            DrawOctahedron(0.42f, richCargo ? 1.0f : 0.25f, richCargo ? 0.82f : 0.92f, richCargo ? 0.20f : 1.0f);
                        GlNative.glPopMatrix();
                    }
                    break;

                case UnitKind.Heavy:
                    // 좌·우 무한궤도 (앞방향 = +Z)
                    DrawBox(-r * 0.74f, 0.34f, 0f, r * 0.38f, 0.64f, r * 2.05f, 0.22f, 0.25f, 0.30f);
                    DrawBox(r * 0.74f, 0.34f, 0f, r * 0.38f, 0.64f, r * 2.05f, 0.22f, 0.25f, 0.30f);
                    // 차체 + 전방 장갑판
                    DrawBox(0f, 0.62f, -r * 0.05f, r * 1.28f, 0.86f, r * 1.82f, cr * 0.76f, cg * 0.76f, cb * 0.76f);
                    DrawBox(0f, 0.60f, r * 0.88f, r * 1.15f, 0.44f, r * 0.22f, Math.Min(1f, cr + 0.25f), Math.Min(1f, cg + 0.25f), Math.Min(1f, cb + 0.25f));
                    // 포탑 + 전방(+Z) 장포신
                    DrawBox(0f, 1.38f, -r * 0.08f, r * 1.02f, 0.68f, r * 1.12f, cr, cg, cb);
                    DrawBox(0f, 1.42f, r * 0.92f, 0.28f, 0.28f, r * 1.32f, 0.84f, 0.88f, 0.94f);
                    DrawBox(0f, 1.42f, r * 1.60f, 0.36f, 0.36f, 0.22f, 1.0f, 0.82f, 0.38f);
                    break;

                case UnitKind.Ranger:
                    // 본체 + 상단 조준 코어 + 전방(+Z) 장거리 레일건
                    DrawPyramid(0f, 0.08f, -r * 0.06f, r * 1.50f, 1.92f, cr, cg, cb);
                    DrawBox(0f, 2.12f, -r * 0.05f, 0.44f, 0.44f, 0.44f, 0.96f, 0.95f, 0.62f);
                    DrawBox(0f, 1.18f, r * 0.72f, 0.20f, 0.22f, r * 1.48f, 0.88f, 0.92f, 0.98f);
                    DrawBox(0f, 1.18f, r * 1.48f, 0.24f, 0.24f, 0.20f, 0.55f, 0.95f, 1.0f);
                    break;

                default: // Infantry
                    // 몸통 + 헬멧 + 전방 바이저 + 우측 전방(+Z) 소총 + 좌측 방패
                    DrawBox(0f, 0.75f, 0f, r * 1.16f, 1.38f, r * 0.96f, cr, cg, cb);
                    DrawBox(0f, 1.72f, 0f, r * 0.76f, 0.58f, r * 0.76f, Math.Min(1f, cr + 0.30f), Math.Min(1f, cg + 0.30f), Math.Min(1f, cb + 0.30f));
                    DrawBox(0f, 1.72f, r * 0.40f, r * 0.54f, 0.20f, 0.12f, 0.95f, 0.98f, 1.0f);
                    DrawBox(r * 0.58f, 0.96f, r * 0.52f, 0.18f, 0.20f, r * 1.18f, 0.82f, 0.86f, 0.92f);
                    DrawBox(-r * 0.62f, 0.82f, r * 0.34f, 0.16f, 0.82f, r * 0.62f, cr * 0.65f, cg * 0.65f, cb * 0.65f);
                    break;
            }

            GlNative.glPopMatrix();
        }

        private void DrawOrderLines3D(PlaytestRtsSystem rts, float alpha, HashSet<int> selectedIds)
        {
            if (selectedIds == null || selectedIds.Count == 0) return;
            var terrain = rts.Terrain;
            GlNative.glLineWidth(1.5f);
            GlNative.glBegin(GlNative.GL_LINES);
            for (int i = 0; i < rts.Units.Count; i++)
            {
                var u = rts.Units[i];
                if (!selectedIds.Contains(u.Id) || u.Order == UnitOrder.Idle) continue;
                float x = Lerp(u.PrevXmm, u.Xmm, alpha) / 1000f;
                float z = Lerp(u.PrevYmm, u.Ymm, alpha) / 1000f;
                float y0 = terrain.GetVisualHeightM(x, z) + 0.22f;

                if (u.Order == UnitOrder.AttackUnit)
                {
                    var tgt = rts.FindUnit(u.TargetUnitId);
                    if (tgt == null) continue;
                    float tx = tgt.Xmm / 1000f;
                    float tz = tgt.Ymm / 1000f;
                    float ty = terrain.GetVisualHeightM(tx, tz) + 0.22f;
                    GlNative.glColor4f(0.98f, 0.45f, 0.45f, 0.65f);
                    GlNative.glVertex3f(x, y0, z);
                    GlNative.glVertex3f(tx, ty, tz);
                }
                else
                {
                    if (u.Order == UnitOrder.AttackMove) GlNative.glColor4f(0.98f, 0.57f, 0.24f, 0.70f);
                    else GlNative.glColor4f(0.29f, 0.87f, 0.50f, 0.65f);

                    // 하이브리드 FlowField 경로 또는 A* 웨이포인트 선 표시 (렌더링 전용 비생성 Peek 사용)
                    if (u.UseFlowField)
                    {
                        var ff = rts.FlowFields.Peek(u.FlowGoalX, u.FlowGoalY);
                        if (ff != null)
                        {
                            int tx = Math.Max(0, Math.Min(TerrainMap.Width - 1, u.Xmm / TerrainMap.TileSizeMm));
                            int ty = Math.Max(0, Math.Min(TerrainMap.Height - 1, u.Ymm / TerrainMap.TileSizeMm));
                            float px = x, py = y0, pz = z;
                            for (int step = 0; step < 96; step++)
                            {
                                byte dir = ff.GetDirection(tx, ty);
                                if (dir >= 8) break;
                                tx += TerrainMap.DirX[dir];
                                ty += TerrainMap.DirY[dir];
                                float nx = tx + 0.5f;
                                float nz = ty + 0.5f;
                                float ny = terrain.GetVisualHeightM(nx, nz) + 0.24f;
                                GlNative.glVertex3f(px, py, pz);
                                GlNative.glVertex3f(nx, ny, nz);
                                px = nx; py = ny; pz = nz;
                            }
                        }
                        else
                        {
                            float tx = u.TargetXmm / 1000f;
                            float tz = u.TargetYmm / 1000f;
                            float ty = terrain.GetVisualHeightM(tx, tz) + 0.22f;
                            GlNative.glVertex3f(x, y0, z);
                            GlNative.glVertex3f(tx, ty, tz);
                        }
                    }
                    else if (u.Path != null && u.PathIndex < u.Path.Count)
                    {
                        float px = x, py = y0, pz = z;
                        for (int k = u.PathIndex; k < u.Path.Count; k++)
                        {
                            float nx = u.Path[k].X + 0.5f;
                            float nz = u.Path[k].Y + 0.5f;
                            float ny = terrain.GetVisualHeightM(nx, nz) + 0.22f;
                            GlNative.glVertex3f(px, py, pz);
                            GlNative.glVertex3f(nx, ny, nz);
                            px = nx; py = ny; pz = nz;
                        }
                    }
                    else
                    {
                        float tx = u.TargetXmm / 1000f;
                        float tz = u.TargetYmm / 1000f;
                        float ty = terrain.GetVisualHeightM(tx, tz) + 0.22f;
                        GlNative.glVertex3f(x, y0, z);
                        GlNative.glVertex3f(tx, ty, tz);
                    }
                }
            }
            GlNative.glEnd();
        }

        /// <summary>디버그 전용: 선택 유닛(또는 최근 생성)의 Flow Field 방향 벡터를 3D 지형 위에 시각화합니다 (읽기 전용 Peek).</summary>
        private void DrawFlowFieldDebug3D(PlaytestRtsSystem rts, HashSet<int> selectedIds)
        {
            FlowFieldSlot ff = null;
            if (selectedIds != null && selectedIds.Count > 0)
            {
                for (int i = 0; i < rts.Units.Count; i++)
                {
                    var u = rts.Units[i];
                    if (selectedIds.Contains(u.Id) && u.UseFlowField)
                    {
                        ff = rts.FlowFields.Peek(u.FlowGoalX, u.FlowGoalY);
                        if (ff != null) break;
                    }
                }
            }
            if (ff == null)
                ff = rts.FlowFields.PeekMostRecent();
            if (ff == null) return;

            var terrain = rts.Terrain;
            int minX = Math.Max(0, ((int)CamX - 72) & ~3);
            int maxX = Math.Min(TerrainMap.Width - 1, (int)CamX + 72);
            int minZ = Math.Max(0, ((int)CamZ - 72) & ~3);
            int maxZ = Math.Min(TerrainMap.Height - 1, (int)CamZ + 72);

            GlNative.glLineWidth(1.5f);
            GlNative.glBegin(GlNative.GL_LINES);
            for (int z = minZ; z <= maxZ; z += 4)
            {
                for (int x = minX; x <= maxX; x += 4)
                {
                    byte dir = ff.GetDirection(x, z);
                    if (dir >= 8) continue;
                    float dx = TerrainMap.DirX[dir];
                    float dz = TerrainMap.DirY[dir];
                    float len = (dx != 0f && dz != 0f) ? 1.45f : 1.95f;
                    float sx = x + 0.5f;
                    float sz = z + 0.5f;
                    float ex = sx + dx * len;
                    float ez = sz + dz * len;
                    float sy = terrain.GetVisualHeightM(sx, sz) + 0.16f;
                    float ey = terrain.GetVisualHeightM(ex, ez) + 0.16f;

                    GlNative.glColor4f(0.20f, 0.90f, 1.0f, 0.62f);
                    GlNative.glVertex3f(sx, sy, sz);
                    GlNative.glVertex3f(ex, ey, ez);

                    // 화살촉 팁
                    float px = -dz * 0.35f;
                    float pz = dx * 0.35f;
                    float bx = ex - dx * 0.45f;
                    float bz = ez - dz * 0.45f;
                    GlNative.glColor4f(0.65f, 1.0f, 1.0f, 0.78f);
                    GlNative.glVertex3f(ex, ey, ez);
                    GlNative.glVertex3f(bx + px, ey, bz + pz);
                    GlNative.glVertex3f(ex, ey, ez);
                    GlNative.glVertex3f(bx - px, ey, bz - pz);
                }
            }
            GlNative.glEnd();

            // 목표 타일 강조 링
            float gx = ff.GoalX + 0.5f;
            float gz = ff.GoalY + 0.5f;
            float gy = terrain.GetVisualHeightM(gx, gz) + 0.18f;
            DrawRing(gx, gy, gz, 2.2f, 2.6f, 1.0f, 0.85f, 0.20f, 0.95f);
        }

        private void DrawWorkEffects3D(PlaytestRtsSystem rts)
        {
            if (rts.RecentWorkEffects.Count == 0) return;
            var terrain = rts.Terrain;
            GlNative.glLineWidth(2.2f);
            GlNative.glBegin(GlNative.GL_LINES);
            for (int i = 0; i < rts.RecentWorkEffects.Count; i++)
            {
                var fx = rts.RecentWorkEffects[i];
                float sx = fx.FromXmm / 1000f, sz = fx.FromYmm / 1000f;
                float tx = fx.ToXmm / 1000f, tz = fx.ToYmm / 1000f;
                float sy = terrain.GetVisualHeightM(sx, sz) + 0.85f;
                float ty = terrain.GetVisualHeightM(tx, tz) + (fx.IsBuild ? 1.35f : 1.05f);

                if (fx.IsBuild)
                    GlNative.glColor4f(1.0f, 0.75f, 0.22f, 0.95f); // 건설 용접 스파크
                else if (fx.ResourceType == ResourceType.TypeB)
                    GlNative.glColor4f(fx.IsRich ? 0.85f : 0.22f, fx.IsRich ? 0.40f : 0.98f, fx.IsRich ? 1.0f : 0.48f, 0.92f); // B자원(기계) 채굴 빔
                else if (fx.IsRich)
                    GlNative.glColor4f(1.0f, 0.88f, 0.30f, 0.90f); // 풍부한 A자원 채굴 빔
                else
                    GlNative.glColor4f(0.30f, 0.92f, 1.0f, 0.90f); // 일반 A자원 채굴 빔

                GlNative.glVertex3f(sx, sy, sz);
                GlNative.glVertex3f(tx, ty, tz);
            }
            GlNative.glEnd();
        }

        private void DrawBuildGhost3D(GlBuildGhost ghost, TerrainMap terrain)
        {
            float x = ghost.Xmm / 1000f;
            float z = ghost.Ymm / 1000f;
            float gy = terrain != null ? terrain.GetVisualHeightM(x, z) : 0f;
            float r = PlaytestRtsSystem.GetUnitRadiusMm(ghost.Kind) / 1000f;
            float h = ghost.Kind == UnitKind.Base ? 4.2f : (ghost.Kind == UnitKind.Factory ? 3.4f : (ghost.Kind == UnitKind.Turret ? 2.6f : 3.0f));

            float cr = ghost.CanPlace ? 0.22f : 0.98f;
            float cg = ghost.CanPlace ? 0.95f : 0.28f;
            float cb = ghost.CanPlace ? 0.52f : 0.28f;

            DrawFilledDisc(x, gy + 0.08f, z, r * 1.15f, cr, cg, cb, 0.28f);
            DrawWireBox(x, gy + h * 0.5f, z, r * 2.0f, h, r * 2.0f, cr, cg, cb, 0.95f);
        }

        private void DrawAttackBeams3D(PlaytestRtsSystem rts)
        {
            if (rts.RecentEffects.Count == 0) return;
            var terrain = rts.Terrain;
            GlNative.glLineWidth(2.8f);
            GlNative.glBegin(GlNative.GL_LINES);
            for (int i = 0; i < rts.RecentEffects.Count; i++)
            {
                var fx = rts.RecentEffects[i];
                float sx = fx.FromXmm / 1000f;
                float sz = fx.FromYmm / 1000f;
                float tx = fx.ToXmm / 1000f;
                float tz = fx.ToYmm / 1000f;
                float sy = terrain.GetVisualHeightM(sx, sz) + 1.45f;
                float ty = terrain.GetVisualHeightM(tx, tz) + 1.15f;

                if (fx.HighGroundBonus)
                {
                    // 고지대 보너스 사격 (+30% 화력): 밝은 황금빛 탄도!
                    GlNative.glColor4f(1.0f, 0.90f, 0.35f, 0.96f);
                }
                else
                {
                    GetPlayerRgb(fx.OwnerId, out float br, out float bg, out float bb);
                    GlNative.glColor4f(Math.Min(1f, br + 0.25f), Math.Min(1f, bg + 0.25f), Math.Min(1f, bb + 0.25f), 0.92f);
                }
                GlNative.glVertex3f(sx, sy, sz);
                GlNative.glVertex3f(tx, ty, tz);
            }
            GlNative.glEnd();
        }

        private void DrawClickPulses3D(List<GlClickPulse> pulses, TerrainMap terrain)
        {
            if (pulses == null || pulses.Count == 0) return;
            for (int i = 0; i < pulses.Count; i++)
            {
                var p = pulses[i];
                float t = Clamp(p.Age / 0.45f, 0f, 1f);
                float radius = 0.6f + t * 2.8f;
                float px = p.Xmm / 1000f;
                float pz = p.Ymm / 1000f;
                float py = (terrain != null ? terrain.GetVisualHeightM(px, pz) : 0f) + 0.10f;
                DrawRing(px, py, pz, radius, 2.2f, p.R, p.G, p.B, 1f - t);
            }
        }

        private void DrawHealthBars2D(PlaytestRtsSystem rts, float alpha, HashSet<int> selectedIds)
        {
            var terrain = rts.Terrain;
            for (int i = 0; i < rts.Units.Count; i++)
            {
                var u = rts.Units[i];
                bool selected = selectedIds != null && selectedIds.Contains(u.Id);
                bool isBldg = PlaytestRtsSystem.IsBuilding(u.Kind);
                bool isGathering = u.Kind == UnitKind.Worker && u.Order == UnitOrder.Gather && u.GatherWorkTicks > 0 && u.GatherTotalTicks > 0;
                bool isTraining = isBldg && !u.IsUnderConstruction && u.TrainQueue.Count > 0 && u.TrainTotalTicks > 0;
                bool showHp = u.Hp < u.MaxHp || isBldg || selected;
                if (!showHp && !isGathering) continue;

                float x = Lerp(u.PrevXmm, u.Xmm, alpha) / 1000f;
                float z = Lerp(u.PrevYmm, u.Ymm, alpha) / 1000f;
                float groundY = terrain != null ? terrain.GetVisualHeightM(x, z) : 0f;
                float topY = groundY + (u.Kind == UnitKind.Base ? 5.8f : (isBldg ? 3.8f : 2.6f));

                if (!WorldToScreen(x, topY, z, out var sp)) continue;

                float bw = u.Kind == UnitKind.Base ? 52f : (isBldg ? 40f : 28f);
                float bh = isBldg ? 6f : 4f;
                float bx = sp.X - bw * 0.5f;
                float by = sp.Y - bh;

                if (showHp)
                {
                    float ratio = Clamp((float)u.Hp / u.MaxHp, 0f, 1f);

                    // 배경
                    GlNative.glColor4f(0.06f, 0.09f, 0.15f, 0.85f);
                    DrawRect2D(bx - 1, by - 1, bw + 2, bh + 2);

                    // HP 채움
                    if (ratio > 0.5f) GlNative.glColor4f(0.29f, 0.87f, 0.50f, 0.95f);
                    else if (ratio > 0.25f) GlNative.glColor4f(0.98f, 0.80f, 0.08f, 0.95f);
                    else GlNative.glColor4f(0.97f, 0.44f, 0.44f, 0.95f);
                    DrawRect2D(bx, by, bw * ratio, bh);
                }

                // 건설 중 건물: 하늘색 건설 진행도 바
                if (u.IsUnderConstruction && u.BuildTotalTicks > 0)
                {
                    float bp = Clamp((float)u.BuildProgress / u.BuildTotalTicks, 0f, 1f);
                    GlNative.glColor4f(0.06f, 0.09f, 0.15f, 0.85f);
                    DrawRect2D(bx - 1, by + bh + 2, bw + 2, 5);
                    GlNative.glColor4f(0.22f, 0.82f, 0.98f, 0.95f);
                    DrawRect2D(bx, by + bh + 3, bw * bp, 3);
                }
                // 생산 중 건물: 황금색 생산 진행도 바 + 대기열 핍(1~5개)
                else if (isTraining)
                {
                    float tp = Clamp((float)u.TrainProgress / u.TrainTotalTicks, 0f, 1f);
                    float py = by + bh + 2;
                    GlNative.glColor4f(0.06f, 0.09f, 0.15f, 0.88f);
                    DrawRect2D(bx - 1, py, bw + 2, 5);
                    GlNative.glColor4f(0.98f, 0.76f, 0.18f, 0.96f);
                    DrawRect2D(bx, py + 1, bw * tp, 3);

                    int qLen = Math.Min(PlaytestRtsSystem.MaxTrainQueue, u.TrainQueue.Count);
                    for (int q = 0; q < qLen; q++)
                    {
                        float px = bx + q * 6f;
                        GlNative.glColor4f(0.06f, 0.09f, 0.15f, 0.90f);
                        DrawRect2D(px - 0.5f, py + 6.5f, 5f, 4f);
                        if (q == 0) GlNative.glColor4f(1.0f, 0.85f, 0.25f, 0.96f);
                        else GlNative.glColor4f(0.75f, 0.82f, 0.92f, 0.88f);
                        DrawRect2D(px, py + 7f, 4f, 3f);
                    }
                }
                // 채집 중 일꾼: 자원 타입별 채집 진행도 바 (A=시안, B=에메랄드)
                else if (isGathering)
                {
                    float gp = Clamp((float)u.GatherWorkTicks / u.GatherTotalTicks, 0f, 1f);
                    float gy = showHp ? (by + bh + 2) : (by + 1);
                    GlNative.glColor4f(0.06f, 0.09f, 0.15f, 0.85f);
                    DrawRect2D(bx - 1, gy, bw + 2, 4);
                    if (u.DesiredResourceType == ResourceType.TypeB)
                        GlNative.glColor4f(0.20f, 0.96f, 0.52f, 0.95f);
                    else
                        GlNative.glColor4f(0.28f, 0.90f, 1.0f, 0.95f);
                    DrawRect2D(bx, gy + 0.5f, bw * gp, 3);
                }
            }
        }

        private void DrawDragBox2D(Rectangle rect)
        {
            GlNative.glColor4f(0.29f, 0.87f, 0.50f, 0.18f);
            DrawRect2D(rect.X, rect.Y, rect.Width, rect.Height);

            GlNative.glLineWidth(1.5f);
            GlNative.glColor4f(0.29f, 0.87f, 0.50f, 0.85f);
            GlNative.glBegin(GlNative.GL_LINE_LOOP);
            GlNative.glVertex2f(rect.Left, rect.Top);
            GlNative.glVertex2f(rect.Right, rect.Top);
            GlNative.glVertex2f(rect.Right, rect.Bottom);
            GlNative.glVertex2f(rect.Left, rect.Bottom);
            GlNative.glEnd();
        }

        #endregion

        #region 기본 3D/2D 프리미티브

        private static void BeginOrtho2D(int w, int h)
        {
            GlNative.glDisable(GlNative.GL_DEPTH_TEST);
            GlNative.glDepthMask(false);
            GlNative.glMatrixMode(GlNative.GL_PROJECTION);
            GlNative.glLoadIdentity();
            GlNative.glOrtho(0, w, h, 0, -1, 1);
            GlNative.glMatrixMode(GlNative.GL_MODELVIEW);
            GlNative.glLoadIdentity();
        }

        private static void EndOrtho2D()
        {
            GlNative.glDepthMask(true);
            GlNative.glEnable(GlNative.GL_DEPTH_TEST);
        }

        private static void DrawRect2D(float x, float y, float w, float h)
        {
            GlNative.glBegin(GlNative.GL_QUADS);
            GlNative.glVertex2f(x, y);
            GlNative.glVertex2f(x + w, y);
            GlNative.glVertex2f(x + w, y + h);
            GlNative.glVertex2f(x, y + h);
            GlNative.glEnd();
        }

        private static void DrawBoxTwoTone(
            float cx, float y0, float y1, float cz, float sx, float sz,
            float topR, float topG, float topB,
            float sideR, float sideG, float sideB)
        {
            float hx = sx * 0.5f, hz = sz * 0.5f;
            float x0 = cx - hx, x1 = cx + hx;
            float z0 = cz - hz, z1 = cz + hz;

            GlNative.glBegin(GlNative.GL_QUADS);
            // 상면
            GlNative.glColor3f(topR, topG, topB);
            GlNative.glNormal3f(0, 1, 0);
            GlNative.glVertex3f(x0, y1, z0); GlNative.glVertex3f(x0, y1, z1); GlNative.glVertex3f(x1, y1, z1); GlNative.glVertex3f(x1, y1, z0);
            // 절벽/측면 4면
            GlNative.glColor3f(sideR, sideG, sideB);
            GlNative.glNormal3f(0, 0, 1);
            GlNative.glVertex3f(x0, y0, z1); GlNative.glVertex3f(x1, y0, z1); GlNative.glVertex3f(x1, y1, z1); GlNative.glVertex3f(x0, y1, z1);
            GlNative.glNormal3f(0, 0, -1);
            GlNative.glVertex3f(x1, y0, z0); GlNative.glVertex3f(x0, y0, z0); GlNative.glVertex3f(x0, y1, z0); GlNative.glVertex3f(x1, y1, z0);
            GlNative.glNormal3f(1, 0, 0);
            GlNative.glVertex3f(x1, y0, z1); GlNative.glVertex3f(x1, y0, z0); GlNative.glVertex3f(x1, y1, z0); GlNative.glVertex3f(x1, y1, z1);
            GlNative.glNormal3f(-1, 0, 0);
            GlNative.glVertex3f(x0, y0, z0); GlNative.glVertex3f(x0, y0, z1); GlNative.glVertex3f(x0, y1, z1); GlNative.glVertex3f(x0, y1, z0);
            GlNative.glEnd();
        }

        private static void DrawBox(float cx, float cy, float cz, float sx, float sy, float sz, float r, float g, float b)
        {
            float hx = sx * 0.5f, hy = sy * 0.5f, hz = sz * 0.5f;
            float x0 = cx - hx, x1 = cx + hx;
            float y0 = cy - hy, y1 = cy + hy;
            float z0 = cz - hz, z1 = cz + hz;

            GlNative.glColor3f(r, g, b);
            GlNative.glBegin(GlNative.GL_QUADS);
            // 상면
            GlNative.glNormal3f(0, 1, 0);
            GlNative.glVertex3f(x0, y1, z0); GlNative.glVertex3f(x0, y1, z1); GlNative.glVertex3f(x1, y1, z1); GlNative.glVertex3f(x1, y1, z0);
            // 앞면 (+Z)
            GlNative.glNormal3f(0, 0, 1);
            GlNative.glVertex3f(x0, y0, z1); GlNative.glVertex3f(x1, y0, z1); GlNative.glVertex3f(x1, y1, z1); GlNative.glVertex3f(x0, y1, z1);
            // 뒷면 (-Z)
            GlNative.glNormal3f(0, 0, -1);
            GlNative.glVertex3f(x1, y0, z0); GlNative.glVertex3f(x0, y0, z0); GlNative.glVertex3f(x0, y1, z0); GlNative.glVertex3f(x1, y1, z0);
            // 우측면 (+X)
            GlNative.glNormal3f(1, 0, 0);
            GlNative.glVertex3f(x1, y0, z1); GlNative.glVertex3f(x1, y0, z0); GlNative.glVertex3f(x1, y1, z0); GlNative.glVertex3f(x1, y1, z1);
            // 좌측면 (-X)
            GlNative.glNormal3f(-1, 0, 0);
            GlNative.glVertex3f(x0, y0, z0); GlNative.glVertex3f(x0, y0, z1); GlNative.glVertex3f(x0, y1, z1); GlNative.glVertex3f(x0, y1, z0);
            GlNative.glEnd();
        }

        private static void DrawPyramid(float cx, float y0, float cz, float baseSize, float height, float r, float g, float b)
        {
            float h = baseSize * 0.5f;
            float y1 = y0 + height;
            GlNative.glColor3f(r, g, b);
            GlNative.glBegin(GlNative.GL_TRIANGLES);
            GlNative.glNormal3f(0, 0.5f, 0.86f);
            GlNative.glVertex3f(cx, y1, cz); GlNative.glVertex3f(cx - h, y0, cz + h); GlNative.glVertex3f(cx + h, y0, cz + h);
            GlNative.glNormal3f(0.86f, 0.5f, 0);
            GlNative.glVertex3f(cx, y1, cz); GlNative.glVertex3f(cx + h, y0, cz + h); GlNative.glVertex3f(cx + h, y0, cz - h);
            GlNative.glNormal3f(0, 0.5f, -0.86f);
            GlNative.glVertex3f(cx, y1, cz); GlNative.glVertex3f(cx + h, y0, cz - h); GlNative.glVertex3f(cx - h, y0, cz - h);
            GlNative.glNormal3f(-0.86f, 0.5f, 0);
            GlNative.glVertex3f(cx, y1, cz); GlNative.glVertex3f(cx - h, y0, cz - h); GlNative.glVertex3f(cx - h, y0, cz + h);
            GlNative.glEnd();
        }

        private static void DrawOctahedron(float s, float r, float g, float b)
        {
            GlNative.glColor3f(r, g, b);
            GlNative.glBegin(GlNative.GL_TRIANGLES);
            // 상단 4면
            GlNative.glNormal3f(0.5f, 0.7f, 0.5f); GlNative.glVertex3f(0, s, 0); GlNative.glVertex3f(0, 0, s); GlNative.glVertex3f(s, 0, 0);
            GlNative.glNormal3f(0.5f, 0.7f, -0.5f); GlNative.glVertex3f(0, s, 0); GlNative.glVertex3f(s, 0, 0); GlNative.glVertex3f(0, 0, -s);
            GlNative.glNormal3f(-0.5f, 0.7f, -0.5f); GlNative.glVertex3f(0, s, 0); GlNative.glVertex3f(0, 0, -s); GlNative.glVertex3f(-s, 0, 0);
            GlNative.glNormal3f(-0.5f, 0.7f, 0.5f); GlNative.glVertex3f(0, s, 0); GlNative.glVertex3f(-s, 0, 0); GlNative.glVertex3f(0, 0, s);
            // 하단 4면
            GlNative.glNormal3f(0.5f, -0.7f, 0.5f); GlNative.glVertex3f(0, -s, 0); GlNative.glVertex3f(s, 0, 0); GlNative.glVertex3f(0, 0, s);
            GlNative.glNormal3f(0.5f, -0.7f, -0.5f); GlNative.glVertex3f(0, -s, 0); GlNative.glVertex3f(0, 0, -s); GlNative.glVertex3f(s, 0, 0);
            GlNative.glNormal3f(-0.5f, -0.7f, -0.5f); GlNative.glVertex3f(0, -s, 0); GlNative.glVertex3f(-s, 0, 0); GlNative.glVertex3f(0, 0, -s);
            GlNative.glNormal3f(-0.5f, -0.7f, 0.5f); GlNative.glVertex3f(0, -s, 0); GlNative.glVertex3f(0, 0, s); GlNative.glVertex3f(-s, 0, 0);
            GlNative.glEnd();
        }

        private static void DrawFilledDisc(float cx, float y, float cz, float radius, float r, float g, float b, float a)
        {
            const int segs = 16;
            GlNative.glColor4f(r, g, b, a);
            GlNative.glBegin(GlNative.GL_TRIANGLE_FAN);
            GlNative.glVertex3f(cx, y, cz);
            for (int i = 0; i <= segs; i++)
            {
                double ang = i * (Math.PI * 2.0 / segs);
                GlNative.glVertex3f(cx + (float)Math.Cos(ang) * radius, y, cz + (float)Math.Sin(ang) * radius);
            }
            GlNative.glEnd();
        }

        private static void DrawWireBox(float cx, float cy, float cz, float sx, float sy, float sz, float r, float g, float b, float a)
        {
            float hx = sx * 0.5f, hy = sy * 0.5f, hz = sz * 0.5f;
            float x0 = cx - hx, x1 = cx + hx;
            float y0 = cy - hy, y1 = cy + hy;
            float z0 = cz - hz, z1 = cz + hz;

            GlNative.glLineWidth(1.8f);
            GlNative.glColor4f(r, g, b, a);
            GlNative.glBegin(GlNative.GL_LINES);
            // 바닥 4변
            GlNative.glVertex3f(x0, y0, z0); GlNative.glVertex3f(x1, y0, z0);
            GlNative.glVertex3f(x1, y0, z0); GlNative.glVertex3f(x1, y0, z1);
            GlNative.glVertex3f(x1, y0, z1); GlNative.glVertex3f(x0, y0, z1);
            GlNative.glVertex3f(x0, y0, z1); GlNative.glVertex3f(x0, y0, z0);
            // 상단 4변
            GlNative.glVertex3f(x0, y1, z0); GlNative.glVertex3f(x1, y1, z0);
            GlNative.glVertex3f(x1, y1, z0); GlNative.glVertex3f(x1, y1, z1);
            GlNative.glVertex3f(x1, y1, z1); GlNative.glVertex3f(x0, y1, z1);
            GlNative.glVertex3f(x0, y1, z1); GlNative.glVertex3f(x0, y1, z0);
            // 기둥 4개
            GlNative.glVertex3f(x0, y0, z0); GlNative.glVertex3f(x0, y1, z0);
            GlNative.glVertex3f(x1, y0, z0); GlNative.glVertex3f(x1, y1, z0);
            GlNative.glVertex3f(x1, y0, z1); GlNative.glVertex3f(x1, y1, z1);
            GlNative.glVertex3f(x0, y0, z1); GlNative.glVertex3f(x0, y1, z1);
            GlNative.glEnd();
        }

        private static void DrawRing(float cx, float y, float cz, float radius, float width, float r, float g, float b, float a)
        {
            const int segs = 24;
            GlNative.glLineWidth(width);
            GlNative.glColor4f(r, g, b, a);
            GlNative.glBegin(GlNative.GL_LINE_LOOP);
            for (int i = 0; i < segs; i++)
            {
                double ang = i * (Math.PI * 2.0 / segs);
                GlNative.glVertex3f(cx + (float)Math.Cos(ang) * radius, y, cz + (float)Math.Sin(ang) * radius);
            }
            GlNative.glEnd();
        }

        private static float Lerp(int a, int b, float t) => a + (b - a) * t;
        private static float LerpF(float a, float b, float t) => a + (b - a) * t;

        private static float LerpAngleDeg(int fromDeg, int toDeg, float t)
        {
            int diff = ((toDeg - fromDeg + 540) % 360) - 180;
            return fromDeg + diff * t;
        }

        private static float Clamp(float v, float min, float max) => v < min ? min : (v > max ? max : v);

        #endregion
    }
}
