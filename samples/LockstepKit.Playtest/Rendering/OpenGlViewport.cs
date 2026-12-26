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
    public sealed partial class OpenGlViewport : Control
    {
        private const int CS_OWNDC = 0x0020;

        private IntPtr _hdc;
        private IntPtr _hglrc;
        private bool _glReady;

        private int _cachedTerrainRev = -1;
        private TerrainMap _lastTerrain;
        private uint _terrainMeshList;
        private uint _terrainGridList;
        private uint _waterMeshList;

        private struct DioramaProp
        {
            public float X, Y, Z, Scale, Shade, YawDeg;
            public int Xmm, Ymm;
            public byte Kind; // 0=Tree, 1=Rock, 2=GrassTuft, 3=Pebble
        }
        private readonly List<DioramaProp> _dioramaProps = new List<DioramaProp>(1800);

        private readonly PolygonParticleSystem.PendingShockwave[] _waveScratch = new PolygonParticleSystem.PendingShockwave[6];

        // 전투 타격감(Juice): 핵폭발·포격 카메라 쉐이크 & 순간 섬광 (렌더 전용, 시뮬레이션 무영향!)
        private float _shakeAmp;
        private float _shakePhase;
        private float _flashAlpha;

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
        private GlMat4 _invView;
        private GlMat4 _viewProj;
        private GlMat4 _invViewProj;
        private float _camEyeX, _camEyeY, _camEyeZ;
        private bool _matricesValid;
        private bool _invViewValid;
        private float _animTime;

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public Color BorderAccent { get; set; } = Color.FromArgb(71, 85, 105);

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public bool ShowFlowFieldDebug { get; set; }

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public bool MiniatureShaderEnabled { get; set; } = true;

        public bool IsMiniatureShaderSupported => _miniShader.IsSupported;
        public string MiniatureShaderStatus => _miniShader.StatusSummary;

        private string _pendingCapturePath;
        private string _pendingCaptureBanner;
        private readonly GlHudRenderer _hudRenderer = new GlHudRenderer();
        private readonly PolygonParticleSystem _particles = new PolygonParticleSystem();
        private readonly UnitDeathAnimator _deathAnim = new UnitDeathAnimator();

        // ── 클라이언트 전용 피격 반응(움찔 · 백색/시안 플래시 · 쉴드 충격파) 추적기 (결정론 무관) ──
        private struct UnitHitState
        {
            public int LastHp;
            public int LastShield;
            public float HitTimer;    // 1.0 → 0.0 (약 0.18초)
            public float Intensity;   // 0.35..1.0
            public bool ShieldHit;
            public int LastSeenFrame;
        }
        private readonly Dictionary<int, UnitHitState> _unitHits = new Dictionary<int, UnitHitState>(256);
        private readonly List<int> _staleHitIds = new List<int>(32);
        private int _renderFrameCounter;

        private void UpdateUnitHitStates(PlaytestRtsSystem rts, float dt)
        {
            _renderFrameCounter++;
            if (rts == null) { _unitHits.Clear(); return; }
            for (int i = 0; i < rts.Units.Count; i++)
            {
                var u = rts.Units[i];
                if (u.Hp <= 0) continue;
                if (_unitHits.TryGetValue(u.Id, out var st))
                {
                    if (st.HitTimer > 0f) st.HitTimer = Math.Max(0f, st.HitTimer - dt * 5.4f);
                    int shLoss = Math.Max(0, st.LastShield - u.Shield);
                    int hpLoss = Math.Max(0, st.LastHp - u.Hp);
                    if (shLoss > 0 || hpLoss > 0)
                    {
                        float frac = (shLoss + hpLoss) / (float)Math.Max(20, u.MaxHp + u.MaxShield);
                        st.HitTimer = 1.0f;
                        st.Intensity = Clamp(0.42f + frac * 3.8f, 0.42f, 1.0f);
                        st.ShieldHit = shLoss > 0 && hpLoss == 0;
                    }
                    st.LastHp = u.Hp;
                    st.LastShield = u.Shield;
                    st.LastSeenFrame = _renderFrameCounter;
                    _unitHits[u.Id] = st;
                }
                else
                {
                    _unitHits[u.Id] = new UnitHitState { LastHp = u.Hp, LastShield = u.Shield, LastSeenFrame = _renderFrameCounter };
                }
            }
            if ((_renderFrameCounter & 31) == 0 && _unitHits.Count > rts.Units.Count + 24)
            {
                _staleHitIds.Clear();
                foreach (var kv in _unitHits)
                    if (kv.Value.LastSeenFrame < _renderFrameCounter - 10) _staleHitIds.Add(kv.Key);
                for (int i = 0; i < _staleHitIds.Count; i++) _unitHits.Remove(_staleHitIds[i]);
            }
        }
        private readonly MiniatureShaderPipeline _miniShader = new MiniatureShaderPipeline();

        public void ClearParticles() => _particles.Clear();

        public bool HitTestHud(Point screenPt, out HudHitRegion hit) => _hudRenderer.HitTest(screenPt, out hit);
        public bool MinimapScreenToWorldMm(Point screenPt, out int wxMm, out int wyMm) => _hudRenderer.MinimapScreenToWorldMm(screenPt, out wxMm, out wyMm);
        public bool TryPickRadialVertex(Point screenPt, out int slotIndex, out int value0To100) => _hudRenderer.TryPickRadialVertex(screenPt, out slotIndex, out value0To100);
        public bool TryComputeRadialDragValue(Point screenPt, int slotIndex, out int value0To100) => _hudRenderer.TryComputeRadialDragValue(screenPt, slotIndex, out value0To100);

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

            _miniShader.Initialize();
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
                    if (_waterMeshList != 0) { GlNative.glDeleteLists(_waterMeshList, 1); _waterMeshList = 0; }
                    _miniShader.ReleaseGlResources();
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
            _camEyeX = eyeX; _camEyeY = eyeY; _camEyeZ = eyeZ;

            _proj = GlMat4.Perspective(44f, (float)w / h, 1.0f, 920f);
            _view = GlMat4.LookAt(eyeX, eyeY, eyeZ, CamX, 0f, CamZ, 0f, 1f, 0f);
            _invViewValid = _view.TryInvert(out _invView);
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

        /// <summary>3D 화면 투영 기준 마우스 커서 아래 최인접 유닛/건물 ID를 반환합니다 (공중 유닛 포함 · 워포그 미공개 적 제외).</summary>
        public int PickHoveredUnitId(PlaytestRtsSystem rts, float alpha, Point screenPt, bool fogActive = false, int viewerId = 1)
        {
            if (rts == null || !_matricesValid) return -1;
            var terrain = rts.Terrain;
            int bestId = -1;
            float bestScore = float.MaxValue;

            for (int i = 0; i < rts.Units.Count; i++)
            {
                var u = rts.Units[i];
                if (u.Hp <= 0) continue;
                if (fogActive && (!rts.FogOfWar.IsUnitVisibleTo(viewerId, u) || !rts.IsUnitDetectedBy(u, viewerId))) continue;
                float x = Lerp(u.PrevXmm, u.Xmm, alpha) / 1000f;
                float z = Lerp(u.PrevYmm, u.Ymm, alpha) / 1000f;
                float gy = terrain != null ? terrain.GetVisualHeightM(x, z) : 0f;
                bool isBldg = PlaytestRtsSystem.IsBuilding(u.Kind);
                float cy = gy + (u.IsFlying ? 4.7f : (isBldg ? 1.5f : 0.9f));

                if (!WorldToScreen(x, cy, z, out var sp)) continue;
                float dx = sp.X - screenPt.X;
                float dy = sp.Y - screenPt.Y;
                float d2 = dx * dx + dy * dy;

                float hitPx = isBldg ? 34f : (u.IsFlying ? 28f : 22f);
                // 줌 아웃 시 히트 반경 적절히 보정
                float zoomScale = Clamp(95f / Math.Max(30f, CamDist), 0.55f, 1.45f);
                float effR = Math.Max(14f, hitPx * zoomScale);
                if (d2 > effR * effR) continue;

                // 소형 유닛이 건물/대형 유닛과 겹칠 때 살짝 우선권 부여
                float score = d2 + (isBldg ? 36f : 0f);
                if (score < bestScore)
                {
                    bestScore = score;
                    bestId = u.Id;
                }
            }
            return bestId;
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
            if (_shakeAmp > 0.002f)
            {
                _shakePhase += dt * 52f;
                _shakeAmp *= (float)Math.Exp(-dt * 8.2f);
                if (_shakeAmp < 0.004f) _shakeAmp = 0f;
            }
            if (_flashAlpha > 0.002f)
            {
                _flashAlpha -= dt * 2.1f;
                if (_flashAlpha < 0f) _flashAlpha = 0f;
            }
            UpdateCameraMatrices();

            int w = ClientSize.Width;
            int h = ClientSize.Height;
            _lastTerrain = rts?.Terrain;
            bool fogActive = hudState != null && hudState.FogOfWarEnabled;
            int viewerId = hudState != null ? hudState.ControlledPlayerId : 1;
            int hoveredId = hudState != null ? hudState.HoveredUnitId : -1;

            bool useMiniShader = MiniatureShaderEnabled && _miniShader.IsSupported && _invViewValid;

            // ── 0) 미니어쳐 2048x2048 실시간 태양광 섀도우 맵 패스 ──
            if (useMiniShader && _miniShader.BeginShadowPass(CamX, CamZ, CamDist))
            {
                if (_lastTerrain != null)
                {
                    if (_cachedTerrainRev != _lastTerrain.Revision || _terrainMeshList == 0)
                        RebuildTerrainCache(_lastTerrain);
                    GlNative.glCallList(_terrainMeshList);
                }
                DrawDioramaProps(rts, fogActive, viewerId, onlyVisible: false, onlyExplored: false);
                if (rts != null)
                {
                    DrawResourceNodes3D(rts, fogActive, viewerId, shaderActive: false, shadowPass: true);
                    for (int i = 0; i < rts.Units.Count; i++)
                    {
                        var u = rts.Units[i];
                        if (u.Hp <= 0) continue;
                        if (fogActive && u.OwnerId != viewerId && (!rts.FogOfWar.IsVisibleAtMm(viewerId, u.Xmm, u.Ymm) || !rts.IsUnitDetectedBy(u, viewerId))) continue;
                        DrawUnit3D(rts, u, rts.Terrain, alpha, false, false, shaderActive: false, shadowPass: true);
                    }
                    if (hudState != null && (hudState.Screen == AppScreen.Title || hudState.Screen == AppScreen.MultiMenu || hudState.Screen == AppScreen.MatchLobby || hudState.Screen == AppScreen.CampaignSelect))
                        DrawTitleBlockMonument3D(rts.Terrain, hudState.TitleAnimTime, shadowPass: true);
                }
                _miniShader.EndShadowPass();
            }

            // ── 0.5) 틸트시프트 후처리용 오프스크린 씬 FBO 바인딩 ──
            bool capturingPost = useMiniShader && _miniShader.BeginSceneCapture(w, h);
            if (!capturingPost)
                GlNative.glViewport(0, 0, w, h);

            GlNative.glClearColor(0.055f, 0.075f, 0.115f, 1f);
            GlNative.glClear(GlNative.GL_COLOR_BUFFER_BIT | GlNative.GL_DEPTH_BUFFER_BIT);

            // ── 3D 투영/뷰 행렬 설정 (+ 타격감 카메라 쉐이크 오프셋) ──
            GlNative.glMatrixMode(GlNative.GL_PROJECTION);
            GlNative.glLoadMatrixf(_proj.M);
            GlNative.glMatrixMode(GlNative.GL_MODELVIEW);
            GlNative.glLoadMatrixf(_view.M);
            if (_shakeAmp > 0.004f)
            {
                float sx = (float)Math.Sin(_shakePhase) * _shakeAmp;
                float sy = (float)Math.Cos(_shakePhase * 1.37f) * _shakeAmp * 0.65f;
                float sz = (float)Math.Sin(_shakePhase * 0.83f + 1.1f) * _shakeAmp;
                GlNative.glTranslatef(sx, sy, sz);
            }

            // 태양광 방향 (월드 좌표계 고정)
            GlNative.glEnable(GlNative.GL_LIGHTING);
            GlNative.glEnable(GlNative.GL_LIGHT0);
            GlNative.glLightfv(GlNative.GL_LIGHT0, GlNative.GL_POSITION, new[] { 18f, 38f, 22f, 0f });

            if (useMiniShader)
                _miniShader.BeginWorldShader(_invView, _camEyeX, _camEyeY, _camEyeZ, _animTime, rimBoost: 0.16f);

            // 1) 전장 입체 지형 (해저 · 수면 · 평지 · 고지대 절벽 · 계단 경사로 · 3D 산악 바위)
            DrawTerrain(_lastTerrain, useMiniShader);

            if (rts != null)
            {
                if (useMiniShader)
                {
                    _miniShader.ResumeWorldShader();
                    _miniShader.SetRimBoost(0.95f); // 수정/유닛/건물: 선명한 미니어쳐 피규어 림라이트!
                }

                // 1.5) 광물 자원 노드 (워포그 미탐험 자원은 비공개!)
                DrawResourceNodes3D(rts, fogActive, viewerId, useMiniShader, shadowPass: false);

                // 2-A) 탐험 완료(Shroud) 상태의 소품 & 정찰된 적 건물만 먼저 렌더 → 안개 장막 아래 어둡게 표시!
                if (fogActive)
                {
                    DrawDioramaProps(rts, fogActive: true, viewerId, onlyVisible: false, onlyExplored: true);
                    for (int i = 0; i < rts.Units.Count; i++)
                    {
                        var u = rts.Units[i];
                        if (u.OwnerId == viewerId || !PlaytestRtsSystem.IsBuilding(u.Kind)) continue;
                        if (rts.FogOfWar.GetStateAtMm(viewerId, u.Xmm, u.Ymm) == FogState.Explored)
                            DrawUnit3D(rts, u, rts.Terrain, alpha, false, u.Id == hoveredId, useMiniShader, shadowPass: false);
                    }

                    // 2-B) 3D 부드러운 전장의 안개 장막 (이중선형 버텍스 알파 · 텍스처 0바이트!)
                    if (useMiniShader) _miniShader.PauseWorldShader();
                    GlNative.glDisable(GlNative.GL_LIGHTING);
                    DrawFogOfWar3D(rts, viewerId);
                    GlNative.glEnable(GlNative.GL_LIGHTING);
                    if (useMiniShader) _miniShader.ResumeWorldShader();
                }

                // 2-C) 현재 시야(Visible) 내 미니어쳐 소품 + 아군 전체 + 시야 내 적 유닛·건물 (미탐험 소품 완전 숨김!)
                UpdateUnitHitStates(rts, dt);
                DrawDioramaProps(rts, fogActive, viewerId, onlyVisible: fogActive, onlyExplored: false);
                for (int i = 0; i < rts.Units.Count; i++)
                {
                    var u = rts.Units[i];
                    if (fogActive && u.OwnerId != viewerId && (!rts.FogOfWar.IsVisibleAtMm(viewerId, u.Xmm, u.Ymm) || !rts.IsUnitDetectedBy(u, viewerId))) continue;
                    DrawUnit3D(rts, u, rts.Terrain, alpha, selectedIds != null && selectedIds.Contains(u.Id), u.Id == hoveredId, useMiniShader, shadowPass: false);
                }

                // 2-C.5) 타이틀 화면 3D 블럭 조립 모뉴먼트 ("1MEGA SHOCK .VOL 1 : RTS")
                if (hudState != null && (hudState.Screen == AppScreen.Title || hudState.Screen == AppScreen.MultiMenu || hudState.Screen == AppScreen.MatchLobby || hudState.Screen == AppScreen.CampaignSelect))
                    DrawTitleBlockMonument3D(rts.Terrain, hudState.TitleAnimTime, shadowPass: false);

                // 2-D) 유닛별 3D 사망 연출 (생체: 분해 없이 통째로 쓰러짐/워프아웃/융해 · 기계: 3D 부품 분해 낙하!)
                _deathAnim.Update(rts, dt, hudState != null ? hudState.CurrentTick : 0, CamX, CamZ, CamDist, fogActive, viewerId);
                DrawBioCorpses3D(rts, useMiniShader);
                _deathAnim.RenderMechParts(DrawBox, DrawOctahedron, a => _primitiveAlpha = a);

                // 3) 비조명 3D 전술 오버레이 (시야 내 투사체 · 마법장판 · 플로우필드 · 건설 고스트 · 경로선 · 빔 · 폴리곤 파티클 · 클릭 펄스)
                if (useMiniShader) _miniShader.EndWorldShader();
                GlNative.glDisable(GlNative.GL_LIGHTING);
                DrawProjectiles3D(rts, alpha, fogActive, viewerId);
                DrawSpellZones3D(rts, fogActive, viewerId);
                if (ShowFlowFieldDebug)
                    DrawFlowFieldDebug3D(rts, selectedIds);
                if (buildGhost.HasValue)
                    DrawBuildGhost3D(buildGhost.Value, rts.Terrain);
                if (hudState != null)
                    DrawPlannedBuildBlueprints3D(rts, hudState.ControlledPlayerId);
                DrawOrderLines3D(rts, alpha, selectedIds);
                DrawWorkEffects3D(rts, fogActive, viewerId);
                DrawAttackBeams3D(rts, alpha, hudState != null ? hudState.CurrentTick : 0, fogActive, viewerId);
                _particles.UpdateAndRender(rts, dt, hudState != null ? hudState.CurrentTick : 0, CamX, CamZ, CamDist, _viewProj, _matricesValid, fogActive, viewerId);
                _miniShader.UpdateShockwaves(dt);
                int waveN = _particles.ConsumeShockwaves(_waveScratch);
                for (int wi = 0; wi < waveN; wi++)
                {
                    ref var wv = ref _waveScratch[wi];
                    _miniShader.AddShockwave(wv.Wx, wv.Wy, wv.Wz, wv.MaxUvRadius, wv.Strength, wv.Duration);
                }
                if (_particles.ConsumeJuice(out float addShake, out float addFlash))
                {
                    if (addShake > _shakeAmp) _shakeAmp = Math.Min(1.45f, addShake);
                    if (addFlash > _flashAlpha) _flashAlpha = Math.Min(0.60f, addFlash);
                }
                DrawClickPulses3D(pulses, rts.Terrain);
            }
            else
            {
                if (useMiniShader) _miniShader.EndWorldShader();
                GlNative.glDisable(GlNative.GL_LIGHTING);
            }

            // ── 3.5) 틸트시프트 미니어쳐 후처리 출력 (타이틀 화면은 블럭 타이틀 가독성을 위해 보케를 부드럽게 완화!) ──
            if (capturingPost)
            {
                bool isTitleFront = hudState != null && (hudState.Screen == AppScreen.Title || hudState.Screen == AppScreen.MultiMenu || hudState.Screen == AppScreen.MatchLobby || hudState.Screen == AppScreen.CampaignSelect);
                _miniShader.EndSceneCaptureAndPresentTiltShift(w, h, CamDist, _animTime, _viewProj, _matricesValid, blurScale: isTitleFront ? 0.24f : 1f);
            }

            // 4) 2D 오소그래픽 HUD 오버레이 (핵폭발 순간 섬광 + 선명한 HP 바 + 드래그 선택 박스 + OpenGL v4.0 플로팅 HUD)
            BeginOrtho2D(w, h);
            if (_flashAlpha > 0.005f)
            {
                GlNative.glColor4f(1.0f, 0.94f, 0.78f, _flashAlpha * 0.62f);
                DrawRect2D(0, 0, w, h);
            }
            if (rts != null)
            {
                DrawHealthBars2D(rts, alpha, selectedIds, fogActive, viewerId);
            }
            if (isDragging)
                DrawDragBox2D(dragRect);
            if (hudState != null)
                _hudRenderer.Render(w, h, rts, selectedIds, hudState, CamX, CamZ, CamDist);
            EndOrtho2D();

            // 4.5) 제로 이미지 3D HUD 아이콘 (레이어0: 패널 위 3D 모델 → 2D 오버레이/툴팁 → 레이어1: 툴팁 3D 초상화)
            if (hudState != null)
            {
                DrawHud3DIcons(rts, w, h, layer: 0);
                BeginOrtho2D(w, h);
                _hudRenderer.RenderOverlay(w, h, rts, hudState);
                EndOrtho2D();
                DrawHud3DIcons(rts, w, h, layer: 1);
            }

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
                    bool isJpg = path.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase);
                    bmp.Save(path, isJpg ? System.Drawing.Imaging.ImageFormat.Jpeg : System.Drawing.Imaging.ImageFormat.Png);
                }
            }
            catch { }
        }

        private void RebuildTerrainCache(TerrainMap terrain)
        {
            _cachedTerrainRev = terrain.Revision;

            if (_terrainMeshList != 0) { GlNative.glDeleteLists(_terrainMeshList, 1); _terrainMeshList = 0; }
            if (_terrainGridList != 0) { GlNative.glDeleteLists(_terrainGridList, 1); _terrainGridList = 0; }
            if (_waterMeshList != 0) { GlNative.glDeleteLists(_waterMeshList, 1); _waterMeshList = 0; }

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

                    bool blendRamp = (tile == TileTerrain.Ramp || tile == TileTerrain.Ground) && IsAdjacentToRamp(terrain, x, z);
                    if (blendRamp)
                    {
                        GetBlendedRampVertexColor(terrain, x, z, out float r00, out float g00, out float b00);
                        GetBlendedRampVertexColor(terrain, x + 1, z, out float r10, out float g10, out float b10);
                        GetBlendedRampVertexColor(terrain, x, z + 1, out float r01, out float g01, out float b01);
                        GetBlendedRampVertexColor(terrain, x + 1, z + 1, out float r11, out float g11, out float b11);
                        float rC = (r00 + r10 + r01 + r11) * 0.25f * 0.45f + r * 0.55f;
                        float gC = (g00 + g10 + g01 + g11) * 0.25f * 0.45f + g * 0.55f;
                        float bC = (b00 + b10 + b01 + b11) * 0.25f * 0.45f + b * 0.55f;

                        EmitTileTriBlended(x, h00, z, r00, g00, b00, cx, hC, cz, rC, gC, bC, x + 1, h10, z, r10, g10, b10, tile, checker);
                        EmitTileTriBlended(x + 1, h10, z, r10, g10, b10, cx, hC, cz, rC, gC, bC, x + 1, h11, z + 1, r11, g11, b11, tile, checker);
                        EmitTileTriBlended(x + 1, h11, z + 1, r11, g11, b11, cx, hC, cz, rC, gC, bC, x, h01, z + 1, r01, g01, b01, tile, checker);
                        EmitTileTriBlended(x, h01, z + 1, r01, g01, b01, cx, hC, cz, rC, gC, bC, x, h00, z, r00, g00, b00, tile, checker);
                    }
                    else
                    {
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

            // 2.5) 디오라마 스케일 소품 캐시 구축 (워포그 미탐험 구역 숨김 + 탐험/시야 구역 2048 그림자 자동 투사!)
            BuildDioramaPropCache(terrain);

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

            // 4) 연속 수심 보간 고해상도 수면 메시 (직각 1m 계단 완전 제거 · 해저 정점 깊이에 맞춰 부드럽게 클리핑!)
            _waterMeshList = GlNative.glGenLists(1);
            GlNative.glNewList(_waterMeshList, GlNative.GL_COMPILE);
            GlNative.glNormal3f(0f, 1f, 0f);
            GlNative.glBegin(GlNative.GL_QUADS);
            float wy = TerrainMap.WaterSurfaceY;
            for (int z = 0; z < TerrainMap.Height; z++)
            {
                for (int x = 0; x < TerrainMap.Width; x++)
                {
                    float h00 = terrain.GetVertexHeightM(x, z);
                    float h10 = terrain.GetVertexHeightM(x + 1, z);
                    float h11 = terrain.GetVertexHeightM(x + 1, z + 1);
                    float h01 = terrain.GetVertexHeightM(x, z + 1);
                    if (h00 >= wy + 0.08f && h10 >= wy + 0.08f && h11 >= wy + 0.08f && h01 >= wy + 0.08f)
                        continue;

                    EmitWaterVertex(x, wy, z, wy - h00);
                    EmitWaterVertex(x + 1, wy, z, wy - h10);
                    EmitWaterVertex(x + 1, wy, z + 1, wy - h11);
                    EmitWaterVertex(x, wy, z + 1, wy - h01);
                }
            }
            GlNative.glEnd();
            GlNative.glEndList();
        }

        private static void EmitWaterVertex(float x, float wy, float z, float depth)
        {
            // 차분하고 절제된 스타일라이즈드 수면 (게임 컨셉에 어울리는 은은한 물 느낌)
            float t = Clamp(depth / 1.25f, 0f, 1f);
            float r = LerpF(0.16f, 0.07f, t);
            float g = LerpF(0.32f, 0.17f, t);
            float b = LerpF(0.41f, 0.27f, t);
            float a = LerpF(0.34f, 0.80f, (float)Math.Sqrt(t));
            GlNative.glColor4f(r, g, b, a);
            GlNative.glVertex3f(x, wy, z);
        }

        private void BuildDioramaPropCache(TerrainMap terrain)
        {
            _dioramaProps.Clear();
            for (int z = 2; z < TerrainMap.Height - 2; z++)
            {
                for (int x = 2; x < TerrainMap.Width - 2; x++)
                {
                    var tile = terrain.GetTile(x, z);
                    if (tile != TileTerrain.Ground && tile != TileTerrain.Obstacle) continue;

                    uint h = unchecked((uint)(x * 374761393 + z * 668265263));
                    h = (h ^ (h >> 13)) * 1274126177u;
                    h ^= h >> 16;

                    byte propKind = 255;

                    if (tile == TileTerrain.Obstacle)
                    {
                        if ((h & 31u) == 0u) propKind = 0; // Tree
                        else if ((h & 31u) == 1u) propKind = 1; // Rock
                    }
                    else
                    {
                        int myH = terrain.GetHeight(x, z);
                        bool nearEdge = false;
                        bool nearRamp = false;
                        for (int dz = -1; dz <= 1; dz++)
                        {
                            for (int dx = -1; dx <= 1; dx++)
                            {
                                if (dx == 0 && dz == 0) continue;
                                var nt = terrain.GetTile(x + dx, z + dz);
                                if (nt == TileTerrain.Ramp) { nearRamp = true; break; }
                                if (nt == TileTerrain.ShallowWater || nt == TileTerrain.DeepWater || terrain.GetHeight(x + dx, z + dz) < myH)
                                    nearEdge = true;
                            }
                            if (nearRamp) break;
                        }
                        if (!nearRamp && nearEdge)
                        {
                            if ((h % 19u) == 0u) propKind = 0; // Tree
                            else if ((h % 19u) == 1u) propKind = 1; // Rock
                        }
                        else if (!nearRamp && !nearEdge)
                        {
                            // 이동 가능 평지/고지대에 작은 풀포기 & 조약돌 데코레이션 배치
                            if ((h % 19u) == 0u) propKind = 2;      // GrassTuft
                            else if ((h % 59u) == 0u) propKind = 3; // Pebble
                        }
                    }

                    if (propKind == 255) continue;

                    float ox = ((h >> 8) & 15u) / 15f * 0.56f - 0.28f;
                    float oz = ((h >> 12) & 15u) / 15f * 0.56f - 0.28f;
                    float wx = x + 0.5f + ox;
                    float wz = z + 0.5f + oz;
                    float wy = terrain.GetVisualHeightM(wx, wz);
                    if (wy < -0.05f) continue;

                    _dioramaProps.Add(new DioramaProp
                    {
                        X = wx, Y = wy, Z = wz,
                        Xmm = (int)(wx * 1000f), Ymm = (int)(wz * 1000f),
                        Scale = (propKind >= 2 ? 0.78f : 0.72f) + ((h >> 16) & 15u) / 15f * 0.48f,
                        Shade = ((h >> 20) & 7u) * 0.022f,
                        YawDeg = ((h >> 23) & 15u) * 22.5f,
                        Kind = propKind,
                    });
                }
            }
        }

        private void DrawDioramaProps(PlaytestRtsSystem rts, bool fogActive, int viewerId, bool onlyVisible, bool onlyExplored)
        {
            float maxDist2 = (CamDist * 1.9f + 26f);
            maxDist2 *= maxDist2;
            for (int i = 0; i < _dioramaProps.Count; i++)
            {
                var p = _dioramaProps[i];
                float dcx = p.X - CamX, dcz = p.Z - CamZ;
                if (dcx * dcx + dcz * dcz > maxDist2) continue;

                if (fogActive && rts != null)
                {
                    var fs = rts.FogOfWar.GetStateAtMm(viewerId, p.Xmm, p.Ymm);
                    if (fs == FogState.Unexplored) continue;
                    if (onlyVisible && fs != FogState.Visible) continue;
                    if (onlyExplored && fs != FogState.Explored) continue;
                }
                float sc = p.Scale;
                if (p.Kind == 0) // Tree
                {
                    DrawBox(p.X, p.Y + 0.28f * sc, p.Z, 0.20f * sc, 0.56f * sc, 0.20f * sc, 0.36f, 0.24f, 0.15f);
                    DrawPyramid(p.X, p.Y + 0.45f * sc, p.Z, 1.05f * sc, 1.15f * sc, 0.16f + p.Shade, 0.44f + p.Shade, 0.24f);
                    DrawPyramid(p.X, p.Y + 1.12f * sc, p.Z, 0.76f * sc, 0.98f * sc, 0.22f + p.Shade, 0.54f + p.Shade, 0.28f);
                }
                else if (p.Kind == 1) // Rock
                {
                    DrawPyramid(p.X, p.Y - 0.04f, p.Z, 0.78f * sc, 0.52f * sc, 0.44f, 0.45f, 0.46f);
                    DrawPyramid(p.X + 0.28f * sc, p.Y - 0.04f, p.Z - 0.18f * sc, 0.48f * sc, 0.36f * sc, 0.34f, 0.44f, 0.34f);
                }
                else if (p.Kind == 2) // 작은 풀포기 (GrassTuft: 3가닥 미니어처 풀잎 — 연두 초원 위에서 또렷한 딥그린 대비)
                {
                    float gr = 0.18f + p.Shade * 0.7f;
                    float gg = 0.41f + p.Shade * 0.9f;
                    float gb = 0.15f + p.Shade * 0.3f;
                    DrawPyramid(p.X, p.Y - 0.03f, p.Z, 0.25f * sc, 0.40f * sc, gr, gg, gb);
                    DrawPyramid(p.X + 0.16f * sc, p.Y - 0.03f, p.Z + 0.11f * sc, 0.21f * sc, 0.31f * sc, gr * 0.92f, gg * 1.06f, gb * 0.90f);
                    DrawPyramid(p.X - 0.15f * sc, p.Y - 0.03f, p.Z + 0.09f * sc, 0.19f * sc, 0.27f * sc, gr * 0.86f, gg * 0.95f, gb * 0.88f);
                }
                else // 작은 조약돌 (Pebble)
                {
                    DrawPyramid(p.X, p.Y - 0.03f, p.Z, 0.30f * sc, 0.18f * sc, 0.42f + p.Shade * 0.5f, 0.44f + p.Shade * 0.5f, 0.44f + p.Shade * 0.5f);
                    DrawPyramid(p.X + 0.20f * sc, p.Y - 0.03f, p.Z - 0.12f * sc, 0.20f * sc, 0.12f * sc, 0.36f, 0.39f, 0.40f);
                }
            }
        }

        private static void GetTileBaseColor(TileTerrain tile, int heightLv, int x, int z, out float r, out float g, out float b, out float checker)
        {
            // 이동 가능 지역(평지·고지대·경사로)은 단일 스타일라이즈드 톤으로 통일해 유닛/이펙트 가독성 극대화!
            checker = ((x + z) & 1) == 0 ? 0.0035f : -0.0035f;
            switch (tile)
            {
                case TileTerrain.Ramp:
                    // 경사로도 별도 색 없이 이동 가능 연두색 초원과 통일 (시안 청사진/미네랄 대비 최적화)
                    r = 0.376f + checker; g = 0.576f + checker; b = 0.252f + checker;
                    break;
                case TileTerrain.Obstacle:
                    // 조각된 산악 슬레이트 바위
                    r = 0.44f + checker; g = 0.46f + checker; b = 0.49f + checker;
                    break;
                case TileTerrain.ShallowWater:
                    // 차분한 얕은 물 해저
                    r = 0.14f + checker; g = 0.24f + checker; b = 0.30f + checker;
                    break;
                case TileTerrain.DeepWater:
                    // 차분한 깊은 물 해저
                    r = 0.06f + checker; g = 0.13f + checker; b = 0.22f + checker;
                    break;
                default:
                    if (heightLv >= 2)
                    {
                        // Level 2 고지대: 정돈된 연두색 초원
                        r = 0.388f + checker; g = 0.592f + checker; b = 0.260f + checker;
                    }
                    else
                    {
                        // Level 1 평지: 차분하게 정돈된 연두색 초원 단일 톤
                        r = 0.365f + checker; g = 0.560f + checker; b = 0.245f + checker;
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
            if (tile == TileTerrain.Ground && ny < 0.84f)
            {
                // 경사도에 따라 초원 → 이끼 암벽 색을 부드럽게 블렌딩해 경계 깨짐/사선 결 완화
                float rockMix = Clamp((0.84f - ny) / 0.28f, 0f, 1f);
                tr = LerpF(r, 0.35f + checker, rockMix);
                tg = LerpF(g, 0.38f + checker, rockMix);
                tb = LerpF(b, 0.32f + checker * 0.8f, rockMix);
            }
            else if (tile == TileTerrain.Obstacle && ny > 0.82f)
            {
                // 산악 봉우리 상단면은 밝은 화강암 능선 강조
                tr = 0.58f + checker;
                tg = 0.62f + checker;
                tb = 0.68f + checker;
            }

            GlNative.glNormal3f(nx, ny, nz);
            if (tile == TileTerrain.ShallowWater || tile == TileTerrain.DeepWater)
            {
                // 해저면도 정점 수심에 맞춰 연속 그라데이션 → 투명 수면 아래 타일 각짐 0%!
                EmitSeabedVertex(x0, y0, z0);
                EmitSeabedVertex(x1, y1, z1);
                EmitSeabedVertex(x2, y2, z2);
            }
            else
            {
                GlNative.glColor3f(tr, tg, tb);
                GlNative.glVertex3f(x0, y0, z0);
                GlNative.glVertex3f(x1, y1, z1);
                GlNative.glVertex3f(x2, y2, z2);
            }
        }

        private static bool IsAdjacentToRamp(TerrainMap terrain, int x, int z)
        {
            if (terrain.GetTile(x, z) == TileTerrain.Ramp) return true;
            for (int dz = -1; dz <= 1; dz++)
                for (int dx = -1; dx <= 1; dx++)
                    if (terrain.GetTile(x + dx, z + dz) == TileTerrain.Ramp)
                        return true;
            return false;
        }

        private static void GetBlendedRampVertexColor(TerrainMap terrain, int vx, int vz, out float outR, out float outG, out float outB)
        {
            float sr = 0f, sg = 0f, sb = 0f;
            int cnt = 0;
            for (int dz = -1; dz <= 0; dz++)
            {
                for (int dx = -1; dx <= 0; dx++)
                {
                    int tx = vx + dx, tz = vz + dz;
                    if (tx < 0 || tx >= TerrainMap.Width || tz < 0 || tz >= TerrainMap.Height) continue;
                    var t = terrain.GetTile(tx, tz);
                    if (t != TileTerrain.Ground && t != TileTerrain.Ramp) continue;
                    GetTileBaseColor(t, terrain.GetHeight(tx, tz), tx, tz, out float tr, out float tg, out float tb, out _);
                    sr += tr; sg += tg; sb += tb;
                    cnt++;
                }
            }
            if (cnt <= 0) { outR = 0.24f; outG = 0.36f; outB = 0.26f; return; }
            outR = sr / cnt; outG = sg / cnt; outB = sb / cnt;
        }

        private static void EmitTileTriBlended(
            float x0, float y0, float z0, float r0, float g0, float b0,
            float x1, float y1, float z1, float r1, float g1, float b1,
            float x2, float y2, float z2, float r2, float g2, float b2,
            TileTerrain tile, float checker)
        {
            float ux = x1 - x0, uy = y1 - y0, uz = z1 - z0;
            float vx = x2 - x0, vy = y2 - y0, vz = z2 - z0;
            float nx = uy * vz - uz * vy;
            float ny = uz * vx - ux * vz;
            float nz = ux * vy - uy * vx;
            float inv = 1f / Math.Max(1e-6f, (float)Math.Sqrt(nx * nx + ny * ny + nz * nz));
            nx *= inv; ny *= inv; nz *= inv;

            GlNative.glNormal3f(nx, ny, nz);
            if (tile == TileTerrain.Ground && ny < 0.84f)
            {
                float rockMix = Clamp((0.84f - ny) / 0.28f, 0f, 1f);
                float cr0 = LerpF(r0, 0.35f + checker, rockMix), cg0 = LerpF(g0, 0.38f + checker, rockMix), cb0 = LerpF(b0, 0.32f + checker * 0.8f, rockMix);
                float cr1 = LerpF(r1, 0.35f + checker, rockMix), cg1 = LerpF(g1, 0.38f + checker, rockMix), cb1 = LerpF(b1, 0.32f + checker * 0.8f, rockMix);
                float cr2 = LerpF(r2, 0.35f + checker, rockMix), cg2 = LerpF(g2, 0.38f + checker, rockMix), cb2 = LerpF(b2, 0.32f + checker * 0.8f, rockMix);
                GlNative.glColor3f(cr0, cg0, cb0); GlNative.glVertex3f(x0, y0, z0);
                GlNative.glColor3f(cr1, cg1, cb1); GlNative.glVertex3f(x1, y1, z1);
                GlNative.glColor3f(cr2, cg2, cb2); GlNative.glVertex3f(x2, y2, z2);
                return;
            }
            GlNative.glColor3f(r0, g0, b0); GlNative.glVertex3f(x0, y0, z0);
            GlNative.glColor3f(r1, g1, b1); GlNative.glVertex3f(x1, y1, z1);
            GlNative.glColor3f(r2, g2, b2); GlNative.glVertex3f(x2, y2, z2);
        }

        private static void EmitSeabedVertex(float x, float y, float z)
        {
            float d = Clamp((TerrainMap.WaterSurfaceY - y) / 1.28f, 0f, 1f);
            float r = LerpF(0.18f, 0.06f, d);
            float g = LerpF(0.27f, 0.13f, d);
            float b = LerpF(0.31f, 0.21f, d);
            GlNative.glColor3f(r, g, b);
            GlNative.glVertex3f(x, y, z);
        }

        private void DrawTerrain(TerrainMap terrain, bool shaderActive = false)
        {
            float mw = PlaytestRtsSystem.MapWidthMm / 1000f;
            float mh = PlaytestRtsSystem.MapHeightMm / 1000f;

            if (terrain != null)
            {
                if (_cachedTerrainRev != terrain.Revision || _terrainMeshList == 0)
                    RebuildTerrainCache(terrain);

                // 1) 부드러운 삼각형 분할 3D 지형 메시 (단일 Display List 호출 · 조명/미니어쳐 셰이더 ON)
                GlNative.glCallList(_terrainMeshList);

                // 2) 연속 수심 보간 고해상도 수면 (깊이 버퍼 곡선 클리핑 + GLSL 고해상도 물결/커스틱스/곡선 파도 거품!)
                GlNative.glDisable(GlNative.GL_LIGHTING);
                GlNative.glDepthMask(false);
                GlNative.glCallList(_waterMeshList);
                GlNative.glDepthMask(true);

                // 3) 클래식 렌더(F7 OFF)에서만 타일 경계 격자선 표시 (미니어쳐 모드에서는 유기적 모형 질감 유지!)
                if (shaderActive) _miniShader.PauseWorldShader();
                else GlNative.glCallList(_terrainGridList);
            }
            else
            {
                if (shaderActive) _miniShader.PauseWorldShader();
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

        /// <summary>해안선(물과 육지 경계)에 은은하게 넘실거리는 미니어쳐 하얀 파도 거품.</summary>
        private void DrawCoastalFoam(TerrainMap terrain)
        {
            float wy = TerrainMap.WaterSurfaceY + 0.04f;
            float wave = (float)Math.Sin(_animTime * 2.6f) * 0.08f;
            GlNative.glDepthMask(false);
            GlNative.glLineWidth(2.6f);
            GlNative.glBegin(GlNative.GL_LINES);
            for (int z = 1; z < TerrainMap.Height - 1; z++)
            {
                for (int x = 1; x < TerrainMap.Width - 1; x++)
                {
                    var t = terrain.GetTile(x, z);
                    if (t != TileTerrain.ShallowWater && t != TileTerrain.DeepWater) continue;
                    float a = 0.42f + 0.20f * (float)Math.Sin(_animTime * 3.1f + (x + z) * 0.45f);
                    GlNative.glColor4f(0.84f, 0.96f, 1.0f, a);
                    if (IsLandTile(terrain.GetTile(x + 1, z)))
                    {
                        float fx = x + 0.90f - wave;
                        GlNative.glVertex3f(fx, wy, z + 0.04f); GlNative.glVertex3f(fx, wy, z + 0.96f);
                    }
                    if (IsLandTile(terrain.GetTile(x - 1, z)))
                    {
                        float fx = x + 0.10f + wave;
                        GlNative.glVertex3f(fx, wy, z + 0.04f); GlNative.glVertex3f(fx, wy, z + 0.96f);
                    }
                    if (IsLandTile(terrain.GetTile(x, z + 1)))
                    {
                        float fz = z + 0.90f - wave;
                        GlNative.glVertex3f(x + 0.04f, wy, fz); GlNative.glVertex3f(x + 0.96f, wy, fz);
                    }
                    if (IsLandTile(terrain.GetTile(x, z - 1)))
                    {
                        float fz = z + 0.10f + wave;
                        GlNative.glVertex3f(x + 0.04f, wy, fz); GlNative.glVertex3f(x + 0.96f, wy, fz);
                    }
                }
            }
            GlNative.glEnd();
            GlNative.glDepthMask(true);
        }

        private static bool IsLandTile(TileTerrain t)
            => t == TileTerrain.Ground || t == TileTerrain.Ramp || t == TileTerrain.Obstacle;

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

        public static void GetPlayerRgb(int ownerId, out float r, out float g, out float b)
        {
            switch (ownerId)
            {
                case 1: r = 0.24f; g = 0.54f; b = 0.98f; break; // P1 파랑
                case 2: r = 0.95f; g = 0.25f; b = 0.25f; break; // P2 빨강
                case 3: r = 0.08f; g = 0.84f; b = 0.78f; break; // P3 청록
                case 4: r = 0.74f; g = 0.34f; b = 0.96f; break; // P4 보라
                case 5: r = 0.98f; g = 0.55f; b = 0.14f; break; // P5 주황
                case 6: r = 0.96f; g = 0.88f; b = 0.20f; break; // P6 노랑
                case 7: r = 0.88f; g = 0.92f; b = 0.98f; break; // P7 흰색
                default: r = 0.34f; g = 0.90f; b = 0.32f; break; // P8 연두
            }
        }

        /// <summary>
        /// 제로-텍스처 3D 전장의 안개 장막:
        /// 지형 메시와 완전히 동일한 1m 타일(4삼각형 중심 분할) 지오메트리 + glPolygonOffset 깊이 보정으로
        /// 급경사 절벽·산악 봉우리·수면 어디에서도 지형이 삐져나오지 않고 부드럽게 덮입니다.
        /// </summary>
        private void DrawFogOfWar3D(PlaytestRtsSystem rts, int viewerId)
        {
            var terrain = rts.Terrain;
            var fog = rts.FogOfWar;
            if (terrain == null || fog == null) return;

            int spanTiles = Math.Max(68, (int)(CamDist * 1.25f));
            int camTx = (int)CamX;
            int camTz = (int)CamZ;
            int minX = Math.Max(0, camTx - spanTiles);
            int maxX = Math.Min(TerrainMap.Width - 1, camTx + spanTiles);
            int minZ = Math.Max(0, camTz - spanTiles);
            int maxZ = Math.Min(TerrainMap.Height - 1, camTz + spanTiles);
            const float waterTopY = TerrainMap.WaterSurfaceY + 0.12f;

            GlNative.glDepthMask(false);
            GlNative.glEnable(GlNative.GL_POLYGON_OFFSET_FILL);
            GlNative.glPolygonOffset(-4.0f, -8.0f);
            GlNative.glBegin(GlNative.GL_TRIANGLES);
            for (int z = minZ; z <= maxZ; z++)
            {
                for (int x = minX; x <= maxX; x++)
                {
                    float a00 = fog.SampleSmoothAlphaAtTileVertex(viewerId, x, z);
                    float a10 = fog.SampleSmoothAlphaAtTileVertex(viewerId, x + 1, z);
                    float a01 = fog.SampleSmoothAlphaAtTileVertex(viewerId, x, z + 1);
                    float a11 = fog.SampleSmoothAlphaAtTileVertex(viewerId, x + 1, z + 1);
                    if (a00 <= 0.005f && a10 <= 0.005f && a01 <= 0.005f && a11 <= 0.005f)
                        continue;

                    float h00 = terrain.GetVertexHeightM(x, z);
                    float h10 = terrain.GetVertexHeightM(x + 1, z);
                    float h01 = terrain.GetVertexHeightM(x, z + 1);
                    float h11 = terrain.GetVertexHeightM(x + 1, z + 1);
                    float hC = (h00 + h10 + h01 + h11) * 0.25f;

                    float y00 = Math.Max(h00 + 0.12f, waterTopY);
                    float y10 = Math.Max(h10 + 0.12f, waterTopY);
                    float y01 = Math.Max(h01 + 0.12f, waterTopY);
                    float y11 = Math.Max(h11 + 0.12f, waterTopY);
                    float yC = Math.Max(hC + 0.12f, waterTopY);
                    float aC = (a00 + a10 + a01 + a11) * 0.25f;
                    float cx = x + 0.5f;
                    float cz = z + 0.5f;

                    // 북 (00, C, 10)
                    GlNative.glColor4f(0.015f, 0.025f, 0.055f, a00); GlNative.glVertex3f(x, y00, z);
                    GlNative.glColor4f(0.015f, 0.025f, 0.055f, aC);  GlNative.glVertex3f(cx, yC, cz);
                    GlNative.glColor4f(0.015f, 0.025f, 0.055f, a10); GlNative.glVertex3f(x + 1, y10, z);
                    // 동 (10, C, 11)
                    GlNative.glColor4f(0.015f, 0.025f, 0.055f, a10); GlNative.glVertex3f(x + 1, y10, z);
                    GlNative.glColor4f(0.015f, 0.025f, 0.055f, aC);  GlNative.glVertex3f(cx, yC, cz);
                    GlNative.glColor4f(0.015f, 0.025f, 0.055f, a11); GlNative.glVertex3f(x + 1, y11, z + 1);
                    // 남 (11, C, 01)
                    GlNative.glColor4f(0.015f, 0.025f, 0.055f, a11); GlNative.glVertex3f(x + 1, y11, z + 1);
                    GlNative.glColor4f(0.015f, 0.025f, 0.055f, aC);  GlNative.glVertex3f(cx, yC, cz);
                    GlNative.glColor4f(0.015f, 0.025f, 0.055f, a01); GlNative.glVertex3f(x, y01, z + 1);
                    // 서 (01, C, 00)
                    GlNative.glColor4f(0.015f, 0.025f, 0.055f, a01); GlNative.glVertex3f(x, y01, z + 1);
                    GlNative.glColor4f(0.015f, 0.025f, 0.055f, aC);  GlNative.glVertex3f(cx, yC, cz);
                    GlNative.glColor4f(0.015f, 0.025f, 0.055f, a00); GlNative.glVertex3f(x, y00, z);
                }
            }
            GlNative.glEnd();
            GlNative.glDisable(GlNative.GL_POLYGON_OFFSET_FILL);
            GlNative.glDepthMask(true);
        }

        private void DrawResourceNodes3D(PlaytestRtsSystem rts, bool fogActive, int viewerId, bool shaderActive = false, bool shadowPass = false)
        {
            var nodes = rts.ResourceNodes;
            var terrain = rts.Terrain;
            float pulse = 0.08f * (float)Math.Sin(_animTime * 3.0f);

            for (int i = 0; i < nodes.Count; i++)
            {
                var n = nodes[i];
                if (n.Remaining <= 0) continue;
                if (fogActive && !rts.FogOfWar.IsExploredAtMm(viewerId, n.Xmm, n.Ymm)) continue;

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

                    if (!shadowPass)
                    {
                        if (shaderActive) _miniShader.PauseWorldShader();
                        GlNative.glDisable(GlNative.GL_LIGHTING);
                        DrawRing(x, gy + 0.06f, z, 1.65f * s, occupied ? 2.4f : 1.5f, r, g, b, occupied ? 0.92f : 0.48f);
                        GlNative.glEnable(GlNative.GL_LIGHTING);
                        if (shaderActive) _miniShader.ResumeWorldShader();
                    }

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

                    if (!shadowPass)
                    {
                        if (shaderActive) _miniShader.PauseWorldShader();
                        GlNative.glDisable(GlNative.GL_LIGHTING);
                        DrawRing(x, gy + 0.05f, z, 1.50f * s, occupied ? 2.4f : 1.5f, r, g, b, occupied ? 0.92f : 0.45f);
                        GlNative.glEnable(GlNative.GL_LIGHTING);
                        if (shaderActive) _miniShader.ResumeWorldShader();
                    }

                    GlNative.glPushMatrix();
                    GlNative.glTranslatef(x, gy, z);
                    DrawPyramid(0f, 0f, 0f, 1.35f * s, 2.55f * s, r, g, b);
                    DrawPyramid(-0.68f * s, 0f, 0.45f * s, 0.88f * s, 1.65f * s, r * 0.85f, g * 0.92f, Math.Min(1f, b + 0.1f));
                    DrawPyramid(0.65f * s, 0f, -0.40f * s, 0.92f * s, 1.85f * s, Math.Min(1f, r + 0.12f), Math.Min(1f, g + 0.12f), b);
                    GlNative.glPopMatrix();
                }
            }
        }

        private void DrawUnit3D(PlaytestRtsSystem rts, PlaytestRtsSystem.UnitState u, TerrainMap terrain, float alpha, bool selected, bool hovered = false, bool shaderActive = false, bool shadowPass = false, bool hudIcon = false, bool hudGhost = false)
        {
            float x = hudIcon ? 0f : Lerp(u.PrevXmm, u.Xmm, alpha) / 1000f;
            float z = hudIcon ? 0f : Lerp(u.PrevYmm, u.Ymm, alpha) / 1000f;
            float groundY = (!hudIcon && terrain != null) ? terrain.GetVisualHeightM(x, z) : 0f;
            float flyOffset = (u.IsFlying && !hudIcon) ? (4.4f + (float)Math.Sin(_animTime * 2.8f + u.Id) * 0.22f) : 0f;
            float unitY = groundY + flyOffset;
            float r = u.RadiusMm / 1000f;
            var race = rts.GetPlayerRace(u.OwnerId);
            bool isCloaked = !hudIcon && rts.IsUnitCloaked(u);

            // 피격 반응(움찔 · 백색/시안 플래시 · 쉴드 피격 링) 조회
            float hitT = 0f, hitInt = 0f;
            bool hitShield = false;
            if (!hudIcon && !shadowPass && _unitHits.TryGetValue(u.Id, out var hst) && hst.HitTimer > 0.02f)
            {
                hitT = hst.HitTimer;
                hitInt = hst.Intensity;
                hitShield = hst.ShieldHit;
            }

            if (!shadowPass && !hudIcon)
            {
                // 접지 그림자 · 물결 · 고지대 · 스팀/쉴드/플레이그 오라 · 선택 링 · 피격 충격 링 (비조명)
                if (shaderActive) _miniShader.PauseWorldShader();
                GlNative.glDisable(GlNative.GL_LIGHTING);
                if (hitT > 0.15f)
                {
                    if (hitShield)
                        DrawRing(x, unitY + 0.95f, z, r * (1.15f + (1f - hitT) * 0.55f), 2.8f, 0.35f, 0.96f, 1.0f, hitT * 0.95f);
                    else
                        DrawRing(x, unitY + 0.85f, z, r * (0.90f + (1f - hitT) * 0.65f), 2.4f, 1.0f, 0.82f, 0.35f, hitT * 0.85f);
                }
                DrawFilledDisc(x, groundY + 0.03f, z, r * (u.IsFlying ? 0.95f : 1.1f), 0f, 0f, 0f, shaderActive ? (u.IsFlying ? 0.18f : 0.28f) : (u.IsFlying ? 0.30f : 0.44f));
            if (!u.IsFlying && u.InShallowWater && !PlaytestRtsSystem.IsBuilding(u.Kind))
            {
                float ripple = r * (1.2f + 0.35f * (float)((_animTime * 2.2f + u.Id * 0.3f) % 1.0));
                float rippleY = Math.Max(groundY + 0.05f, TerrainMap.WaterSurfaceY + 0.03f);
                DrawRing(x, rippleY, z, ripple, 1.8f, 0.55f, 0.92f, 1.0f, 0.80f);
            }
            else if (!u.IsFlying && u.HeightLevel >= 2 && !PlaytestRtsSystem.IsBuilding(u.Kind))
            {
                DrawRing(x, groundY + 0.045f, z, r * 1.16f, 1.3f, 0.98f, 0.82f, 0.28f, 0.38f);
            }
            if (u.StimTicksLeft > 0)
                DrawRing(x, unitY + 0.07f, z, r * 1.32f, 2.0f, 1.0f, 0.25f, 0.20f, 0.88f);
            if (u.PlagueTicksLeft > 0)
                DrawRing(x, unitY + 0.09f, z, r * 1.28f, 2.0f, 0.42f, 0.98f, 0.20f, 0.88f);
            if (u.IrradiateTicksLeft > 0)
                DrawRing(x, unitY + 0.14f, z, r * (1.35f + 0.12f * (float)Math.Sin(_animTime * 12f)), 2.4f, 0.48f, 1.0f, 0.18f, 0.92f);
            if (u.MatrixHp > 0 && u.MatrixTicksLeft > 0)
                DrawWireBox(x, unitY + 1.05f, z, r * 2.25f, 2.15f, r * 2.25f, 0.22f, 1.0f, 0.62f, 0.92f);
            if (u.StasisTicksLeft > 0)
            {
                DrawWireBox(x, unitY + 1.10f, z, r * 2.35f, 2.30f, r * 2.35f, 0.45f, 0.92f, 1.0f, 0.95f);
                DrawRing(x, unitY + 0.15f, z, r * 1.48f, 2.5f, 0.55f, 0.96f, 1.0f, 0.95f);
            }
            if (u.LockdownTicksLeft > 0)
                DrawRing(x, unitY + 0.65f, z, r * 1.38f, 2.4f, 1.0f, 0.42f, 0.88f, 0.94f);
            if (u.EnsnareTicksLeft > 0)
                DrawRing(x, unitY + 0.12f, z, r * 1.30f, 2.0f, 0.35f, 0.85f, 0.28f, 0.86f);
            if (u.AcidSpores > 0)
                DrawRing(x, unitY + 0.20f, z, r * 1.34f, 2.2f, 0.78f, 0.32f, 0.98f, 0.90f);
            if (isCloaked)
            {
                float cPulse = 0.55f + 0.30f * (float)Math.Sin(_animTime * 8f + u.Id);
                DrawRing(x, unitY + 0.16f, z, r * 1.26f, 2.0f, 0.32f, 0.92f, 1.0f, cPulse);
                if (u.DetectedByMask != 0)
                    DrawRing(x, unitY + 0.25f, z, r * 1.46f, 2.2f, 1.0f, 0.34f, 0.22f, 0.92f); // 적 디텍터에 간파 경고 링!
            }
            else if (u.RevealTicksLeft > 0)
            {
                DrawRing(x, unitY + 0.18f, z, r * 1.32f, 2.0f, 1.0f, 0.78f, 0.20f, 0.88f); // EMP/인스네어 등 강제 노출
            }
            if ((selected || hovered) && !u.IsUnderConstruction)
            {
                int detRangeMm = StarCraftSpecs.GetDetectorRangeMm(u.Kind);
                if (detRangeMm > 0)
                    DrawRing(x, groundY + 0.08f, z, detRangeMm / 1000f, 1.4f, 0.30f, 0.92f, 1.0f, 0.42f);
                if (u.Kind == UnitKind.Arbiter)
                    DrawRing(x, groundY + 0.09f, z, StarCraftSpecs.ArbiterCloakRadiusMm / 1000f, 1.5f, 0.56f, 0.76f, 1.0f, 0.48f);
            }
            if (u.MaxShield > 0 && u.Shield > 0 && !PlaytestRtsSystem.IsBuilding(u.Kind))
                DrawRing(x, unitY + 0.05f, z, r * 1.22f, 1.3f, 0.25f, 0.86f, 1.0f, 0.50f);
            if (selected)
                DrawRing(x, unitY + 0.065f, z, r * 1.40f, 2.2f, 0.29f, 0.87f, 0.50f, 0.95f);
            else if (hovered)
                DrawRing(x, unitY + 0.065f, z, r * 1.38f, 2.0f, 1.0f, 0.92f, 0.45f, 0.92f);

            if (u.IsUnderConstruction)
            {
                DrawConstructionOverlay3D(race, u, x, groundY, z, r);
            }
                if (u.Kind == UnitKind.Worker && u.IsWaitingForResource)
                    DrawRing(x, groundY + 0.055f, z, r * 1.25f, 1.5f, 0.90f, 0.96f, 1.0f, 0.60f);
                GlNative.glEnable(GlNative.GL_LIGHTING);
                if (shaderActive) _miniShader.ResumeWorldShader();
            }

            GetPlayerRgb(u.OwnerId, out float cr, out float cg, out float cb);
            if (hudGhost)
            {
                _primitiveAlpha = 0.54f;
                cr = cr * 0.18f + 0.16f;
                cg = cg * 0.26f + 0.64f;
                cb = cb * 0.26f + 0.74f;
            }
            else if (isCloaked)
            {
                _primitiveAlpha = 0.38f + 0.09f * (float)Math.Sin(_animTime * 8f + u.Id);
                cr = cr * 0.45f + 0.22f;
                cg = cg * 0.55f + 0.40f;
                cb = cb * 0.55f + 0.45f;
            }
            else
            {
                _primitiveAlpha = 1f;
                if (hitT > 0.05f)
                {
                    // 피격 순간 백색-황금(HP) 또는 전격 시안(프로토스 쉴드) 플래시!
                    float fl = hitT * 0.72f;
                    float fr = hitShield ? 0.35f : 1.0f;
                    float fg = hitShield ? 0.96f : 0.94f;
                    float fb = hitShield ? 1.0f : 0.76f;
                    cr = cr + (fr - cr) * fl;
                    cg = cg + (fg - cg) * fl;
                    cb = cb + (fb - cb) * fl;
                }
            }

            GlNative.glPushMatrix();
            GlNative.glTranslatef(x, unitY, z);

            if (u.IsUnderConstruction)
            {
                float prog = Clamp((float)u.BuildProgress / Math.Max(1, u.BuildTotalTicks), 0.05f, 1f);
                float fullH = u.Kind == UnitKind.Base ? 4.4f : (u.Kind == UnitKind.Factory ? 3.5f : (u.Kind == UnitKind.Turret ? 2.6f : 3.1f));

                if (race == RaceKind.Protoss)
                {
                    // 프로토스 소환(Warp-In): 시안 홀로그램 반투명 실루엣에서 점차 실체화!
                    if (!hudGhost && !shadowPass)
                    {
                        float shimmer = 0.06f * (float)Math.Sin(_animTime * 14f + u.Id * 1.9f);
                        _primitiveAlpha = Clamp(0.30f + 0.62f * prog + shimmer, 0.24f, 0.96f);
                        float holoMix = (1f - prog) * 0.78f;
                        cr = cr + (0.28f - cr) * holoMix;
                        cg = cg + (0.94f - cg) * holoMix;
                        cb = cb + (1.00f - cb) * holoMix;
                    }
                    float xyScale = 0.86f + 0.14f * prog;
                    float yScale = 0.22f + 0.78f * prog;
                    GlNative.glScalef(xyScale, yScale, xyScale);
                }
                else if (race == RaceKind.Zerg)
                {
                    // 저그 변태(Morph): 74%까지 맥동하는 유기체 고치(Cocoon) → 이후 고치가 갈라지며 건물 부화!
                    if (prog < 0.74f)
                    {
                        DrawZergMorphCocoon3D(r, fullH, prog / 0.74f, u.Id, cr, cg, cb);
                        _primitiveAlpha = 1f;
                        GlNative.glPopMatrix();
                        return;
                    }
                    else
                    {
                        float hatchT = Clamp((prog - 0.74f) / 0.26f, 0f, 1f);
                        // 외곽 고치 껍질이 수축·파열하며 본체가 솟아남
                        float shellScale = 1f - hatchT * 0.85f;
                        if (shellScale > 0.12f)
                            DrawZergMorphCocoonShell3D(r, fullH, shellScale, u.Id);
                        float pulse = 1f + (1f - hatchT) * 0.08f * (float)Math.Sin(_animTime * 9f + u.Id);
                        float emerge = 0.42f + 0.58f * hatchT;
                        GlNative.glScalef(emerge * pulse, emerge / Math.Max(0.75f, pulse), emerge * pulse);
                    }
                }
                else
                {
                    // 테란 건설(Construction): 3D 철골 비계 기둥 안에서 강철 구조물이 아래에서 위로 조립!
                    if (!hudGhost)
                    {
                        float steelMix = (1f - prog) * 0.45f;
                        cr = cr + (0.44f - cr) * steelMix;
                        cg = cg + (0.48f - cg) * steelMix;
                        cb = cb + (0.52f - cb) * steelMix;
                        DrawTerranScaffoldPillars3D(r, fullH, prog);
                    }
                    GlNative.glScalef(1f, Clamp(prog, 0.12f, 1f), 1f);
                }
            }

            if (!hudIcon && !PlaytestRtsSystem.IsBuilding(u.Kind))
            {
                float facingDeg = LerpAngleDeg(u.PrevFacingDeg, u.FacingDeg, alpha);
                GlNative.glRotatef(facingDeg, 0f, 1f, 0f);
                if (hitT > 0.04f)
                {
                    // 피격 시 움찔 뒤로 밀림 + 경사 기울임 + 스쿼시&스트레치!
                    float k = hitT * hitInt;
                    GlNative.glTranslatef(0f, 0f, -0.26f * k);
                    GlNative.glRotatef(-18f * k, 1f, 0f, 0f);
                    GlNative.glScalef(1f + 0.14f * k, Math.Max(0.75f, 1f - 0.12f * k), 1f + 0.14f * k);
                }
            }

            // ── 프로시저럴 3D 유닛 애니메이션 파라미터 (제로 에셋 · 클라이언트 표현 전용) ──
            int moveDx = u.Xmm - u.PrevXmm;
            int moveDy = u.Ymm - u.PrevYmm;
            bool isMoving = !PlaytestRtsSystem.IsBuilding(u.Kind) && (moveDx * moveDx + moveDy * moveDy > 16);
            float turnDiff = u.FacingDeg - u.PrevFacingDeg;
            while (turnDiff > 180f) turnDiff -= 360f;
            while (turnDiff < -180f) turnDiff += 360f;

            // 공격 직후 날렵한 반동/베기 펄스 (0..1)
            float atkPunch = 0f;
            if (u.CooldownLeft > 0 && u.AttackCooldownTicks > 0)
            {
                float sinceFire = (u.AttackCooldownTicks - u.CooldownLeft) + alpha;
                if (sinceFire >= 0f && sinceFire < 5.0f)
                    atkPunch = Clamp(1f - sinceFire / 5.0f, 0f, 1f);
            }

            float phase = _animTime * (isMoving ? 12.0f : 2.6f) + u.Id * 1.73f;
            float walkSin = isMoving ? (float)Math.Sin(phase) : 0f;
            float walkBob = isMoving ? Math.Abs(walkSin) : 0f;
            float breath = (float)Math.Sin(_animTime * 2.8f + u.Id * 1.37f);
            float prodPulse = (PlaytestRtsSystem.IsBuilding(u.Kind) && u.TrainQueue.Count > 0)
                ? (0.045f * (float)Math.Sin(_animTime * 7.5f + u.Id))
                : 0f;

            // 변신 진행도 (0=해제 상태, 1=시즈/버로우 완료 상태)
            float morphFrac = (u.IsSieged || u.IsBurrowed) ? 1f : 0f;
            if (u.MorphTicksLeft > 0)
            {
                float p01 = Clamp(1f - u.MorphTicksLeft / (float)StarCraftSpecs.MorphDurationTicks, 0f, 1f);
                morphFrac = (u.IsSieged || u.IsBurrowed) ? (1f - p01) : p01;
            }

            switch (u.Kind)
            {
                case UnitKind.Base:
                    if (race == RaceKind.Protoss) // 넥서스: 4각 황금 기둥 + 피라미드 + 청록 수정 링
                    {
                        DrawBox(0f, 0.45f, 0f, r * 2.05f, 0.90f, r * 2.05f, 0.78f, 0.66f, 0.26f);
                        DrawBox(0f, 1.05f, 0f, r * 1.65f, 0.35f, r * 1.65f, 0.24f, 0.72f, 0.88f); // 시안 에너지 띠
                        for (int sx = -1; sx <= 1; sx += 2)
                            for (int sz = -1; sz <= 1; sz += 2)
                                DrawBox(sx * r * 0.82f, 1.15f, sz * r * 0.82f, 0.42f, 1.75f, 0.42f, 0.90f, 0.76f, 0.30f); // 4각 황금 기둥
                        DrawPyramid(0f, 1.15f, 0f, r * 1.55f, 2.75f, cr, cg, cb);
                        GlNative.glPushMatrix();
                        GlNative.glTranslatef(0f, 4.45f + (float)Math.Sin(_animTime * 3.0f) * 0.25f, 0f);
                        GlNative.glRotatef(_animTime * (u.TrainQueue.Count > 0 ? 150f : 75f), 0f, 1f, 0f);
                        DrawOctahedron(0.95f + prodPulse * 2.5f, 0.30f, 0.94f, 1.0f);
                        GlNative.glPopMatrix();
                    }
                    else if (race == RaceKind.Zerg) // 해처리: 맥동하는 유기체 주머니 + 4각 촉수 + 중앙 분화구
                    {
                        float zb = 1f + breath * 0.038f + prodPulse;
                        GlNative.glPushMatrix();
                        GlNative.glScalef(zb, 1f / (0.5f + 0.5f * zb), zb);
                        DrawBox(0f, 0.55f, 0f, r * 2.05f, 1.10f, r * 2.05f, 0.36f, 0.20f, 0.30f);
                        DrawBox(0f, 1.45f, 0f, r * 1.45f, 1.05f, r * 1.45f, cr * 0.78f, cg * 0.78f, cb * 0.78f);
                        DrawHexCylY(0f, 1.95f, 0f, r * 0.52f, 0.45f, 0.42f, 0.88f, 0.24f); // 중앙 산란 분화구
                        for (int sx = -1; sx <= 1; sx += 2)
                            for (int sz = -1; sz <= 1; sz += 2)
                                DrawPyramid(sx * r * 0.62f, 1.05f, sz * r * 0.62f, 0.82f, 1.55f + (sx > 0 ? 0.25f : 0f), cr, cg, cb);
                        GlNative.glPopMatrix();
                    }
                    else // 테란 커맨드센터: 4각 착륙다리 + 장갑 하부 + 사령탑 + 회전 레이더 접시 + 착륙등!
                    {
                        for (int sx = -1; sx <= 1; sx += 2)
                            for (int sz = -1; sz <= 1; sz += 2)
                                DrawBox(sx * r * 0.82f, 0.35f, sz * r * 0.82f, 0.58f, 0.70f, 0.58f, 0.28f, 0.32f, 0.38f); // 착륙 지지대
                        DrawBox(0f, 0.95f, 0f, r * 1.88f, 1.55f, r * 1.88f, cr * 0.72f, cg * 0.72f, cb * 0.72f);
                        DrawWedge(0f, 1.05f, r * 1.02f, r * 1.20f, 0.95f, 0.45f, 0.30f, 0.36f, 0.42f); // 전면 도킹 램프
                        DrawBox(0f, 2.35f, 0f, r * 1.18f, 1.35f, r * 1.18f, cr, cg, cb);
                        DrawBox(0f, 2.55f, r * 0.60f, r * 0.82f, 0.38f, 0.14f, 0.35f, 0.92f, 1.0f); // 사령탑 관측창
                        GlNative.glPushMatrix();
                        GlNative.glTranslatef(0f, 3.65f, 0f);
                        GlNative.glRotatef(_animTime * (u.TrainQueue.Count > 0 ? 150f : 65f), 0f, 1f, 0f);
                        DrawHexCylY(0f, 0f, 0f, 0.24f, 0.65f, 0.62f, 0.68f, 0.74f);
                        DrawBox(0f, 0.55f, 0.25f, 1.15f, 0.52f, 0.16f, Math.Min(1f, cr + 0.25f), Math.Min(1f, cg + 0.25f), Math.Min(1f, cb + 0.25f)); // 회전 레이더 접시
                        GlNative.glPopMatrix();
                    }
                    break;

                case UnitKind.Barracks:
                    DrawBox(0f, 0.35f, 0f, r * 1.98f, 0.70f, r * 1.88f, race == RaceKind.Protoss ? 0.72f : 0.22f, race == RaceKind.Protoss ? 0.60f : 0.26f, race == RaceKind.Protoss ? 0.25f : 0.32f);
                    DrawBox(0f, 1.40f, 0f, r * 1.66f, 1.50f, r * 1.46f, cr * 0.78f, cg * 0.78f, cb * 0.78f);
                    DrawWedge(0f, 2.42f + prodPulse * 1.8f, 0f, r * 1.38f, 0.62f, r * 1.20f, cr, cg, cb); // 경사 장갑 지붕
                    DrawBox(-r * 0.68f, 2.15f, -r * 0.55f, 0.22f, 1.15f, 0.22f, 0.72f, 0.78f, 0.85f); // 통신 안테나
                    DrawBox(0f, 1.02f, r * 0.78f, r * 0.82f, 0.96f, 0.24f, 0.35f + prodPulse * 4f, 0.92f, 1.0f); // 발광 게이트 셔터
                    DrawBox(-r * 0.50f, 1.02f, r * 0.82f, 0.20f, 1.05f, 0.26f, 0.32f, 0.36f, 0.42f);
                    DrawBox(r * 0.50f, 1.02f, r * 0.82f, 0.20f, 1.05f, 0.26f, 0.32f, 0.36f, 0.42f);
                    break;

                case UnitKind.Starport:
                    DrawBox(0f, 0.32f, 0f, r * 1.98f, 0.64f, r * 1.98f, 0.20f, 0.28f, 0.34f);
                    DrawBox(0f, 0.72f, 0f, r * 1.65f, 0.16f, r * 1.65f, 0.32f, 0.82f, 0.96f); // 착륙 패드 발광선
                    DrawBox(0f, 1.40f, -r * 0.25f, r * 1.35f, 1.30f, r * 1.15f, cr * 0.74f, cg * 0.82f, cb * 0.88f);
                    DrawPyramid(0f, 2.05f + prodPulse * 2.0f, -r * 0.25f, r * 1.08f, 1.35f, cr, cg, cb);
                    DrawHexCylY(r * 0.62f, 1.65f, -r * 0.52f, 0.22f, 1.95f, 0.42f, 0.48f, 0.56f); // 관제탑
                    GlNative.glPushMatrix();
                    GlNative.glTranslatef(r * 0.62f, 2.75f, -r * 0.52f);
                    GlNative.glRotatef(_animTime * (u.TrainQueue.Count > 0 ? 180f : 55f), 0f, 1f, 0f);
                    DrawBox(0f, 0f, 0f, 0.82f, 0.22f, 0.18f, 0.45f, 0.96f, 1.0f);
                    GlNative.glPopMatrix();
                    break;

                case UnitKind.Factory:
                    DrawBox(0f, 0.38f, 0f, r * 2.08f, 0.76f, r * 1.98f, 0.24f, 0.26f, 0.30f);
                    DrawBox(0f, 1.55f, 0f, r * 1.78f, 1.65f, r * 1.58f, cr * 0.68f, cg * 0.70f, cb * 0.74f);
                    DrawHexCylY(-r * 0.58f, 2.95f + prodPulse * 2.2f, -r * 0.42f, 0.28f, 1.55f, 0.34f, 0.38f, 0.44f); // 원통 굴뚝 좌
                    DrawHexCylY(r * 0.58f, 2.95f - prodPulse * 2.2f, -r * 0.42f, 0.28f, 1.55f, 0.34f, 0.38f, 0.44f);  // 원통 굴뚝 우
                    DrawWedge(0f, 2.55f, r * 0.18f, r * 1.25f, 0.55f, r * 0.92f, cr, cg, cb);
                    DrawBox(0f, 1.05f, r * 0.82f, r * 0.95f, 0.85f, 0.22f, 0.96f, 0.68f, 0.18f); // 중장비 출고 게이트
                    break;

                case UnitKind.Turret:
                    if (race == RaceKind.Zerg)
                    {
                        // 저그 방어콜로니 (성큰+스포어 유기체 가시·촉수탑): 맥동하는 생체 뿌리 + 중앙 가시 줄기 + 발광 독샘
                        float zp = 1f + breath * 0.045f + atkPunch * 0.14f;
                        GlNative.glPushMatrix();
                        GlNative.glScalef(zp, 1f / (0.65f + 0.35f * zp), zp);
                        DrawHexCylY(0f, 0.36f, 0f, r * 1.15f, 0.72f, 0.34f, 0.16f, 0.28f); // 점액 유기체 뿌리
                        DrawHexCylY(0f, 1.05f, 0f, r * 0.76f, 0.92f, cr * 0.76f, cg * 0.76f, cb * 0.76f); // 생체 몸통
                        DrawPyramid(0f, 1.45f, 0f, r * 1.05f, 1.15f + atkPunch * 0.45f, cr, cg, cb); // 중앙 가시 돌기
                        for (int ci = 0; ci < 4; ci++)
                        {
                            GlNative.glPushMatrix();
                            GlNative.glRotatef(ci * 90f + 45f, 0f, 1f, 0f);
                            GlNative.glTranslatef(r * 0.62f, 0.85f, 0f);
                            GlNative.glRotatef(-24f - atkPunch * 18f, 0f, 0f, 1f);
                            DrawPyramid(0f, 0f, 0f, 0.44f, 1.15f, 0.46f, 0.20f, 0.36f); // 4방 외골격 가시 발톱
                            GlNative.glPopMatrix();
                        }
                        GlNative.glPushMatrix();
                        GlNative.glTranslatef(0f, 2.35f + breath * 0.10f + atkPunch * 0.35f, 0f);
                        GlNative.glRotatef(_animTime * 75f, 0f, 1f, 0f);
                        DrawOctahedron(0.46f + atkPunch * 0.18f, 0.56f, 0.96f, 0.24f); // 발광 생체 독샘/스포어 핵
                        GlNative.glPopMatrix();
                        GlNative.glPopMatrix();
                    }
                    else
                    {
                        DrawBox(0f, 0.55f, 0f, r * 1.68f, 1.10f, r * 1.68f, race == RaceKind.Protoss ? 0.76f : 0.28f, race == RaceKind.Protoss ? 0.64f : 0.32f, race == RaceKind.Protoss ? 0.24f : 0.38f);
                        DrawHexCylY(0f, 1.25f, 0f, r * 0.52f, 0.45f, 0.38f, 0.42f, 0.48f); // 회전 포탑 기둥
                        GlNative.glPushMatrix();
                        GlNative.glRotatef(LerpAngleDeg(u.PrevFacingDeg, u.FacingDeg, alpha), 0f, 1f, 0f);
                        if (race == RaceKind.Protoss)
                        {
                            GlNative.glTranslatef(0f, 1.90f + breath * 0.12f, 0f);
                            GlNative.glRotatef(_animTime * 95f + atkPunch * 60f, 0f, 1f, 0f);
                            DrawOctahedron(0.75f + atkPunch * 0.22f, 0.30f, 0.92f, 1.0f);
                        }
                        else
                        {
                            float rec = atkPunch * 0.38f;
                            DrawBox(0f, 1.98f, -0.10f - rec * 0.35f, r * 1.08f, 0.76f, r * 1.12f, cr, cg, cb);
                            DrawHexCylZ(-0.30f, 2.02f, r * 0.92f - rec, 0.13f, r * 1.25f, 0.88f, 0.92f, 0.98f); // 6각 원통 쌍포신
                            DrawHexCylZ(0.30f, 2.02f, r * 0.92f - rec, 0.13f, r * 1.25f, 0.88f, 0.92f, 0.98f);
                        }
                        GlNative.glPopMatrix();
                    }
                    break;

                case UnitKind.Worker:
                {
                    bool working = u.GatherWorkTicks > 0 || (u.Order == UnitOrder.Construct && !isMoving);
                    float workOsc = working ? (float)Math.Sin(_animTime * 16f + u.Id) : 0f;
                    GlNative.glPushMatrix();
                    if (race == RaceKind.Protoss)
                    {
                        // 프로토스 프로브: 부유하는 황금 물방울/쐐기형 드론 + 전면 시안 워프 광학 눈 + 꼬리 핀
                        float pHover = 0.28f + breath * 0.10f;
                        GlNative.glTranslatef(0f, pHover, 0f);
                        GlNative.glRotatef(working ? 12f + workOsc * 6f : (isMoving ? 10f : 0f), 1f, 0f, 0f);
                        DrawBox(0f, 0.56f, -r * 0.15f, r * 1.18f, 0.62f, r * 1.15f, 0.90f, 0.76f, 0.26f); // 황금 본체
                        DrawWedge(0f, 0.56f, r * 0.62f, r * 0.94f, 0.54f, r * 0.68f, 0.96f, 0.84f, 0.34f); // 유선형 전면부
                        DrawBox(0f, 0.90f, -r * 0.10f, r * 0.72f, 0.22f, r * 0.78f, cr, cg, cb);           // 상단 팀컬러 갑각
                        DrawWedge(0f, 0.54f, -r * 0.88f, r * 0.42f, 0.36f, r * 0.62f, 0.82f, 0.68f, 0.22f); // 후방 꼬리 핀
                        GlNative.glPushMatrix();
                        GlNative.glTranslatef(0f, 0.60f, r * 0.88f);
                        DrawOctahedron(0.24f + (working ? 0.06f * Math.Abs(workOsc) : 0f), 0.30f, 0.96f, 1.0f); // 전면 시안 광학 눈
                        GlNative.glPopMatrix();
                    }
                    else if (race == RaceKind.Zerg)
                    {
                        // 저그 드론: 낮게 부유하며 꿈틀거리는 유기체 갑각 + 등뼈 돌기 + 4집게다리 + 전면 생체 턱
                        float zPulse = 1f + (working ? workOsc * 0.08f : breath * 0.045f);
                        GlNative.glTranslatef(0f, 0.14f + breath * 0.06f, 0f);
                        GlNative.glScalef(zPulse, 1f / (0.65f + 0.35f * zPulse), zPulse);
                        DrawBox(0f, 0.46f, -r * 0.10f, r * 1.24f, 0.58f, r * 1.48f, 0.44f, 0.20f, 0.36f); // 자주색 유기체 몸통
                        DrawPyramid(0f, 0.74f, -r * 0.08f, r * 1.08f, 0.58f, cr, cg, cb);                 // 팀컬러 등갑
                        DrawPyramid(0f, 0.72f, -r * 0.62f, r * 0.56f, 0.42f, 0.62f, 0.24f, 0.46f);        // 후방 꼬리 마디
                        // 전면 생체 집게턱 (작업 시 오므렸다 핌)
                        float jaw = working ? workOsc * 0.10f : 0f;
                        DrawPyramid(-r * 0.34f - jaw, 0.36f, r * 0.82f, 0.28f, 0.42f, 0.52f, 0.92f, 0.28f);
                        DrawPyramid(r * 0.34f + jaw, 0.36f, r * 0.82f, 0.28f, 0.42f, 0.52f, 0.92f, 0.28f);
                        // 측면 4개 작은 다리
                        for (int sx = -1; sx <= 1; sx += 2)
                            for (int sz = -1; sz <= 1; sz += 2)
                                DrawBox(sx * r * 0.66f, 0.24f, sz * r * 0.36f, 0.16f, 0.32f, 0.18f, 0.36f, 0.16f, 0.28f);
                    }
                    else
                    {
                        // 테란 SCV: 각진 중장비 워커 + 노란 유리 캐노피 + 양쪽 용접 집게 암 + 후방 배기팩
                        float wPitch = working ? workOsc * 9f : (isMoving ? 6f : 0f);
                        GlNative.glTranslatef(0f, walkBob * 0.12f, 0f);
                        GlNative.glRotatef(wPitch, 1f, 0f, 0f);
                        DrawBox(0f, 0.48f, 0f, r * 1.32f, 0.72f, r * 1.50f, cr * 0.85f, cg * 0.85f, cb * 0.85f);
                        DrawBox(0f, 1.05f, r * 0.15f, r * 0.88f, 0.48f, r * 0.75f, 0.96f, 0.80f, 0.22f); // 노란 캐노피
                        DrawBox(0f, 0.78f, -r * 0.74f, r * 0.76f, 0.52f, 0.28f, 0.34f, 0.38f, 0.44f);    // 후방 엔진팩
                        float armOff = working ? workOsc * 0.12f : 0f;
                        DrawBox(-r * 0.64f, 0.58f, r * 0.75f + armOff, 0.18f, 0.22f, r * 0.68f, 0.68f, 0.72f, 0.78f); // 좌 용접 집게
                        DrawBox(r * 0.64f, 0.58f, r * 0.75f - armOff, 0.18f, 0.22f, r * 0.68f, 0.68f, 0.72f, 0.78f);  // 우 용접 집게
                    }
                    if (u.CarryAmount > 0)
                    {
                        bool isB = u.CarryType == ResourceType.TypeB;
                        GlNative.glPushMatrix();
                        GlNative.glTranslatef(0f, 1.48f, -r * 0.24f);
                        GlNative.glRotatef(_animTime * 90f, 0f, 1f, 0f);
                        DrawOctahedron(0.42f, isB ? 0.18f : 0.25f, isB ? 0.96f : 0.92f, isB ? 0.45f : 1.0f);
                        GlNative.glPopMatrix();
                    }
                    GlNative.glPopMatrix();
                    break;
                }

                // ── 테란 유닛 (2배 디테일: 견갑 · 파워팩 · 바이저 · 경사장갑 · 6각 원통 포신!) ──
                case UnitKind.Marine:
                {
                    float kick = atkPunch * 0.30f;
                    GlNative.glPushMatrix();
                    GlNative.glTranslatef(0f, walkBob * 0.18f, -kick * 0.35f);
                    GlNative.glRotatef(walkSin * 8f, 0f, 0f, 1f);
                    GlNative.glRotatef(isMoving ? 6f : -atkPunch * 9f, 1f, 0f, 0f);
                    DrawBox(-r * 0.28f, 0.26f, walkSin * 0.16f, r * 0.38f, 0.52f, r * 0.44f, cr * 0.72f, cg * 0.72f, cb * 0.72f); // 좌 부츠
                    DrawBox(r * 0.28f, 0.26f, -walkSin * 0.16f, r * 0.38f, 0.52f, r * 0.44f, cr * 0.72f, cg * 0.72f, cb * 0.72f); // 우 부츠
                    DrawBox(0f, 0.88f, 0f, r * 1.05f, 0.88f, r * 0.82f, cr, cg, cb);                                              // 흉갑
                    DrawBox(-r * 0.66f, 1.18f, 0f, r * 0.46f, 0.44f, r * 0.58f, Math.Min(1f, cr + 0.16f), Math.Min(1f, cg + 0.16f), Math.Min(1f, cb + 0.16f)); // 좌 견갑
                    DrawBox(r * 0.66f, 1.18f, 0f, r * 0.46f, 0.44f, r * 0.58f, Math.Min(1f, cr + 0.16f), Math.Min(1f, cg + 0.16f), Math.Min(1f, cb + 0.16f));  // 우 견갑
                    DrawBox(0f, 1.02f, -r * 0.52f, r * 0.78f, 0.68f, r * 0.36f, 0.32f, 0.36f, 0.42f);                             // 등 파워팩
                    DrawBox(0f, 1.56f + breath * 0.03f, 0f, r * 0.72f, 0.52f, r * 0.72f, Math.Min(1f, cr + 0.24f), Math.Min(1f, cg + 0.24f), Math.Min(1f, cb + 0.24f)); // 헬멧
                    DrawBox(0f, 1.58f + breath * 0.03f, r * 0.35f, r * 0.52f, 0.18f, 0.12f, 0.14f, 0.22f, 0.32f);                 // 바이저
                    DrawHexCylZ(r * 0.55f, 0.96f + atkPunch * 0.08f, r * 0.62f - kick, 0.10f, r * 1.28f, 0.84f, 0.88f, 0.94f);    // 가우스 소총 6각 총열
                    GlNative.glPopMatrix();
                    break;
                }

                case UnitKind.Firebat:
                {
                    float thrust = atkPunch * 0.28f;
                    GlNative.glPushMatrix();
                    GlNative.glTranslatef(0f, walkBob * 0.16f, thrust * 0.25f);
                    GlNative.glRotatef(walkSin * 7f, 0f, 0f, 1f);
                    DrawBox(-r * 0.30f, 0.26f, walkSin * 0.14f, r * 0.42f, 0.52f, r * 0.48f, cr * 0.70f, cg * 0.70f, cb * 0.70f);
                    DrawBox(r * 0.30f, 0.26f, -walkSin * 0.14f, r * 0.42f, 0.52f, r * 0.48f, cr * 0.70f, cg * 0.70f, cb * 0.70f);
                    DrawBox(0f, 0.90f, 0f, r * 1.28f, 0.92f, r * 0.96f, cr, cg, cb);
                    DrawBox(-r * 0.74f, 1.22f, 0f, r * 0.48f, 0.46f, r * 0.62f, 0.92f, 0.48f, 0.18f); // 중장갑 주황 견갑
                    DrawBox(r * 0.74f, 1.22f, 0f, r * 0.48f, 0.46f, r * 0.62f, 0.92f, 0.48f, 0.18f);
                    DrawBox(0f, 1.56f, 0f, r * 0.74f, 0.50f, r * 0.74f, Math.Min(1f, cr + 0.20f), Math.Min(1f, cg + 0.20f), Math.Min(1f, cb + 0.20f));
                    DrawHexCylY(-r * 0.26f, 0.95f, -r * 0.60f, 0.22f, 0.92f, 0.98f, 0.46f, 0.14f);    // 쌍발 원통 연료탱크!
                    DrawHexCylY(r * 0.26f, 0.95f, -r * 0.60f, 0.22f, 0.92f, 0.98f, 0.46f, 0.14f);
                    DrawHexCylZ(-r * 0.55f, 0.90f, r * 0.72f + thrust, 0.12f, r * 1.12f, 1.0f, 0.55f + atkPunch * 0.3f, 0.15f);
                    DrawHexCylZ(r * 0.55f, 0.90f, r * 0.72f + thrust, 0.12f, r * 1.12f, 1.0f, 0.55f + atkPunch * 0.3f, 0.15f);
                    GlNative.glPopMatrix();
                    break;
                }

                case UnitKind.Medic:
                {
                    GlNative.glPushMatrix();
                    GlNative.glTranslatef(0f, walkBob * 0.17f, 0f);
                    GlNative.glRotatef(walkSin * 7f, 0f, 0f, 1f);
                    DrawBox(-r * 0.25f, 0.26f, walkSin * 0.14f, r * 0.34f, 0.52f, r * 0.40f, 0.80f, 0.84f, 0.90f);
                    DrawBox(r * 0.25f, 0.26f, -walkSin * 0.14f, r * 0.34f, 0.52f, r * 0.40f, 0.80f, 0.84f, 0.90f);
                    DrawBox(0f, 0.88f, 0f, r * 1.02f, 0.88f, r * 0.82f, 0.94f, 0.96f, 0.99f);
                    DrawBox(-r * 0.62f, 1.16f, 0f, r * 0.42f, 0.38f, r * 0.52f, cr, cg, cb);
                    DrawBox(r * 0.62f, 1.16f, 0f, r * 0.42f, 0.38f, r * 0.52f, cr, cg, cb);
                    DrawBox(0f, 1.56f + breath * 0.03f, 0f, r * 0.68f, 0.52f, r * 0.68f, cr, cg, cb);
                    DrawBox(0f, 1.58f, r * 0.33f, r * 0.48f, 0.18f, 0.10f, 0.24f, 0.92f, 0.72f); // 힐링 바이저
                    DrawBox(-r * 0.62f, 0.88f + atkPunch * 0.16f, r * 0.38f, 0.18f, 0.86f, r * 0.66f, 0.96f, 0.22f, 0.24f); // 방패
                    GlNative.glPopMatrix();
                    break;
                }

                case UnitKind.Vulture:
                {
                    float hover = 0.16f + (float)Math.Sin(_animTime * 6.5f + u.Id) * 0.09f;
                    float bank = Clamp(-turnDiff * 1.4f, -24f, 24f);
                    GlNative.glPushMatrix();
                    GlNative.glTranslatef(0f, hover, -atkPunch * 0.20f);
                    GlNative.glRotatef(isMoving ? 9f : -atkPunch * 6f, 1f, 0f, 0f);
                    GlNative.glRotatef(bank, 0f, 0f, 1f);
                    DrawBox(0f, 0.48f, -r * 0.25f, r * 1.12f, 0.50f, r * 1.35f, cr, cg, cb);          // 후방 본체
                    DrawWedge(0f, 0.48f, r * 0.88f, r * 0.92f, 0.46f, r * 0.95f, Math.Min(1f, cr + 0.12f), Math.Min(1f, cg + 0.12f), Math.Min(1f, cb + 0.12f)); // 날렵한 경사 전면부!
                    DrawBox(0f, 0.92f, -r * 0.22f, r * 0.68f, 0.48f, r * 0.72f, 0.95f, 0.82f, 0.28f);  // 조종사
                    DrawHexCylZ(-r * 0.36f, 0.46f, -r * 1.05f, 0.18f, 0.36f, 0.28f, 0.86f, 1.0f);      // 쌍발 호버 추진기
                    DrawHexCylZ(r * 0.36f, 0.46f, -r * 1.05f, 0.18f, 0.36f, 0.28f, 0.86f, 1.0f);
                    GlNative.glPopMatrix();
                    break;
                }

                case UnitKind.SiegeTank:
                {
                    float rumble = isMoving ? (float)Math.Sin(_animTime * 24f + u.Id) * 0.04f : 0f;
                    if (morphFrac > 0.05f)
                    {
                        // 시즈 모드: 4방향 유압 지지다리 + 경사 장갑 차체 + 큐폴라 + 6각 장포신 + 머즐 브레이크!
                        float legOut = 0.65f + morphFrac * 0.50f;
                        float legH = 0.28f + morphFrac * 0.42f;
                        float siegeKick = atkPunch * 0.62f;
                        for (int sx = -1; sx <= 1; sx += 2)
                            for (int sz = -1; sz <= 1; sz += 2)
                            {
                                DrawBox(sx * r * legOut, legH * 0.5f, sz * r * 0.95f, 0.56f, legH, 0.56f, 0.32f, 0.36f, 0.42f);
                                DrawBox(sx * r * (legOut * 0.72f), legH * 0.72f, sz * r * 0.72f, 0.24f, 0.24f, 0.52f, 0.92f, 0.72f, 0.22f); // 유압 실린더
                            }
                        DrawBox(0f, 0.72f + morphFrac * 0.08f, -siegeKick * 0.25f, r * (1.45f + morphFrac * 0.30f), 0.92f, r * 1.72f, cr * 0.78f, cg * 0.78f, cb * 0.78f);
                        GlNative.glPushMatrix();
                        GlNative.glTranslatef(0f, 1.48f + morphFrac * 0.07f, -siegeKick * 0.35f);
                        GlNative.glRotatef(-atkPunch * 8f, 1f, 0f, 0f);
                        DrawBox(0f, 0f, 0f, r * 1.28f, 0.78f, r * 1.24f, cr, cg, cb);
                        DrawHexCylY(-r * 0.30f, 0.48f, -r * 0.22f, 0.28f, 0.24f, 0.34f, 0.38f, 0.44f); // 포탑 해치 큐폴라
                        float bLen = r * (1.48f + morphFrac * 0.68f);
                        DrawHexCylZ(0f, 0.22f, r * (0.95f + morphFrac * 0.30f) - siegeKick, 0.21f, bLen, 0.98f, 0.80f, 0.30f); // 6각 장포신!
                        DrawBox(0f, 0.22f, r * (0.95f + morphFrac * 0.30f) + bLen * 0.50f - siegeKick, 0.52f, 0.46f, 0.36f, 0.34f, 0.38f, 0.44f); // 머즐 브레이크!
                        GlNative.glPopMatrix();
                    }
                    else
                    {
                        float tankKick = atkPunch * 0.40f;
                        DrawBox(-r * 0.74f, 0.34f, 0f, r * 0.38f, 0.62f, r * 2.05f, 0.22f, 0.25f, 0.30f);
                        DrawBox(r * 0.74f, 0.34f, 0f, r * 0.38f, 0.62f, r * 2.05f, 0.22f, 0.25f, 0.30f);
                        DrawBox(0f, 0.62f + rumble, -r * 0.12f, r * 1.26f, 0.82f, r * 1.50f, cr * 0.76f, cg * 0.76f, cb * 0.76f);
                        DrawWedge(0f, 0.62f + rumble, r * 0.85f, r * 1.24f, 0.78f, r * 0.58f, cr * 0.84f, cg * 0.84f, cb * 0.84f); // 전면 경사 장갑!
                        DrawBox(0f, 1.36f + rumble, -r * 0.08f - tankKick * 0.3f, r * 1.04f, 0.66f, r * 1.12f, cr, cg, cb);
                        DrawHexCylY(-r * 0.26f, 1.78f + rumble, -r * 0.24f - tankKick * 0.3f, 0.24f, 0.22f, 0.34f, 0.38f, 0.44f);
                        DrawHexCylZ(0f, 1.40f + rumble, r * 0.96f - tankKick, 0.16f, r * 1.42f, 0.88f, 0.92f, 0.98f); // 6각 원통 포신
                    }
                    break;
                }

                case UnitKind.Goliath:
                {
                    float legSwing = walkSin * 26f;
                    for (int side = -1; side <= 1; side += 2)
                    {
                        GlNative.glPushMatrix();
                        GlNative.glTranslatef(side * r * 0.46f, 1.05f, 0f);
                        GlNative.glRotatef(side * legSwing, 1f, 0f, 0f);
                        DrawBox(0f, -0.32f, -0.08f, 0.34f, 0.66f, 0.40f, 0.34f, 0.38f, 0.44f); // 허벅지
                        DrawBox(0f, -0.82f, 0.10f, 0.38f, 0.54f, 0.52f, 0.24f, 0.28f, 0.34f);  // 역관절 발
                        GlNative.glPopMatrix();
                    }
                    GlNative.glPushMatrix();
                    GlNative.glTranslatef(0f, walkBob * 0.14f, -atkPunch * 0.22f);
                    GlNative.glRotatef(walkSin * 5f, 0f, 0f, 1f);
                    DrawBox(0f, 1.45f, 0f, r * 1.32f, 0.88f, r * 1.04f, cr, cg, cb);
                    DrawBox(0f, 1.56f, r * 0.52f, r * 0.72f, 0.36f, 0.16f, 0.30f, 0.88f, 1.0f); // 유리 콕핏 캐노피
                    DrawHexCylZ(-r * 0.74f, 1.40f, r * 0.58f - atkPunch * 0.22f, 0.11f, r * 1.05f, 0.82f, 0.86f, 0.92f); // 좌 기관포
                    DrawHexCylZ(r * 0.74f, 1.40f, r * 0.58f - atkPunch * 0.22f, 0.11f, r * 1.05f, 0.82f, 0.86f, 0.92f);  // 우 기관포
                    DrawBox(-r * 0.72f, 1.98f, -atkPunch * 0.25f, 0.44f, 0.52f, 0.68f, 0.95f, 0.35f, 0.25f);
                    DrawBox(r * 0.72f, 1.98f, -atkPunch * 0.25f, 0.44f, 0.52f, 0.68f, 0.95f, 0.35f, 0.25f);
                    GlNative.glPopMatrix();
                    break;
                }

                case UnitKind.Wraith:
                {
                    float bank = Clamp(-turnDiff * 1.6f, -30f, 30f) + (float)Math.Sin(_animTime * 2.2f + u.Id) * 4f;
                    GlNative.glPushMatrix();
                    GlNative.glRotatef(isMoving ? 10f : -atkPunch * 6f, 1f, 0f, 0f);
                    GlNative.glRotatef(bank, 0f, 0f, 1f);
                    DrawWedge(0f, 0.28f, r * 0.20f, r * 0.78f, 0.48f, r * 2.15f, cr, cg, cb); // 날렵한 기수
                    DrawBox(0f, 0.48f, r * 0.15f, r * 0.42f, 0.24f, r * 0.72f, 0.32f, 0.92f, 1.0f); // 유리 조종석
                    DrawBox(0f, 0.18f, -r * 0.28f, r * 2.48f, 0.14f, r * 0.92f, cr * 0.80f, cg * 0.80f, cb * 0.80f);
                    DrawWedge(0f, 0.55f, -r * 0.75f, 0.16f, 0.62f, r * 0.75f, cr * 0.90f, cg * 0.90f, cb * 0.90f); // 수직 꼬리날개!
                    DrawHexCylZ(-r * 0.28f, 0.22f, -r * 0.98f, 0.16f, 0.32f, 1.0f, 0.68f, 0.20f); // 쌍발 제트 노즐
                    DrawHexCylZ(r * 0.28f, 0.22f, -r * 0.98f, 0.16f, 0.32f, 1.0f, 0.68f, 0.20f);
                    GlNative.glPopMatrix();
                    break;
                }

                case UnitKind.Battlecruiser:
                {
                    GlNative.glPushMatrix();
                    GlNative.glRotatef((float)Math.Sin(_animTime * 1.4f + u.Id) * 3.5f, 0f, 0f, 1f);
                    DrawBox(0f, 0.50f, -r * 0.22f, r * 1.32f, 0.92f, r * 2.75f, cr * 0.80f, cg * 0.80f, cb * 0.80f); // 중앙 선체
                    DrawBox(0f, 1.15f, -r * 0.35f, r * 0.72f, 0.58f, r * 1.05f, cr, cg, cb);                         // 상단 함교 타워!
                    DrawBox(0f, 1.24f, r * 0.18f, r * 0.52f, 0.22f, 0.14f, 0.35f, 0.92f, 1.0f);                      // 함교 창
                    DrawBox(0f, 0.60f, r * 1.15f, r * 2.25f, 0.84f, r * 0.88f, cr, cg, cb);                          // 해머헤드 함수
                    DrawWedge(0f, 0.98f, r * 1.25f, r * 1.75f, 0.32f, r * 0.78f, Math.Min(1f, cr + 0.18f), Math.Min(1f, cg + 0.18f), Math.Min(1f, cb + 0.18f)); // 함수 경사 장갑
                    for (int side = -1; side <= 1; side += 2)
                    {
                        DrawBox(side * r * 1.08f, 0.45f, -r * 0.85f, r * 0.52f, 0.58f, r * 1.35f, cr * 0.72f, cg * 0.72f, cb * 0.72f); // 측면 엔진 나셀
                        DrawHexCylZ(side * r * 1.08f, 0.45f, -r * 1.60f, 0.28f, 0.36f, 0.32f, 0.88f, 1.0f); // 푸른 추진 노즐
                    }
                    float yPulse = 0.45f + 0.10f * (float)Math.Sin(_animTime * 5f + u.Id) + atkPunch * 0.22f;
                    DrawHexCylZ(0f, 0.55f, r * 1.66f, yPulse * 0.55f, 0.45f, 1.0f, 0.84f, 0.22f); // 발광 야마토 포구
                    GlNative.glPopMatrix();
                    break;
                }

                // ── 프로토스 유닛 (2배 디테일 + 임팩트 강화 근접 베기!) ──
                case UnitKind.Zealot:
                {
                    // 질럿: 도약 돌진 + 상체 비틀기 + 88° 쌍검 가위 교차 베기 + 블레이드 발광 연장!
                    float snap = atkPunch > 0f ? (float)Math.Pow(atkPunch, 0.72f) : 0f;
                    float slash = (float)Math.Sin(snap * Math.PI);
                    float twistDir = ((u.Id + (int)(_animTime * 2f)) & 1) == 0 ? 1f : -1f;
                    GlNative.glPushMatrix();
                    GlNative.glTranslatef(0f, walkBob * 0.20f + slash * 0.24f, slash * 0.82f);
                    GlNative.glRotatef(isMoving ? 12f : slash * 24f, 1f, 0f, 0f);
                    GlNative.glRotatef(slash * 36f * twistDir, 0f, 1f, 0f);
                    GlNative.glRotatef(walkSin * 9f, 0f, 0f, 1f);
                    DrawBox(-r * 0.28f, 0.28f, walkSin * 0.18f, r * 0.34f, 0.56f, r * 0.40f, 0.78f, 0.64f, 0.22f); // 좌 다리
                    DrawBox(r * 0.28f, 0.28f, -walkSin * 0.18f, r * 0.34f, 0.56f, r * 0.40f, 0.78f, 0.64f, 0.22f); // 우 다리
                    DrawBox(0f, 0.92f, 0f, r * 1.10f, 0.92f, r * 0.84f, 0.88f, 0.74f, 0.26f);                       // 황금 흉갑
                    DrawBox(0f, 1.02f, r * 0.42f, r * 0.34f, 0.34f, 0.12f, 0.30f + slash * 0.5f, 0.94f, 1.0f);      // 가슴 시안 코어
                    DrawBox(-r * 0.68f, 1.24f, 0f, r * 0.48f, 0.38f, r * 0.56f, 0.96f, 0.82f, 0.30f);               // 황금 견갑 좌
                    DrawBox(r * 0.68f, 1.24f, 0f, r * 0.48f, 0.38f, r * 0.56f, 0.96f, 0.82f, 0.30f);                // 황금 견갑 우
                    DrawBox(0f, 1.66f, 0f, r * 0.70f, 0.50f, r * 0.70f, cr, cg, cb);                                // 두건
                    DrawWedge(0f, 1.56f, -r * 0.46f, r * 0.38f, 0.68f, r * 0.38f, cr * 0.85f, cg * 0.85f, cb * 0.85f); // 신경삭
                    for (int side = -1; side <= 1; side += 2)
                    {
                        GlNative.glPushMatrix();
                        GlNative.glTranslatef(side * r * 0.70f, 0.92f, r * 0.25f);
                        GlNative.glRotatef(side * (-18f + slash * 88f), 0f, 1f, 0f);
                        GlNative.glRotatef(-slash * 42f, 1f, 0f, 0f);
                        DrawWedge(0f, 0f, r * (0.55f + slash * 0.32f), 0.15f + slash * 0.08f, 0.22f + slash * 0.10f, r * (1.22f + slash * 0.78f), 0.30f + slash * 0.55f, 0.96f, 1.0f);
                        GlNative.glPopMatrix();
                    }
                    GlNative.glPopMatrix();
                    break;
                }

                case UnitKind.Dragoon:
                {
                    float legA = walkSin * 0.22f;
                    float legB = -legA;
                    float bodyY = 0.88f + walkBob * 0.12f - atkPunch * 0.14f;
                    DrawBox(0f, bodyY, 0f, r * 1.48f, 0.76f, r * 1.48f, 0.88f, 0.74f, 0.24f);
                    DrawWedge(0f, bodyY + 0.45f, r * 0.42f, r * 1.15f, 0.36f, r * 0.72f, 0.96f, 0.82f, 0.30f); // 황금 외골격 아치
                    GlNative.glPushMatrix();
                    GlNative.glTranslatef(0f, bodyY + 0.48f, 0f);
                    GlNative.glRotatef(_animTime * 48f, 0f, 1f, 0f);
                    DrawOctahedron(r * (0.64f + atkPunch * 0.18f), cr, cg, cb);
                    GlNative.glPopMatrix();
                    // 4족 2단 관절 다리 (황금 허벅지 + 시안 발톱!)
                    float[] sxArr = { -1f, 1f, -1f, 1f };
                    float[] szArr = { 1f, 1f, -1f, -1f };
                    float[] lvArr = { legA, legB, legB, legA };
                    for (int k = 0; k < 4; k++)
                    {
                        float lx = sxArr[k] * r * 0.76f, lz = szArr[k] * r * 0.76f + lvArr[k];
                        DrawBox(lx * 0.85f, 0.72f + Math.Max(0f, lvArr[k]), lz * 0.85f, 0.34f, 0.40f, 0.34f, 0.88f, 0.74f, 0.24f);
                        DrawBox(lx * 1.06f, 0.32f + Math.Max(0f, lvArr[k]), lz * 1.06f, 0.26f, 0.64f, 0.26f, 0.32f, 0.90f, 1.0f);
                    }
                    break;
                }

                case UnitKind.HighTemplar:
                {
                    float floatY = 0.20f + (float)Math.Sin(_animTime * 3.4f + u.Id) * 0.12f;
                    GlNative.glPushMatrix();
                    GlNative.glTranslatef(0f, floatY, 0f);
                    GlNative.glRotatef(isMoving ? 10f : 0f, 1f, 0f, 0f);
                    DrawPyramid(0f, 0.22f, 0f, r * 1.28f, 1.88f, cr, cg, cb);
                    DrawBox(-r * 0.62f, 1.55f, 0f, r * 0.38f, 0.32f, r * 0.48f, 0.94f, 0.80f, 0.28f); // 황금 어깨 장식
                    DrawBox(r * 0.62f, 1.55f, 0f, r * 0.38f, 0.32f, r * 0.48f, 0.94f, 0.80f, 0.28f);
                    DrawBox(0f, 1.95f, -r * 0.22f, r * 1.10f, 0.55f, 0.18f, 0.96f, 0.84f, 0.32f);     // 등 칼라 아치
                    GlNative.glPushMatrix();
                    GlNative.glTranslatef(0f, 2.38f, 0f);
                    GlNative.glRotatef(_animTime * (u.Energy >= 750 ? 180f : 70f), 0f, 1f, 0f);
                    DrawOctahedron(0.38f + (u.Energy >= 750 ? 0.08f * (float)Math.Sin(_animTime * 8f) : 0f), 0.35f, 0.96f, 1.0f);
                    GlNative.glPopMatrix();
                    GlNative.glPopMatrix();
                    break;
                }

                case UnitKind.Archon:
                {
                    GlNative.glPushMatrix();
                    GlNative.glTranslatef(0f, 1.35f + (float)Math.Sin(_animTime * 4f + u.Id) * 0.18f, atkPunch * 0.35f);
                    GlNative.glRotatef(_animTime * 95f, 0f, 1f, 0f);
                    DrawOctahedron(r * (1.15f + atkPunch * 0.25f), 0.45f, 0.90f, 1.0f);
                    GlNative.glRotatef(-_animTime * 190f, 1f, 1f, 0f);
                    DrawOctahedron(r * 0.72f, 0.85f, 0.98f, 1.0f);
                    GlNative.glPopMatrix();
                    break;
                }

                case UnitKind.Reaver:
                {
                    float w0 = isMoving ? (float)Math.Sin(_animTime * 8.5f + u.Id) * 0.16f : breath * 0.04f;
                    float w1 = isMoving ? (float)Math.Sin(_animTime * 8.5f + u.Id - 1.1f) * 0.16f : -breath * 0.03f;
                    float w2 = isMoving ? (float)Math.Sin(_animTime * 8.5f + u.Id - 2.2f) * 0.16f : breath * 0.03f;
                    DrawBox(0f, 0.65f + Math.Max(0f, w0), 0.4f - atkPunch * 0.28f, r * 1.42f, 1.12f, r * 1.22f, 0.88f, 0.72f, 0.24f);
                    DrawWedge(0f, 1.15f + Math.Max(0f, w0), 0.45f - atkPunch * 0.28f, r * 1.10f, 0.42f, r * 1.05f, 0.96f, 0.84f, 0.34f); // 등갑 아치
                    DrawBox(0f, 0.58f + Math.Max(0f, w1), -0.65f, r * 1.18f, 0.95f, r * 1.15f, cr, cg, cb);
                    DrawBox(0f, 0.50f + Math.Max(0f, w2), -1.55f, r * 0.86f, 0.75f, r * 0.85f, 0.88f, 0.72f, 0.24f);
                    DrawHexCylZ(0f, 0.42f + Math.Max(0f, w0), 1.12f - atkPunch * 0.28f, 0.34f, 0.35f, 0.32f, 0.94f, 1.0f); // 스캐럽 발사구
                    break;
                }

                case UnitKind.Corsair:
                {
                    float bank = Clamp(-turnDiff * 1.8f, -32f, 32f);
                    GlNative.glPushMatrix();
                    GlNative.glRotatef(isMoving ? 12f : -atkPunch * 8f, 1f, 0f, 0f);
                    GlNative.glRotatef(bank, 0f, 0f, 1f);
                    DrawBox(0f, 0.25f, 0f, r * 2.15f, 0.32f, r * 0.78f, 0.88f, 0.74f, 0.26f);
                    DrawWedge(0f, 0.38f, r * 0.42f, r * 0.88f, 0.46f, r * 1.25f, cr, cg, cb);
                    DrawHexCylZ(0f, 0.26f, -r * 0.72f, 0.24f, 0.32f, 0.30f, 0.94f, 1.0f); // 블루 플라즈마 엔진
                    GlNative.glPopMatrix();
                    break;
                }

                case UnitKind.Carrier:
                {
                    GlNative.glPushMatrix();
                    GlNative.glRotatef((float)Math.Sin(_animTime * 1.6f + u.Id) * 4f, 0f, 0f, 1f);
                    DrawBox(0f, 0.55f, 0f, r * 1.58f, 1.02f, r * 2.65f, 0.90f, 0.76f, 0.26f);
                    DrawWedge(0f, 0.55f, r * 1.68f, r * 1.38f, 0.88f, r * 0.95f, 0.96f, 0.82f, 0.32f); // 유선형 함수!
                    DrawBox(0f, 1.16f, 0.15f, r * 0.96f, 0.44f, r * 2.05f, cr, cg, cb);
                    DrawBox(-r * 0.82f, 0.55f, 0.1f, 0.14f, 0.26f, r * 1.85f, 0.30f, 0.94f, 1.0f); // 좌 인터셉터 격납 슬릿
                    DrawBox(r * 0.82f, 0.55f, 0.1f, 0.14f, 0.26f, r * 1.85f, 0.30f, 0.94f, 1.0f);  // 우 인터셉터 격납 슬릿
                    DrawHexCylZ(0f, 0.52f, -r * 1.45f, 0.42f, 0.38f, 0.30f, 0.94f, 1.0f);          // 대형 블루 엔진
                    GlNative.glPopMatrix();
                    break;
                }

                case UnitKind.Interceptor:
                {
                    GlNative.glPushMatrix();
                    GlNative.glRotatef(Clamp(-turnDiff * 2.0f, -45f, 45f), 0f, 0f, 1f);
                    GlNative.glRotatef(18f, 1f, 0f, 0f);
                    DrawPyramid(0f, 0f, 0f, 0.65f, 0.55f, 1.0f, 0.90f, 0.35f);
                    GlNative.glPopMatrix();
                    break;
                }

                // ── 저그 유닛 (2배 디테일: 등뼈 가시열 · 4족 발톱 · 분할 갑각 · 2단 꺾임 박쥐 날개!) ──
                case UnitKind.Zergling:
                {
                    float hop = isMoving ? Math.Abs((float)Math.Sin(_animTime * 16.5f + u.Id)) * 0.34f : 0f;
                    float lunge = (float)Math.Sin(atkPunch * Math.PI);
                    GlNative.glPushMatrix();
                    GlNative.glTranslatef(0f, hop + lunge * 0.50f, lunge * 0.68f);
                    GlNative.glRotatef(isMoving ? (float)Math.Sin(_animTime * 16.5f + u.Id) * 12f : lunge * 42f, 1f, 0f, 0f);
                    DrawBox(0f, 0.42f, 0f, r * 1.12f, 0.58f, r * 1.72f, cr, cg, cb);
                    DrawWedge(-r * 0.62f, 0.62f, -r * 0.15f, 0.18f, 0.42f, r * 0.95f, 0.88f, 0.48f, 0.56f); // 발업 날개 좌
                    DrawWedge(r * 0.62f, 0.62f, -r * 0.15f, 0.18f, 0.42f, r * 0.95f, 0.88f, 0.48f, 0.56f);  // 발업 날개 우
                    DrawPyramid(0f, 0.68f, r * 0.42f + lunge * 0.4f, r * 0.82f, 0.55f, 0.78f, 0.35f, 0.48f);
                    DrawPyramid(0f, 0.68f, -r * 0.45f, r * 0.45f, 0.45f, 0.92f, 0.85f, 0.68f); // 등뼈 돌기
                    GlNative.glPopMatrix();
                    break;
                }

                case UnitKind.Hydralisk:
                {
                    float slither = isMoving ? (float)Math.Sin(_animTime * 11f + u.Id) * 14f : breath * 3f;
                    float whip = (float)Math.Sin(atkPunch * Math.PI) * 24f;
                    GlNative.glPushMatrix();
                    GlNative.glRotatef(slither, 0f, 1f, 0f);
                    DrawBox(0f, 0.38f, -0.25f, r * 1.12f, 0.62f, r * 1.48f, cr * 0.82f, cg * 0.82f, cb * 0.82f);
                    DrawWedge(0f, 0.32f, -r * 1.15f, r * 0.65f, 0.45f, r * 0.95f, cr * 0.70f, cg * 0.70f, cb * 0.70f); // 뱀 꼬리!
                    GlNative.glPushMatrix();
                    GlNative.glTranslatef(0f, 0.72f, 0.15f);
                    GlNative.glRotatef(whip, 1f, 0f, 0f);
                    DrawBox(0f, 0.40f, 0.05f, r * 0.86f, 1.12f, r * 0.74f, cr, cg, cb);
                    DrawBox(-r * 0.58f, 0.58f, 0.10f, 0.24f, 0.72f, 0.42f, 0.90f, 0.84f, 0.66f); // 좌 뼈갑각 어깨
                    DrawBox(r * 0.58f, 0.58f, 0.10f, 0.24f, 0.72f, 0.42f, 0.90f, 0.84f, 0.66f);  // 우 뼈갑각 어깨
                    DrawPyramid(0f, 0.96f, 0.12f, r * 0.96f, 0.62f, 0.45f, 0.94f, 0.32f);        // 두개골 크레스트
                    GlNative.glPopMatrix();
                    GlNative.glPopMatrix();
                    break;
                }

                case UnitKind.Lurker:
                {
                    float digShake = u.MorphTicksLeft > 0 ? (float)Math.Sin(_animTime * 36f) * 0.10f : 0f;
                    if (morphFrac > 0.55f)
                    {
                        float pulse = 1f + atkPunch * 0.20f;
                        GlNative.glPushMatrix();
                        GlNative.glTranslatef(digShake, 0f, 0f);
                        GlNative.glScalef(pulse, 0.7f + 0.3f * morphFrac + atkPunch * 0.25f, pulse);
                        DrawPyramid(0f, 0f, 0f, r * 1.85f, 0.65f, 0.42f, 0.30f, 0.22f);
                        DrawPyramid(0f, 0.25f, 0f, r * 0.95f, 0.65f, cr, cg, cb);
                        GlNative.glPopMatrix();
                    }
                    else
                    {
                        float sinkY = -morphFrac * 0.85f;
                        GlNative.glPushMatrix();
                        GlNative.glTranslatef(digShake, walkBob * 0.15f + sinkY, 0f);
                        GlNative.glRotatef(walkSin * 9f, 0f, 0f, 1f);
                        DrawBox(0f, 0.55f, 0f, r * 1.65f, 0.82f, r * 1.65f, cr, cg, cb);
                        DrawPyramid(0f, 0.95f, 0f, r * 1.38f, 0.85f, 0.52f, 0.28f, 0.42f);
                        for (int sx = -1; sx <= 1; sx += 2)
                            for (int sz = -1; sz <= 1; sz += 2)
                                DrawPyramid(sx * r * 0.68f, 0.35f, sz * r * 0.68f, 0.42f, 0.65f, 0.88f, 0.76f, 0.62f); // 4각 뼈가시
                        GlNative.glPopMatrix();
                    }
                    break;
                }

                case UnitKind.Ultralisk:
                {
                    float chop = (float)Math.Sin(atkPunch * Math.PI);
                    GlNative.glPushMatrix();
                    GlNative.glTranslatef(0f, walkBob * 0.22f + chop * 0.25f, chop * 0.58f);
                    GlNative.glRotatef(chop * 18f, 1f, 0f, 0f);
                    GlNative.glRotatef(walkSin * 6f, 0f, 0f, 1f);
                    for (int sx = -1; sx <= 1; sx += 2)
                        for (int sz = -1; sz <= 1; sz += 2)
                            DrawBox(sx * r * 0.72f, 0.42f, sz * r * 0.72f, 0.52f, 0.84f, 0.52f, cr * 0.72f, cg * 0.72f, cb * 0.72f); // 4족 육중한 발굽
                    DrawBox(0f, 1.12f, 0f, r * 1.65f, 1.48f, r * 2.15f, cr, cg, cb);
                    DrawWedge(0f, 1.98f, r * 0.35f, r * 1.42f, 0.48f, r * 1.15f, 0.68f, 0.34f, 0.26f);  // 3단 등갑 갑각 전방
                    DrawWedge(0f, 1.90f, -r * 0.65f, r * 1.25f, 0.42f, r * 0.95f, 0.58f, 0.28f, 0.22f); // 3단 등갑 갑각 후방
                    for (int side = -1; side <= 1; side += 2)
                    {
                        GlNative.glPushMatrix();
                        GlNative.glTranslatef(side * r * 0.88f, 0.90f, r * 0.68f);
                        GlNative.glRotatef(side * (-12f + chop * 62f), 0f, 1f, 0f);
                        DrawWedge(0f, 0f, r * 0.68f, 0.36f, 0.54f, r * (1.55f + chop * 0.35f), 0.96f, 0.93f, 0.78f); // 거대 카이저 블레이드 강타!
                        GlNative.glPopMatrix();
                    }
                    GlNative.glPopMatrix();
                    break;
                }

                case UnitKind.Defiler:
                {
                    float sac = 0.45f + breath * 0.08f + (u.Energy >= 1000 ? 0.06f : 0f);
                    GlNative.glPushMatrix();
                    GlNative.glTranslatef(0f, walkBob * 0.14f, 0f);
                    GlNative.glRotatef(walkSin * 8f, 0f, 0f, 1f);
                    DrawBox(0f, 0.55f, 0f, r * 1.45f, 0.95f, r * 1.65f, cr, cg, cb);
                    GlNative.glPushMatrix();
                    GlNative.glTranslatef(0f, 1.05f, -0.15f);
                    GlNative.glRotatef(_animTime * 55f, 0f, 1f, 0f);
                    DrawOctahedron(sac, 0.45f, 0.98f, 0.22f);
                    GlNative.glPopMatrix();
                    GlNative.glPopMatrix();
                    break;
                }

                case UnitKind.Mutalisk:
                {
                    // 뮤탈리스크: 2단 관절 꺾임 박쥐 날개 + 꼬리 마디!
                    float flapDeg = (float)Math.Sin(_animTime * (isMoving ? 14f : 9.5f) + u.Id) * 32f;
                    DrawBox(0f, 0.32f, atkPunch * 0.22f, r * 0.82f, 0.52f, r * 1.75f, cr, cg, cb);
                    DrawWedge(0f, 0.24f, -r * 1.15f, r * 0.45f, 0.35f, r * 0.85f, cr * 0.75f, cg * 0.75f, cb * 0.75f); // 꼬리
                    for (int side = -1; side <= 1; side += 2)
                    {
                        GlNative.glPushMatrix();
                        GlNative.glTranslatef(side * r * 0.42f, 0.36f, 0f);
                        GlNative.glRotatef(-side * flapDeg, 0f, 0f, 1f);
                        DrawBox(side * r * 0.48f, 0f, 0f, r * 0.96f, 0.16f, r * 0.92f, cr * 0.85f, cg * 0.75f, cb * 0.90f); // 안쪽 날개
                        GlNative.glTranslatef(side * r * 0.92f, 0f, 0f);
                        GlNative.glRotatef(-side * flapDeg * 0.65f, 0f, 0f, 1f);
                        DrawWedge(side * r * 0.45f, 0f, -r * 0.12f, r * 0.92f, 0.14f, r * 0.78f, cr * 0.72f, cg * 0.62f, cb * 0.82f); // 바깥쪽 날개 끝!
                        GlNative.glPopMatrix();
                    }
                    break;
                }

                case UnitKind.Guardian:
                {
                    float gPulse = 1f + breath * 0.06f + atkPunch * 0.12f;
                    GlNative.glPushMatrix();
                    GlNative.glScalef(gPulse, 1f / (0.6f + 0.4f * gPulse), gPulse);
                    DrawBox(0f, 0.45f, 0f, r * 2.15f, 0.72f, r * 1.75f, cr, cg, cb);
                    DrawPyramid(0f, 0.80f, 0f, r * 1.62f, 0.85f, 0.82f, 0.28f, 0.32f);
                    DrawBox(-r * 1.18f, 0.38f, -r * 0.15f, r * 0.65f, 0.28f, r * 1.15f, cr * 0.78f, cg * 0.78f, cb * 0.78f); // 측면 갑각 지느러미
                    DrawBox(r * 1.18f, 0.38f, -r * 0.15f, r * 0.65f, 0.28f, r * 1.15f, cr * 0.78f, cg * 0.78f, cb * 0.78f);
                    DrawHexCylZ(0f, 0.42f, r * 0.98f, 0.24f, 0.35f, 0.45f, 0.98f, 0.24f); // 산성 포자 구강
                    GlNative.glPopMatrix();
                    break;
                }

                case UnitKind.Scourge:
                {
                    float buzz = (float)Math.Sin(_animTime * 24f + u.Id) * 22f;
                    GlNative.glPushMatrix();
                    GlNative.glRotatef(buzz, 0f, 0f, 1f);
                    DrawPyramid(0f, 0f, 0f, r * 1.45f, 0.75f, 1.0f, 0.38f, 0.62f);
                    GlNative.glPopMatrix();
                    break;
                }

                case UnitKind.SpiderMine:
                {
                    float blink = 0.55f + 0.45f * (float)Math.Sin(_animTime * 10f + u.Id);
                    GlNative.glPushMatrix();
                    GlNative.glTranslatef(0f, walkBob * 0.22f, 0f);
                    DrawPyramid(0f, 0f, 0f, 0.75f, 0.55f, 0.35f, 0.38f, 0.44f);
                    DrawBox(0f, 0.55f, 0f, 0.24f, 0.24f, 0.24f, 1.0f, 0.20f + blink * 0.45f, 0.08f);
                    GlNative.glPopMatrix();
                    break;
                }

                // ── 신규 9종 스타크래프트 유닛 + 브루들링 3D 모델 & 애니메이션 ──
                case UnitKind.Ghost:
                {
                    float kick = atkPunch * 0.32f;
                    GlNative.glPushMatrix();
                    GlNative.glTranslatef(0f, walkBob * 0.16f, -kick * 0.25f);
                    GlNative.glRotatef(walkSin * 6f, 0f, 0f, 1f);
                    DrawBox(0f, 0.72f, 0f, r * 0.95f, 1.35f, r * 0.80f, 0.26f, 0.30f, 0.38f);
                    DrawBox(0f, 1.62f, 0f, r * 0.65f, 0.50f, r * 0.65f, cr, cg, cb);
                    DrawBox(0f, 1.64f, r * 0.36f, r * 0.46f, 0.14f, 0.10f, 1.0f, 0.20f, 0.20f); // 적색 고글
                    DrawBox(r * 0.42f, 0.98f, r * 0.85f - kick, 0.12f, 0.14f, r * 1.95f, 0.86f, 0.90f, 0.96f); // 저격소총
                    GlNative.glPopMatrix();
                    break;
                }

                case UnitKind.Valkyrie:
                {
                    float bank = Clamp(-turnDiff * 1.4f, -26f, 26f);
                    GlNative.glPushMatrix();
                    GlNative.glRotatef(isMoving ? 8f : -atkPunch * 7f, 1f, 0f, 0f);
                    GlNative.glRotatef(bank, 0f, 0f, 1f);
                    DrawBox(0f, 0.38f, 0f, r * 1.05f, 0.62f, r * 2.25f, cr, cg, cb);
                    DrawBox(-r * 1.15f, 0.32f, -r * 0.10f, r * 1.35f, 0.22f, r * 1.15f, cr * 0.78f, cg * 0.78f, cb * 0.78f);
                    DrawBox(r * 1.15f, 0.32f, -r * 0.10f, r * 1.35f, 0.22f, r * 1.15f, cr * 0.78f, cg * 0.78f, cb * 0.78f);
                    DrawBox(-r * 0.95f, 0.62f, r * 0.35f - atkPunch * 0.25f, 0.42f, 0.42f, 0.78f, 1.0f, 0.48f, 0.18f); // 할로 로켓포드
                    DrawBox(r * 0.95f, 0.62f, r * 0.35f - atkPunch * 0.25f, 0.42f, 0.42f, 0.78f, 1.0f, 0.48f, 0.18f);
                    GlNative.glPopMatrix();
                    break;
                }

                case UnitKind.ScienceVessel:
                {
                    GlNative.glPushMatrix();
                    GlNative.glTranslatef(0f, breath * 0.14f, 0f);
                    DrawBox(0f, 0.42f, 0f, r * 2.15f, 0.50f, r * 2.15f, cr * 0.80f, cg * 0.80f, cb * 0.80f); // 원반 선체
                    DrawBox(0f, 0.85f, 0f, r * 1.15f, 0.45f, r * 1.15f, cr, cg, cb);
                    GlNative.glPushMatrix();
                    GlNative.glTranslatef(0f, 1.32f, 0f);
                    GlNative.glRotatef(_animTime * 110f, 0f, 1f, 0f);
                    DrawBox(0f, 0f, 0f, r * 1.30f, 0.16f, 0.26f, 0.38f, 0.98f, 0.72f); // 회전 레이더
                    DrawOctahedron(0.36f, 0.38f, 1.0f, 0.72f);
                    GlNative.glPopMatrix();
                    GlNative.glPopMatrix();
                    break;
                }

                case UnitKind.Scout:
                {
                    float bank = Clamp(-turnDiff * 1.7f, -32f, 32f);
                    GlNative.glPushMatrix();
                    GlNative.glRotatef(isMoving ? 10f : -atkPunch * 7f, 1f, 0f, 0f);
                    GlNative.glRotatef(bank, 0f, 0f, 1f);
                    DrawBox(0f, 0.30f, 0f, r * 0.82f, 0.44f, r * 2.35f, 0.92f, 0.76f, 0.26f);
                    DrawBox(-r * 0.88f, 0.24f, -r * 0.32f, r * 1.10f, 0.22f, r * 1.10f, cr, cg, cb);
                    DrawBox(r * 0.88f, 0.24f, -r * 0.32f, r * 1.10f, 0.22f, r * 1.10f, cr, cg, cb);
                    DrawBox(0f, 0.56f, r * 0.35f, 0.36f, 0.24f, 0.55f, 0.32f, 0.92f, 1.0f);
                    GlNative.glPopMatrix();
                    break;
                }

                case UnitKind.DarkArchon:
                {
                    GlNative.glPushMatrix();
                    GlNative.glTranslatef(0f, 1.35f + (float)Math.Sin(_animTime * 4.5f + u.Id) * 0.18f, 0f);
                    GlNative.glRotatef(_animTime * 110f, 0f, 1f, 0f);
                    DrawOctahedron(r * 1.12f, 0.96f, 0.18f, 0.32f);
                    GlNative.glRotatef(-_animTime * 210f, 1f, 0.7f, 0.3f);
                    DrawOctahedron(r * 0.72f, 0.72f, 0.18f, 0.98f);
                    GlNative.glPopMatrix();
                    break;
                }

                case UnitKind.Arbiter:
                {
                    GlNative.glPushMatrix();
                    GlNative.glRotatef((float)Math.Sin(_animTime * 1.8f + u.Id) * 5f, 0f, 0f, 1f);
                    DrawBox(0f, 0.42f, r * 0.30f, r * 2.35f, 0.36f, r * 0.95f, 0.92f, 0.78f, 0.26f); // 초승달 날개
                    DrawBox(0f, 0.52f, -r * 0.35f, r * 0.95f, 0.55f, r * 1.65f, cr, cg, cb);
                    GlNative.glPushMatrix();
                    GlNative.glTranslatef(0f, 0.95f, 0.15f);
                    GlNative.glRotatef(_animTime * 85f, 0f, 1f, 0f);
                    DrawOctahedron(0.48f, 0.36f, 0.96f, 1.0f);
                    GlNative.glPopMatrix();
                    GlNative.glPopMatrix();
                    break;
                }

                case UnitKind.Devourer:
                {
                    float dPulse = 1f + breath * 0.06f + atkPunch * 0.14f;
                    GlNative.glPushMatrix();
                    GlNative.glScalef(dPulse, 1f / (0.65f + 0.35f * dPulse), dPulse);
                    DrawBox(0f, 0.45f, 0f, r * 1.85f, 0.85f, r * 2.05f, 0.48f, 0.24f, 0.76f);
                    DrawPyramid(0f, 0.85f, 0.2f, r * 1.35f, 0.80f, cr, cg, cb);
                    DrawBox(0f, 0.48f, r * 1.10f, 0.46f, 0.42f, 0.50f, 0.55f, 0.98f, 0.25f); // 산성 포자 구강
                    GlNative.glPopMatrix();
                    break;
                }

                case UnitKind.Queen:
                {
                    float qFlap = (float)Math.Sin(_animTime * 16f + u.Id) * 28f;
                    DrawBox(0f, 0.35f, 0f, r * 0.78f, 0.52f, r * 2.15f, cr, cg, cb);
                    GlNative.glPushMatrix();
                    GlNative.glTranslatef(-r * 0.38f, 0.42f, 0.1f);
                    GlNative.glRotatef(qFlap, 0f, 0f, 1f);
                    DrawBox(-r * 0.72f, 0f, 0f, r * 1.45f, 0.10f, r * 0.85f, 0.86f, 0.42f, 0.96f);
                    GlNative.glPopMatrix();
                    GlNative.glPushMatrix();
                    GlNative.glTranslatef(r * 0.38f, 0.42f, 0.1f);
                    GlNative.glRotatef(-qFlap, 0f, 0f, 1f);
                    DrawBox(r * 0.72f, 0f, 0f, r * 1.45f, 0.10f, r * 0.85f, 0.86f, 0.42f, 0.96f);
                    GlNative.glPopMatrix();
                    break;
                }

                case UnitKind.InfestedTerran:
                {
                    float glow = 0.55f + 0.45f * (float)Math.Sin(_animTime * 12f + u.Id);
                    GlNative.glPushMatrix();
                    GlNative.glTranslatef(0f, walkBob * 0.22f, 0f);
                    GlNative.glRotatef(isMoving ? 14f : 0f, 1f, 0f, 0f);
                    DrawBox(0f, 0.72f, 0f, r * 1.20f, 1.30f, r * 1.00f, 0.48f, 0.24f, 0.28f);
                    DrawBox(0f, 1.55f, 0.12f, r * 0.72f, 0.50f, r * 0.72f, cr, cg, cb);
                    DrawOctahedron(0.42f + glow * 0.12f, 1.0f, 0.25f + glow * 0.45f, 0.12f); // 폭발 생체 낭
                    GlNative.glPopMatrix();
                    break;
                }

                case UnitKind.Broodling:
                {
                    float bHop = isMoving ? Math.Abs((float)Math.Sin(_animTime * 20f + u.Id)) * 0.30f : 0f;
                    GlNative.glPushMatrix();
                    GlNative.glTranslatef(0f, bHop, 0f);
                    DrawBox(0f, 0.30f, 0f, r * 1.15f, 0.42f, r * 1.65f, 0.56f, 0.88f, 0.26f);
                    DrawPyramid(0f, 0.45f, r * 0.35f, r * 0.75f, 0.38f, cr, cg, cb);
                    GlNative.glPopMatrix();
                    break;
                }

                case UnitKind.DarkTemplar:
                {
                    // 다크템플러: 낮은 그림자 돌진 + 110° 전신 회전 수평 처형 베기 + 거대 발광 워프 낫!
                    float snap = atkPunch > 0f ? (float)Math.Pow(atkPunch, 0.68f) : 0f;
                    float slash = (float)Math.Sin(snap * Math.PI);
                    float swingAngle = atkPunch > 0.01f ? (-52f + (1f - atkPunch) * 115f) : 0f;
                    GlNative.glPushMatrix();
                    GlNative.glTranslatef(0f, walkBob * 0.18f - slash * 0.14f, slash * 0.92f);
                    GlNative.glRotatef(slash * 18f, 1f, 0f, 0f);
                    GlNative.glRotatef(swingAngle, 0f, 1f, 0f);
                    DrawBox(0f, 0.78f, 0f, r * 1.05f, 1.35f, r * 0.95f, 0.16f, 0.20f, 0.28f); // 암흑 망토
                    DrawWedge(0f, 0.72f, -r * 0.52f, r * 0.95f, 1.15f, r * 0.45f, 0.12f, 0.15f, 0.22f); // 펄럭이는 망토 자락
                    DrawPyramid(0f, 1.35f, 0f, r * 0.88f, 0.58f, cr, cg, cb);                 // 두건
                    GlNative.glPushMatrix();
                    GlNative.glTranslatef(r * 0.58f, 0.92f, 0.25f);
                    GlNative.glRotatef(-65f + (1f - atkPunch) * 185f, 0f, 1f, 0f);
                    DrawWedge(0f, 0f, r * (0.95f + slash * 0.35f), 0.16f + slash * 0.10f, 0.20f + slash * 0.08f, r * (2.25f + slash * 0.75f), 0.25f + slash * 0.55f, 1.0f, 0.78f); // 거대 워프 낫!
                    GlNative.glPopMatrix();
                    GlNative.glPopMatrix();
                    break;
                }

                case UnitKind.Observer:
                {
                    GlNative.glPushMatrix();
                    GlNative.glRotatef(_animTime * 55f, 0f, 1f, 0f);
                    DrawBox(0f, 0.30f, 0f, r * 1.75f, 0.36f, r * 1.75f, 0.82f, 0.72f, 0.28f);
                    DrawPyramid(0f, 0.48f, 0f, r * 1.15f, 0.45f, cr, cg, cb);
                    GlNative.glTranslatef(0f, 0.25f, r * 0.70f);
                    DrawOctahedron(0.28f, 0.28f, 0.96f, 1.0f); // 디텍터 스캐너 렌즈
                    GlNative.glPopMatrix();
                    break;
                }

                case UnitKind.Overlord:
                {
                    float oPulse = 1f + breath * 0.055f;
                    GlNative.glPushMatrix();
                    GlNative.glScalef(oPulse, 1f / (0.65f + 0.35f * oPulse), oPulse);
                    DrawBox(0f, 0.75f, 0f, r * 1.95f, 1.25f, r * 2.15f, 0.56f, 0.34f, 0.24f); // 거대 유기체 기낭
                    DrawPyramid(0f, 1.35f, 0f, r * 1.45f, 0.65f, cr, cg, cb);
                    // 아래 촉수 + 디텍터 발광 눈
                    float sw = (float)Math.Sin(_animTime * 4.5f + u.Id) * 14f;
                    GlNative.glPushMatrix();
                    GlNative.glRotatef(sw, 1f, 0f, 0f);
                    DrawBox(-r * 0.48f, -0.35f, 0.15f, 0.22f, 0.95f, 0.22f, 0.46f, 0.26f, 0.32f);
                    DrawBox(r * 0.48f, -0.35f, 0.15f, 0.22f, 0.95f, 0.22f, 0.46f, 0.26f, 0.32f);
                    DrawBox(0f, -0.45f, -0.25f, 0.22f, 1.05f, 0.22f, 0.46f, 0.26f, 0.32f);
                    GlNative.glPopMatrix();
                    DrawBox(0f, 0.55f, r * 1.05f, 0.55f, 0.32f, 0.35f, 0.98f, 0.88f, 0.26f); // 디텍터 감각안
                    GlNative.glPopMatrix();
                    break;
                }

                default:
                    DrawBox(0f, 0.75f + walkBob * 0.15f, 0f, r * 1.2f, 1.4f, r * 1.2f, cr, cg, cb);
                    break;
            }

            _primitiveAlpha = 1f;
            GlNative.glPopMatrix();
        }

        // ── 제로 이미지 3D HUD 아이콘: 전장과 동일한 프로시저럴 메시 + 베벨 셰이더를 소형 뷰포트에 직접 렌더 ──
        private readonly PlaytestRtsSystem.UnitState _hudDummyUnit = new PlaytestRtsSystem.UnitState();
        private static readonly float[] HudIconLightPos = { 18f, 38f, 22f, 0f };

        private void DrawHud3DIcons(PlaytestRtsSystem rts, int viewW, int viewH, int layer)
        {
            var slots = _hudRenderer.IconSlots3D;
            bool any = false;
            for (int i = 0; i < slots.Count; i++) { if (slots[i].Layer == layer) { any = true; break; } }
            if (!any) return;

            const float ex = 0f, ey = 2.7f, ez = 4.9f;
            var proj = GlMat4.Perspective(30f, 1f, 0.5f, 60f);
            var view = GlMat4.LookAt(ex, ey, ez, 0f, 0f, 0f, 0f, 1f, 0f);
            GlMat4 invView = default;
            bool shader = MiniatureShaderEnabled && _miniShader.IsSupported && view.TryInvert(out invView);

            GlNative.glEnable(GlNative.GL_SCISSOR_TEST);
            GlNative.glEnable(GlNative.GL_DEPTH_TEST);
            GlNative.glDepthMask(true);
            GlNative.glMatrixMode(GlNative.GL_PROJECTION);
            GlNative.glLoadMatrixf(proj.M);
            GlNative.glMatrixMode(GlNative.GL_MODELVIEW);
            GlNative.glLoadMatrixf(view.M);
            GlNative.glEnable(GlNative.GL_LIGHTING);
            GlNative.glEnable(GlNative.GL_LIGHT0);
            GlNative.glLightfv(GlNative.GL_LIGHT0, GlNative.GL_POSITION, HudIconLightPos);
            if (shader)
                _miniShader.BeginWorldShader(invView, ex, ey, ez, _animTime, rimBoost: 1.0f, useShadow: false);

            for (int i = 0; i < slots.Count; i++)
            {
                var slot = slots[i];
                if (slot.Layer != layer) continue;
                if (slot.Kind == Hud3DIconKind.Unit && rts == null) continue;

                // 호버/드래그 시 뷰포트 자체를 1.35배 키워 모델이 잘림 없이 커짐!
                float szF = slot.SizePx * (slot.Highlighted ? 1.35f : 1f);
                int sz = Math.Max(8, (int)Math.Round(szF));
                int vx = (int)Math.Round(slot.CenterX - sz * 0.5f);
                int vy = viewH - (int)Math.Round(slot.CenterY + sz * 0.5f); // OpenGL 뷰포트 Y는 아래→위
                GlNative.glViewport(vx, vy, sz, sz);
                GlNative.glScissor(vx, vy, sz, sz);
                GlNative.glClear(GlNative.GL_DEPTH_BUFFER_BIT);

                GlNative.glLoadMatrixf(view.M);
                GlNative.glPushMatrix();
                _primitiveAlpha = 1f;

                if (slot.Kind == Hud3DIconKind.Mineral)
                {
                    // 미네랄: 전장 수정 클러스터와 동일한 3피라미드 (천천히 회전)
                    GlNative.glScalef(0.74f, 0.74f, 0.74f);
                    GlNative.glRotatef(_animTime * 38f, 0f, 1f, 0f);
                    GlNative.glTranslatef(0f, -1.22f, 0f);
                    float pulse = 0.08f * (float)Math.Sin(_animTime * 3.0f);
                    float mr = Math.Min(1f, 0.16f + pulse), mg = Math.Min(1f, 0.80f + pulse), mb = 1.0f;
                    DrawPyramid(0f, 0f, 0f, 1.35f, 2.55f, mr, mg, mb);
                    DrawPyramid(-0.68f, 0f, 0.45f, 0.88f, 1.65f, mr * 0.85f, mg * 0.92f, Math.Min(1f, mb + 0.1f));
                    DrawPyramid(0.65f, 0f, -0.40f, 0.92f, 1.85f, Math.Min(1f, mr + 0.12f), Math.Min(1f, mg + 0.12f), mb);
                }
                else if (slot.Kind == Hud3DIconKind.Gas)
                {
                    // 가스: 전장 베스핀 기단 + 부유 에메랄드 코어
                    float pulse = 0.08f * (float)Math.Sin(_animTime * 3.0f);
                    float gr = Math.Min(1f, 0.14f + pulse * 0.5f), gg = Math.Min(1f, 0.94f + pulse), gb = Math.Min(1f, 0.42f + pulse * 0.5f);
                    GlNative.glScalef(0.62f, 0.62f, 0.62f);
                    GlNative.glRotatef(-28f + (float)Math.Sin(_animTime * 0.9f) * 10f, 0f, 1f, 0f);
                    GlNative.glTranslatef(0f, -1.45f, 0f);
                    DrawBox(0f, 0.32f, 0f, 2.25f, 0.64f, 2.25f, 0.20f, 0.24f, 0.28f);
                    DrawBox(0f, 0.78f, 0f, 1.45f, 0.40f, 1.45f, gr * 0.55f, gg * 0.55f, gb * 0.55f);
                    GlNative.glTranslatef(0f, 1.95f + (float)Math.Sin(_animTime * 3.5f) * 0.14f, 0f);
                    GlNative.glRotatef(_animTime * 65f, 0f, 1f, 0f);
                    DrawOctahedron(0.85f, gr, gg, gb);
                }
                else
                {
                    PlaytestRtsSystem.UnitState live = slot.SourceUnitId > 0 ? rts.FindUnit(slot.SourceUnitId) : null;
                    var k = live != null ? live.Kind : slot.UnitKind;
                    bool isBldg = PlaytestRtsSystem.IsBuilding(k);
                    bool hasSpec = StarCraftSpecs.HasCombatSpec(k);
                    var d = _hudDummyUnit;
                    d.Kind = k;
                    d.OwnerId = live != null ? live.OwnerId : slot.OwnerId;
                    d.Id = live != null ? live.Id : (1 + (int)k);
                    d.RadiusMm = live != null ? live.RadiusMm : PlaytestRtsSystem.GetUnitRadiusMm(k);
                    d.IsFlying = live != null ? live.IsFlying : (hasSpec && StarCraftSpecs.GetSpec(k).IsFlying);
                    d.IsSieged = live != null && live.IsSieged;
                    d.IsBurrowed = live != null && live.IsBurrowed;
                    d.MorphTicksLeft = live != null ? live.MorphTicksLeft : 0;
                    d.IsUnderConstruction = live != null ? live.IsUnderConstruction : slot.UnderConstruction;
                    d.BuildProgress = live != null ? live.BuildProgress : (int)Math.Round(Clamp(slot.Build01, 0.08f, 1f) * 100f);
                    d.BuildTotalTicks = live != null ? live.BuildTotalTicks : 100;

                    float r = d.RadiusMm / 1000f;
                    float extent = isBldg ? Math.Max(r * 2.55f, 3.2f) : Math.Max(r * 2.3f, 1.8f);
                    float scale = (isBldg ? 2.55f : 2.25f) / extent;
                    float yaw = slot.Highlighted
                        ? _animTime * 140f
                        : (slot.Turntable
                            ? _animTime * 52f
                            : -30f + (float)Math.Sin(_animTime * 1.3f + d.Id) * 14f);
                    float yOff = isBldg ? (k == UnitKind.Base ? -1.70f : -1.35f) : -0.78f;

                    GlNative.glScalef(scale, scale, scale);
                    GlNative.glRotatef(yaw, 0f, 1f, 0f);
                    GlNative.glTranslatef(0f, yOff, 0f);

                    if (d.IsUnderConstruction || slot.Ghost)
                    {
                        if (shader) _miniShader.PauseWorldShader();
                        GlNative.glDisable(GlNative.GL_LIGHTING);
                        float fullH = k == UnitKind.Base ? 4.2f : (k == UnitKind.Factory ? 3.3f : 2.9f);
                        DrawWireBox(0f, fullH * 0.5f, 0f, r * 2.0f, fullH, r * 2.0f, 0.28f, 0.88f, 1.0f, slot.Ghost ? 0.78f : 0.65f);
                        GlNative.glEnable(GlNative.GL_LIGHTING);
                        if (shader) _miniShader.ResumeWorldShader();
                    }

                    DrawUnit3D(rts, d, null, 1f, false, false, shaderActive: shader, shadowPass: true, hudIcon: true, hudGhost: slot.Ghost);
                }

                GlNative.glPopMatrix();
            }

            _primitiveAlpha = 1f;
            if (shader) _miniShader.EndWorldShader();
            GlNative.glDisable(GlNative.GL_LIGHTING);
            GlNative.glDisable(GlNative.GL_SCISSOR_TEST);
            GlNative.glViewport(0, 0, viewW, viewH);
        }

        /// <summary>생체 유닛 사망 시 분해하지 않고 통째로 쓰러짐 · 프로토스 워프아웃 · 저그 유기체 융해/추락 연출!</summary>
        private void DrawBioCorpses3D(PlaytestRtsSystem rts, bool shaderActive)
        {
            var corpses = _deathAnim.Corpses;
            for (int i = 0; i < corpses.Length; i++)
            {
                if (!corpses[i].Active) continue;
                ref readonly var c = ref corpses[i];
                float t = Clamp(c.Age / Math.Max(0.01f, c.Life), 0f, 1f);

                var d = _hudDummyUnit;
                d.Kind = c.Kind;
                d.OwnerId = c.OwnerId;
                d.Id = 9000 + i;
                d.RadiusMm = c.RadiusMm;
                d.IsFlying = c.IsFlying;
                d.IsSieged = c.IsSieged;
                d.IsBurrowed = c.IsBurrowed;
                d.IsUnderConstruction = false;
                d.MorphTicksLeft = 0;
                d.CooldownLeft = 0;

                bool warpGhost = c.Style == UnitDeathAnimator.BioDeathStyle.ProtossWarp ||
                                 c.Style == UnitDeathAnimator.BioDeathStyle.ArchonImplode;

                GlNative.glPushMatrix();
                if (c.Style == UnitDeathAnimator.BioDeathStyle.ZergAirFall)
                {
                    // 저그 공중: 나선 회전하며 지면으로 추락!
                    float curY = c.Y + (c.GroundY - c.Y) * (t * t);
                    GlNative.glTranslatef(c.X, curY, c.Z);
                    GlNative.glRotatef(c.FacingDeg + t * 420f * c.FallDir, 0f, 1f, 0f);
                    GlNative.glRotatef(t * 72f, 1f, 0f, 0f);
                    float sc = Math.Max(0.25f, 1f - t * 0.65f);
                    GlNative.glScalef(sc, sc, sc);
                }
                else if (c.Style == UnitDeathAnimator.BioDeathStyle.ZergMelt)
                {
                    // 저그 지상: 분해 없이 통째로 납작하게 유기체 융해!
                    float sy = Math.Max(0.12f, 1f - t * 0.92f);
                    float sxz = 1f + Math.Min(0.30f, t * 0.38f);
                    GlNative.glTranslatef(c.X, c.Y, c.Z);
                    GlNative.glRotatef(c.FacingDeg, 0f, 1f, 0f);
                    GlNative.glScalef(sxz, sy, sxz);
                }
                else if (c.Style == UnitDeathAnimator.BioDeathStyle.ProtossWarp)
                {
                    // 프로토스 생체(질럿/하템/다템): 직립한 채 시안 빛기둥으로 워프아웃 증발!
                    float sxz = Math.Max(0.12f, 1f - t * 0.86f);
                    float sy = 1f + t * 1.45f;
                    GlNative.glTranslatef(c.X, c.Y + t * 0.45f, c.Z);
                    GlNative.glRotatef(c.FacingDeg + t * 90f, 0f, 1f, 0f);
                    GlNative.glScalef(sxz, sy, sxz);
                }
                else if (c.Style == UnitDeathAnimator.BioDeathStyle.ArchonImplode)
                {
                    // 아콘/다크아콘: 고속 회전 수축 후 빛으로 소멸!
                    float sc = Math.Max(0.08f, (1f - t) * 1.15f);
                    GlNative.glTranslatef(c.X, c.Y + 0.35f * t, c.Z);
                    GlNative.glRotatef(c.FacingDeg + t * 540f, 0f, 1f, 0f);
                    GlNative.glScalef(sc, sc, sc);
                }
                else
                {
                    // 테란 생체(마린/파이어뱃/메딕/고스트): 통째로 뒤로/옆으로 쓰러진 뒤 서서히 가라앉음!
                    float fallT = Clamp(t * 2.5f, 0f, 1f);
                    float ease = 1f - (1f - fallT) * (1f - fallT);
                    float sink = t > 0.65f ? ((t - 0.65f) / 0.35f) * 0.75f : 0f;
                    GlNative.glTranslatef(c.X, c.Y - sink, c.Z);
                    GlNative.glRotatef(c.FacingDeg, 0f, 1f, 0f);
                    GlNative.glRotatef(-ease * 86f, 1f, 0f, 0f);
                    GlNative.glRotatef(ease * 18f * c.FallDir, 0f, 0f, 1f);
                }

                DrawUnit3D(rts, d, null, 1f, false, false, shaderActive: shaderActive, shadowPass: true, hudIcon: true, hudGhost: warpGhost);

                // 파이어뱃 전용: 연료통 화염 점화 불꽃 (통째 몸체 위에서 화염이 솟구침!)
                if (c.Style == UnitDeathAnimator.BioDeathStyle.FirebatFlare && t < 0.72f)
                {
                    float fFade = 1f - t / 0.72f;
                    DrawOctahedron(0.85f * fFade + 0.35f, 1.0f, 0.55f + 0.35f * fFade, 0.14f);
                }

                GlNative.glPopMatrix();
            }
            _primitiveAlpha = 1f;
        }

        private void DrawProjectiles3D(PlaytestRtsSystem rts, float alpha, bool fogActive, int viewerId)
        {
            var projs = rts.Projectiles;
            if (projs.Count == 0) return;
            var terrain = rts.Terrain;

            for (int i = 0; i < projs.Count; i++)
            {
                var p = projs[i];
                if (fogActive && p.OwnerId != viewerId && !rts.FogOfWar.IsVisibleAtMm(viewerId, p.Xmm, p.Ymm)) continue;
                float x = Lerp(p.PrevXmm, p.Xmm, alpha) / 1000f;
                float z = Lerp(p.PrevYmm, p.Ymm, alpha) / 1000f;
                float gy = terrain != null ? terrain.GetVisualHeightM(x, z) : 0f;
                float baseH = p.Kind == ProjectileKind.Scarab
                    ? 0.28f
                    : (p.AirOnly ? 4.4f : (p.Kind == ProjectileKind.Yamato || p.Kind == ProjectileKind.GuardianAcid || p.Kind == ProjectileKind.BounceGlaive ? 3.2f : 1.45f));
                float y = gy + baseH;

                // 발사 직후 12틱 동안 유닛의 실제 총구/포구/로켓포드 스폰 포인트에서 자연스럽게 튀어나오며 목표 고도로 부드럽게 상승 보간!
                if (p.LifeTicks >= 68 && p.SourceUnitId > 0)
                {
                    var srcU = rts.FindUnit(p.SourceUnitId);
                    if (srcU != null)
                    {
                        UnitMuzzlePoints.GetMuzzleWorldPos(
                            rts, terrain, srcU.Id, srcU.Kind,
                            srcU.Xmm, srcU.Ymm, p.TargetXmm, p.TargetYmm,
                            srcU.IsFlying, p.AirOnly, alpha, _animTime,
                            p.Id & 1, p.Kind == ProjectileKind.Yamato,
                            out float mx, out float my, out float mz);
                        float uX = Lerp(srcU.PrevXmm, srcU.Xmm, alpha) / 1000f;
                        float uZ = Lerp(srcU.PrevYmm, srcU.Ymm, alpha) / 1000f;
                        float blend = Clamp((p.LifeTicks - 68f + (1f - alpha)) / 12f, 0f, 1f);
                        x += (mx - uX) * blend;
                        z += (mz - uZ) * blend;
                        y = y * (1f - blend) + my * blend;
                    }
                }

                float dx = (p.TargetXmm - p.Xmm) / 1000f;
                float dz = (p.TargetYmm - p.Ymm) / 1000f;
                float dLen = (float)Math.Sqrt(dx * dx + dz * dz);
                float nx = dLen > 0.01f ? dx / dLen : 0f;
                float nz = dLen > 0.01f ? dz / dLen : 1f;
                float yawDeg = (float)(Math.Atan2(nx, nz) * (180.0 / Math.PI));

                switch (p.Kind)
                {
                    case ProjectileKind.Yamato:
                    {
                        // 야마토 포: 거대한 황금 태양구 + 교차 에너지 링 + 긴 화염 꼬리
                        GlNative.glLineWidth(4.5f);
                        GlNative.glBegin(GlNative.GL_LINES);
                        GlNative.glColor4f(1.0f, 0.92f, 0.45f, 0.95f); GlNative.glVertex3f(x, y, z);
                        GlNative.glColor4f(1.0f, 0.45f, 0.08f, 0.05f); GlNative.glVertex3f(x - nx * 4.5f, y, z - nz * 4.5f);
                        GlNative.glEnd();
                        GlNative.glPushMatrix();
                        GlNative.glTranslatef(x, y, z);
                        GlNative.glRotatef(_animTime * 260f + p.Id * 37f, 0.4f, 1f, 0.2f);
                        DrawOctahedron(0.95f, 1.0f, 0.96f, 0.65f);
                        DrawRing(0f, 0f, 0f, 1.35f, 2.2f, 1.0f, 0.72f, 0.16f, 0.90f);
                        GlNative.glRotatef(90f, 1f, 0f, 0f);
                        DrawRing(0f, 0f, 0f, 1.25f, 2.0f, 1.0f, 0.88f, 0.35f, 0.85f);
                        GlNative.glPopMatrix();
                        break;
                    }
                    case ProjectileKind.Scarab:
                    {
                        // 리버 스캐럽: 지면을 미끄러지는 황백색 탄두 + 밝은 잔광 궤적
                        GlNative.glLineWidth(3.6f);
                        GlNative.glBegin(GlNative.GL_LINES);
                        GlNative.glColor4f(1.0f, 0.98f, 0.68f, 0.95f); GlNative.glVertex3f(x, y, z);
                        GlNative.glColor4f(1.0f, 0.72f, 0.18f, 0.08f); GlNative.glVertex3f(x - nx * 3.4f, y, z - nz * 3.4f);
                        GlNative.glEnd();
                        GlNative.glPushMatrix();
                        GlNative.glTranslatef(x, y, z);
                        GlNative.glRotatef(yawDeg, 0f, 1f, 0f);
                        DrawBox(0f, 0.15f, 0f, 0.55f, 0.32f, 0.95f, 1.0f, 0.95f, 0.55f);
                        DrawRing(0f, 0.08f, 0f, 0.78f, 1.8f, 1.0f, 0.86f, 0.30f, 0.85f);
                        GlNative.glPopMatrix();
                        break;
                    }
                    case ProjectileKind.Missile:
                    case ProjectileKind.HaloRocket:
                    {
                        // 미사일 / 발키리 할로 로켓: 진행 방향 로켓 탄체 + 화염 노즐 + 흰 연기 궤적
                        bool halo = p.Kind == ProjectileKind.HaloRocket;
                        GlNative.glLineWidth(halo ? 3.0f : 2.2f);
                        GlNative.glBegin(GlNative.GL_LINES);
                        GlNative.glColor4f(1.0f, 0.68f, 0.22f, 0.90f); GlNative.glVertex3f(x - nx * 0.5f, y, z - nz * 0.5f);
                        GlNative.glColor4f(0.88f, 0.90f, 0.94f, 0.10f); GlNative.glVertex3f(x - nx * 3.2f, y - 0.1f, z - nz * 3.2f);
                        GlNative.glEnd();
                        GlNative.glPushMatrix();
                        GlNative.glTranslatef(x, y, z);
                        GlNative.glRotatef(yawDeg, 0f, 1f, 0f);
                        DrawBox(0f, 0f, 0f, halo ? 0.26f : 0.20f, halo ? 0.26f : 0.20f, halo ? 0.95f : 0.78f, 0.92f, 0.94f, 0.96f);
                        DrawBox(0f, 0f, 0.45f, 0.18f, 0.18f, 0.26f, 1.0f, 0.34f, 0.16f); // 탄두
                        DrawOctahedron(halo ? 0.28f : 0.22f, 1.0f, 0.72f, 0.18f);       // 추진 불꽃
                        GlNative.glPopMatrix();
                        break;
                    }
                    case ProjectileKind.BounceGlaive:
                    {
                        // 뮤탈리스크 글레이브 웜: 고속 회전 3날 보라색 표창
                        GlNative.glLineWidth(2.4f);
                        GlNative.glBegin(GlNative.GL_LINES);
                        GlNative.glColor4f(0.92f, 0.48f, 1.0f, 0.82f); GlNative.glVertex3f(x, y, z);
                        GlNative.glColor4f(0.65f, 0.18f, 0.95f, 0.05f); GlNative.glVertex3f(x - nx * 2.2f, y, z - nz * 2.2f);
                        GlNative.glEnd();
                        GlNative.glPushMatrix();
                        GlNative.glTranslatef(x, y, z);
                        GlNative.glRotatef(_animTime * 720f + p.Id * 53f, 0f, 1f, 0f);
                        for (int k = 0; k < 3; k++)
                        {
                            GlNative.glRotatef(120f, 0f, 1f, 0f);
                            DrawBox(0f, 0f, 0.36f, 0.18f, 0.12f, 0.58f, 0.92f, 0.40f, 1.0f);
                        }
                        DrawOctahedron(0.26f, 1.0f, 0.85f, 1.0f);
                        GlNative.glPopMatrix();
                        break;
                    }
                    case ProjectileKind.GuardianAcid:
                    case ProjectileKind.AcidSpore:
                    {
                        // 가디언 산성 포자 / 디바우러 부식 포자: 맥동하는 유기체 포자 + 꼬리
                        bool spore = p.Kind == ProjectileKind.AcidSpore;
                        float cr = spore ? 0.72f : 0.45f, cg = spore ? 0.26f : 0.98f, cb = spore ? 1.0f : 0.24f;
                        float pulse = 1.0f + 0.18f * (float)Math.Sin(_animTime * 20f + p.Id);
                        GlNative.glLineWidth(2.8f);
                        GlNative.glBegin(GlNative.GL_LINES);
                        GlNative.glColor4f(cr, cg, cb, 0.85f); GlNative.glVertex3f(x, y, z);
                        GlNative.glColor4f(cr, cg, cb, 0.05f); GlNative.glVertex3f(x - nx * 2.4f, y + 0.15f, z - nz * 2.4f);
                        GlNative.glEnd();
                        GlNative.glPushMatrix();
                        GlNative.glTranslatef(x, y, z);
                        GlNative.glScalef(pulse, pulse, pulse);
                        DrawOctahedron(0.50f, cr, cg, cb);
                        DrawOctahedron(0.26f, 0.96f, 1.0f, 0.75f);
                        GlNative.glPopMatrix();
                        break;
                    }
                    default:
                    {
                        // 드라군 위상 분열기 (DragoonBolt): 빛나는 시안 플라즈마 구체 + 회전 링 + 꼬리
                        GlNative.glLineWidth(3.2f);
                        GlNative.glBegin(GlNative.GL_LINES);
                        GlNative.glColor4f(0.32f, 0.90f, 1.0f, 0.92f); GlNative.glVertex3f(x, y, z);
                        GlNative.glColor4f(0.14f, 0.55f, 1.0f, 0.05f); GlNative.glVertex3f(x - nx * 2.6f, y, z - nz * 2.6f);
                        GlNative.glEnd();
                        GlNative.glPushMatrix();
                        GlNative.glTranslatef(x, y, z);
                        GlNative.glRotatef(_animTime * 340f + p.Id * 29f, 0.3f, 1f, 0.5f);
                        DrawOctahedron(0.42f, 0.78f, 0.98f, 1.0f);
                        DrawRing(0f, 0f, 0f, 0.68f, 1.8f, 0.22f, 0.82f, 1.0f, 0.88f);
                        GlNative.glPopMatrix();
                        break;
                    }
                }
            }
        }

        private void DrawSpellZones3D(PlaytestRtsSystem rts, bool fogActive, int viewerId)
        {
            var zones = rts.SpellZones;
            if (zones.Count == 0) return;
            var terrain = rts.Terrain;
            float pulse = 0.15f * (float)Math.Sin(_animTime * 16f);

            for (int i = 0; i < zones.Count; i++)
            {
                var sz = zones[i];
                if (fogActive && sz.OwnerId != viewerId && !rts.FogOfWar.IsVisibleAtMm(viewerId, sz.Xmm, sz.Ymm)) continue;
                float x = sz.Xmm / 1000f, z = sz.Ymm / 1000f;
                float gy = (terrain != null ? terrain.GetVisualHeightM(x, z) : 0f) + 0.15f;
                float rad = sz.RadiusMm / 1000f;
                if (sz.Kind == SpellZoneKind.PsionicStorm)
                {
                    DrawFilledDisc(x, gy, z, rad, 0.20f, 0.82f, 1.0f, 0.24f + pulse * 0.4f);
                    DrawRing(x, gy + 0.1f, z, rad, 2.5f, 0.45f, 0.96f, 1.0f, 0.92f);
                    DrawRing(x, gy + 2.4f, z, rad * (0.65f + pulse), 2.0f, 0.72f, 0.98f, 1.0f, 0.85f);
                    // 원작 사이오닉 스톰: 하늘에서 지면으로 내리꽂히는 4갈래 지그재그 번개!
                    int phase = (int)(_animTime * 18f) + sz.Id * 7;
                    GlNative.glLineWidth(2.4f);
                    for (int b = 0; b < 4; b++)
                    {
                        float ang = (b * 1.57f) + ((phase + b * 3) % 11) * 0.52f;
                        float dist = rad * (0.22f + ((phase * 3 + b * 5) % 7) * 0.10f);
                        float bx = x + (float)Math.Cos(ang) * dist;
                        float bz = z + (float)Math.Sin(ang) * dist;
                        DrawJaggedBolt3D(bx, gy + 8.8f, bz, bx, gy + 0.1f, bz, 0.65f, 5, phase + b * 17, 0.62f, 0.96f, 1.0f, 0.95f);
                    }
                }
                else if (sz.Kind == SpellZoneKind.NuclearStrike)
                {
                    // 핵미사일 조준 레이저 점 + 수축 카운트다운 경고 링!
                    float prog = Clamp((float)sz.TicksLeft / StarCraftSpecs.NukeCountdownTicks, 0f, 1f);
                    DrawFilledDisc(x, gy, z, rad, 1.0f, 0.16f, 0.12f, 0.14f + Math.Abs(pulse) * 0.5f);
                    DrawRing(x, gy + 0.12f, z, rad, 2.8f, 1.0f, 0.22f, 0.16f, 0.94f);
                    DrawRing(x, gy + 0.18f, z, Math.Max(0.6f, rad * prog), 3.0f, 1.0f, 0.82f, 0.20f, 0.96f);
                    DrawFilledDisc(x, gy + 0.22f, z, 0.75f + pulse, 1.0f, 0.12f, 0.10f, 0.98f);
                    GlNative.glLineWidth(2.6f);
                    GlNative.glBegin(GlNative.GL_LINES);
                    GlNative.glColor4f(1.0f, 0.20f, 0.14f, 0.95f);
                    GlNative.glVertex3f(x, gy + 0.2f, z);
                    GlNative.glColor4f(1.0f, 0.75f, 0.25f, 0.25f);
                    GlNative.glVertex3f(x, gy + 28f * prog + 2f, z);
                    GlNative.glEnd();
                }
                else
                {
                    DrawFilledDisc(x, gy, z, rad, 0.35f, 0.92f, 0.18f, 0.26f);
                    DrawRing(x, gy + 0.1f, z, rad, 2.4f, 0.55f, 1.0f, 0.25f, 0.90f);
                }
            }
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

        private void DrawWorkEffects3D(PlaytestRtsSystem rts, bool fogActive, int viewerId)
        {
            if (rts.RecentWorkEffects.Count == 0) return;
            var terrain = rts.Terrain;
            GlNative.glLineWidth(2.2f);
            GlNative.glBegin(GlNative.GL_LINES);
            for (int i = 0; i < rts.RecentWorkEffects.Count; i++)
            {
                var fx = rts.RecentWorkEffects[i];
                if (fogActive && !rts.FogOfWar.IsVisibleAtMm(viewerId, fx.ToXmm, fx.ToYmm)) continue;
                float sx = fx.FromXmm / 1000f, sz = fx.FromYmm / 1000f;
                float tx = fx.ToXmm / 1000f, tz = fx.ToYmm / 1000f;
                float sy = terrain.GetVisualHeightM(sx, sz) + 0.85f;
                float ty = terrain.GetVisualHeightM(tx, tz) + (fx.IsBuild ? 1.35f : 1.05f);

                if (fx.IsBuild)
                {
                    if (fx.Race == RaceKind.Protoss)
                        GlNative.glColor4f(0.34f, 0.96f, 1.0f, 0.95f); // 프로토스 워프 소환 광선
                    else if (fx.Race == RaceKind.Zerg)
                        GlNative.glColor4f(0.84f, 0.30f, 0.90f, 0.94f); // 저그 생체 변태 점액선
                    else
                        GlNative.glColor4f(1.0f, 0.74f, 0.20f, 0.96f); // 테란 건설 용접 아크
                }
                else
                {
                    // 진영별 차별화 채집 빔: 테란(주황 용접 절단광) · 프로토스(시안 워프 추출광) · 저그(연두-보라 생체 산성 용해선)
                    if (fx.Race == RaceKind.Protoss)
                        GlNative.glColor4f(0.36f, 0.96f, 1.0f, 0.94f);
                    else if (fx.Race == RaceKind.Zerg)
                        GlNative.glColor4f(0.56f, 0.96f, 0.28f, 0.92f);
                    else
                        GlNative.glColor4f(1.0f, fx.ResourceType == ResourceType.TypeB ? 0.86f : 0.68f, 0.22f, 0.95f);
                }

                GlNative.glVertex3f(sx, sy, sz);
                GlNative.glVertex3f(tx, ty, tz);
            }
            GlNative.glEnd();
        }

        private void DrawPlannedBuildBlueprints3D(PlaytestRtsSystem rts, int playerId)
        {
            var plans = rts.GetPlayerAuto(playerId).PlannedBuilds;
            if (plans == null || plans.Count == 0) return;
            var terrain = rts.Terrain;
            for (int i = 0; i < plans.Count; i++)
            {
                var p = plans[i];
                float x = p.Xmm / 1000f;
                float z = p.Ymm / 1000f;
                float gy = terrain != null ? terrain.GetVisualHeightM(x, z) : 0f;
                float r = PlaytestRtsSystem.GetUnitRadiusMm(p.Kind) / 1000f;
                float h = p.Kind == UnitKind.Base ? 4.2f : (p.Kind == UnitKind.Factory ? 3.4f : (p.Kind == UnitKind.Turret ? 2.6f : 3.0f));
                DrawFilledDisc(x, gy + 0.08f, z, r * 1.15f, 0.22f, 0.78f, 1.0f, 0.22f);
                DrawWireBox(x, gy + h * 0.5f, z, r * 2.0f, h, r * 2.0f, 0.35f, 0.88f, 1.0f, 0.90f);
            }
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

        /// <summary>원작 스타크래프트 브루드워 무기별 시그니처 3D 공격 연출 (이미지 0바이트 · 폴리곤/빔 프로시저럴).</summary>
        private void DrawAttackBeams3D(PlaytestRtsSystem rts, float alpha, int currentTick, bool fogActive, int viewerId)
        {
            if (rts.RecentEffects.Count == 0) return;
            var terrain = rts.Terrain;

            for (int i = 0; i < rts.RecentEffects.Count; i++)
            {
                var fx = rts.RecentEffects[i];
                if (fogActive && fx.OwnerId != viewerId &&
                    !rts.FogOfWar.IsVisibleAtMm(viewerId, fx.ToXmm, fx.ToYmm) &&
                    !rts.FogOfWar.IsVisibleAtMm(viewerId, fx.FromXmm, fx.FromYmm)) continue;

                float age01 = Clamp((currentTick - fx.SpawnTick + alpha) / 5.5f, 0f, 1f);
                float fade = 1f - age01;
                float tx = fx.ToXmm / 1000f, tz = fx.ToYmm / 1000f;
                float tgy = terrain != null ? terrain.GetVisualHeightM(tx, tz) : 0f;
                float ty = tgy + (fx.ToAir ? 4.45f : 1.12f);

                bool hasLine = fx.FromXmm != fx.ToXmm || fx.FromYmm != fx.ToYmm;
                // 유닛의 실제 총구/포구/노즐 스폰 포인트 좌표 계산 (2포신 유닛은 좌·우 배럴 모두 지원!)
                UnitMuzzlePoints.GetMuzzleWorldPos(
                    rts, terrain, fx.AttackerId, fx.AttackerKind,
                    fx.FromXmm, fx.FromYmm, fx.ToXmm, fx.ToYmm,
                    fx.FromAir, fx.ToAir, alpha, _animTime,
                    (fx.SpawnTick + i) & 1, false,
                    out float sx, out float sy, out float sz);

                float dx = tx - sx, dz = tz - sz;
                float dist = (float)Math.Sqrt(dx * dx + dz * dz);
                float nx = dist > 0.01f ? dx / dist : 0f;
                float nz = dist > 0.01f ? dz / dist : 1f;
                float px = -nz, pz = nx; // 수평 수직 벡터

                if (hasLine)
                {
                    if (fx.EffectStyle == 2)
                    {
                        // 메딕 광학 힐링 빔 + 대상 위 상승하는 녹색 십자(+)
                        GlNative.glLineWidth(3.2f);
                        GlNative.glBegin(GlNative.GL_LINES);
                        GlNative.glColor4f(0.24f, 1.0f, 0.64f, 0.88f * fade); GlNative.glVertex3f(sx, sy, sz);
                        GlNative.glColor4f(0.75f, 1.0f, 0.88f, 0.95f * fade); GlNative.glVertex3f(tx, ty, tz);
                        GlNative.glEnd();
                        float cy = ty + 1.2f + age01 * 1.1f;
                        GlNative.glLineWidth(2.6f);
                        GlNative.glBegin(GlNative.GL_LINES);
                        GlNative.glColor4f(0.32f, 1.0f, 0.62f, fade);
                        GlNative.glVertex3f(tx - 0.42f, cy, tz); GlNative.glVertex3f(tx + 0.42f, cy, tz);
                        GlNative.glVertex3f(tx, cy - 0.42f, tz); GlNative.glVertex3f(tx, cy + 0.42f, tz);
                        GlNative.glEnd();
                    }
                    else if (fx.EffectStyle == 4 || fx.AttackerKind == UnitKind.Lurker)
                    {
                        // 원작 러커: 지면에서 파도처럼 순차 솟아오르는 보라/뼈 가시 6개!
                        int spikes = 6;
                        for (int k = 0; k < spikes; k++)
                        {
                            float frac = (k + 0.6f) / spikes;
                            float wave = 1f - Math.Abs(age01 * 1.35f - frac) * 2.4f;
                            if (wave <= 0.05f) continue;
                            float lx = sx + dx * frac, lz = sz + dz * frac;
                            float lgy = terrain != null ? terrain.GetVisualHeightM(lx, lz) : 0f;
                            float sh = (1.35f + 0.55f * (k % 2)) * wave;
                            GlNative.glPushMatrix();
                            GlNative.glTranslatef(lx, lgy, lz);
                            DrawPyramid(0f, 0f, 0f, 0.68f * wave, sh, 0.58f, 0.24f, 0.72f);
                            DrawPyramid(0f, 0.15f, 0f, 0.34f * wave, sh * 1.08f, 0.92f, 0.76f, 0.98f);
                            GlNative.glPopMatrix();
                        }
                    }
                    else if (fx.AttackerKind == UnitKind.Firebat)
                    {
                        // 원작 파이어뱃 화염방사기: 좌/우 실제 노즐 스폰 포인트에서 앞으로 퍼지는 화염 원뿔!
                        for (int bIdx = 0; bIdx < 2; bIdx++)
                        {
                            UnitMuzzlePoints.GetMuzzleWorldPos(
                                rts, terrain, fx.AttackerId, fx.AttackerKind,
                                fx.FromXmm, fx.FromYmm, fx.ToXmm, fx.ToYmm,
                                fx.FromAir, fx.ToAir, alpha, _animTime, bIdx, false,
                                out float bsx, out float bsy, out float bsz);
                            float bdx = tx - bsx, bdz = tz - bsz;
                            for (int k = 0; k < 4; k++)
                            {
                                float frac = Clamp(age01 * 0.75f + (k + 0.25f) / 4.5f * 0.65f, 0.04f, 1.0f);
                                float fxPos = bsx + bdx * frac;
                                float fzPos = bsz + bdz * frac;
                                float fyPos = bsy + (ty - bsy) * frac;
                                float rad = (0.24f + frac * 0.62f) * (0.65f + 0.35f * fade);
                                float r = 1.0f;
                                float g = frac < 0.35f ? 0.94f : (frac < 0.72f ? 0.54f : 0.22f);
                                float b = frac < 0.35f ? 0.45f : 0.08f;
                                _primitiveAlpha = 0.84f * fade;
                                GlNative.glPushMatrix();
                                GlNative.glTranslatef(fxPos, fyPos, fzPos);
                                GlNative.glRotatef(_animTime * 220f + k * 55f + bIdx * 40f, 0.4f, 1f, 0.2f);
                                DrawOctahedron(rad, r, g, b);
                                GlNative.glPopMatrix();
                            }
                        }
                        _primitiveAlpha = 1f;
                    }
                    else if (fx.AttackerKind == UnitKind.SiegeTank && fx.EffectStyle == 3)
                    {
                        // 원작 시즈 탱크 포격: 정확한 장포신 포구 스폰 포인트에서 화염 + 고각 포물선 포탄 궤적!
                        if (age01 < 0.45f)
                        {
                            GlNative.glPushMatrix();
                            GlNative.glTranslatef(sx, sy, sz);
                            DrawOctahedron(0.85f * (1f - age01 * 2f), 1.0f, 0.88f, 0.38f);
                            GlNative.glPopMatrix();
                        }
                        GlNative.glLineWidth(2.4f);
                        GlNative.glBegin(GlNative.GL_LINE_STRIP);
                        for (int s = 0; s <= 6; s++)
                        {
                            float t = s / 6f;
                            float arc = (float)Math.Sin(t * Math.PI) * Math.Min(6.2f, dist * 0.26f);
                            GlNative.glColor4f(1.0f, 0.76f, 0.30f, (0.55f - t * 0.20f) * fade);
                            GlNative.glVertex3f(sx + dx * t, sy + (ty - sy) * t + arc, sz + dz * t);
                        }
                        GlNative.glEnd();
                        // 착탄 순간 화염 구체
                        _primitiveAlpha = 0.88f * fade;
                        GlNative.glPushMatrix();
                        GlNative.glTranslatef(tx, tgy + 0.55f + age01 * 1.3f, tz);
                        DrawOctahedron(0.95f + age01 * 0.95f, 1.0f, 0.62f * fade + 0.20f, 0.14f);
                        GlNative.glPopMatrix();
                        _primitiveAlpha = 1f;
                    }
                    else if (fx.AttackerKind == UnitKind.Archon)
                    {
                        // 원작 아콘 사이오닉 충격파: 지그재그 전기 번개 + 대상 위치 청백 플라즈마 구
                        DrawJaggedBolt3D(sx, sy + 0.35f, sz, tx, ty, tz, 0.55f, 6, fx.SpawnTick + i * 13, 0.48f, 0.96f, 1.0f, 0.96f * fade);
                        _primitiveAlpha = 0.75f * fade;
                        GlNative.glPushMatrix();
                        GlNative.glTranslatef(tx, ty, tz);
                        DrawOctahedron(0.75f + age01 * 0.85f, 0.52f, 0.95f, 1.0f);
                        GlNative.glPopMatrix();
                        _primitiveAlpha = 1f;
                    }
                    else if (fx.AttackerKind == UnitKind.Zealot || fx.AttackerKind == UnitKind.DarkTemplar ||
                             fx.AttackerKind == UnitKind.Zergling || fx.AttackerKind == UnitKind.Ultralisk ||
                             fx.AttackerKind == UnitKind.Broodling || fx.AttackerKind == UnitKind.Worker)
                    {
                        // 원작 근접 유닛: 긴 레이저 대신 대상 위치에서 날렵한 3D 베기 호(Slash Arc)!
                        bool isZ = fx.AttackerKind == UnitKind.Zealot;
                        bool isDt = fx.AttackerKind == UnitKind.DarkTemplar;
                        bool isUltra = fx.AttackerKind == UnitKind.Ultralisk;
                        float sr = isZ ? 0.32f : (isDt ? 0.92f : (isUltra ? 1.0f : 0.96f));
                        float sg = isZ ? 0.94f : (isDt ? 0.36f : (isUltra ? 0.92f : 0.86f));
                        float sb = isZ ? 1.00f : (isDt ? 1.00f : (isUltra ? 0.65f : 0.58f));
                        float slashRad = isUltra ? 1.85f : (isDt ? 1.45f : 1.05f);
                        DrawSlashArc3D(tx, ty, tz, nx, nz, px, pz, slashRad, age01, sr, sg, sb, fade, dual: isZ || fx.AttackerKind == UnitKind.Zergling);
                    }
                    else if (fx.AttackerKind == UnitKind.Battlecruiser || fx.AttackerKind == UnitKind.Wraith ||
                             fx.AttackerKind == UnitKind.Scout || fx.AttackerKind == UnitKind.Interceptor || fx.AttackerKind == UnitKind.Arbiter)
                    {
                        // 원작 배틀크루저/레이스/스카웃/인터셉터: 실제 좌/우 함포 스폰 포인트에서 쌍발 고속 레이저!
                        bool proto = fx.AttackerKind == UnitKind.Scout || fx.AttackerKind == UnitKind.Interceptor || fx.AttackerKind == UnitKind.Arbiter;
                        float lr = proto ? 0.32f : 1.0f, lg = proto ? 0.92f : 0.42f, lb = proto ? 1.0f : 0.16f;
                        float head = Clamp(age01 * 1.45f, 0.15f, 1.0f);
                        float tail = Clamp(head - 0.36f, 0f, 1.0f);
                        int barrels = UnitMuzzlePoints.GetBarrelCount(fx.AttackerKind, fx.ToAir, false, rts.GetPlayerRace(fx.OwnerId));
                        GlNative.glLineWidth(fx.AttackerKind == UnitKind.Battlecruiser ? 3.8f : 2.8f);
                        GlNative.glBegin(GlNative.GL_LINES);
                        for (int bIdx = 0; bIdx < barrels; bIdx++)
                        {
                            UnitMuzzlePoints.GetMuzzleWorldPos(
                                rts, terrain, fx.AttackerId, fx.AttackerKind,
                                fx.FromXmm, fx.FromYmm, fx.ToXmm, fx.ToYmm,
                                fx.FromAir, fx.ToAir, alpha, _animTime, bIdx, false,
                                out float bsx, out float bsy, out float bsz);
                            float bdx = tx - bsx, bdy = ty - bsy, bdz = tz - bsz;
                            GlNative.glColor4f(lr, lg, lb, 0.92f * fade);
                            GlNative.glVertex3f(bsx + bdx * tail, bsy + bdy * tail, bsz + bdz * tail);
                            GlNative.glColor4f(1.0f, 0.98f, 0.85f, fade);
                            GlNative.glVertex3f(bsx + bdx * head, bsy + bdy * head, bsz + bdz * head);
                        }
                        GlNative.glEnd();
                    }
                    else if (fx.AttackerKind == UnitKind.Corsair)
                    {
                        // 원작 커세어 중성자 섬광: 공중 대상에서 번쩍 터지는 청백 별빛 섬광
                        float rad = 0.65f + age01 * 1.35f;
                        DrawRing(tx, ty, tz, rad, 2.4f, 0.45f, 0.94f, 1.0f, fade);
                        GlNative.glPushMatrix();
                        GlNative.glTranslatef(tx, ty, tz);
                        DrawOctahedron(0.60f * fade, 0.82f, 0.98f, 1.0f);
                        GlNative.glPopMatrix();
                    }
                    else if (fx.AttackerKind == UnitKind.Hydralisk)
                    {
                        // 원작 히드라리스크 산성 가시침: 고속 연두색 침 + 착탄 산성 링
                        float head = Clamp(age01 * 1.55f, 0.2f, 1.0f);
                        float tail = Clamp(head - 0.30f, 0f, 1.0f);
                        GlNative.glLineWidth(3.0f);
                        GlNative.glBegin(GlNative.GL_LINES);
                        GlNative.glColor4f(0.35f, 0.92f, 0.18f, 0.85f * fade);
                        GlNative.glVertex3f(sx + dx * tail, sy + (ty - sy) * tail, sz + dz * tail);
                        GlNative.glColor4f(0.82f, 1.0f, 0.42f, fade);
                        GlNative.glVertex3f(sx + dx * head, sy + (ty - sy) * head, sz + dz * head);
                        GlNative.glEnd();
                        if (age01 > 0.45f)
                            DrawRing(tx, ty, tz, 0.35f + age01 * 0.55f, 1.8f, 0.48f, 1.0f, 0.22f, fade);
                    }
                    else
                    {
                        // 원작 마린/고스트/골리앗/벌처/터렛: 정확한 총구/쌍포신 스폰 포인트 섬광 + 고속 예광탄!
                        var atkRace = rts.GetPlayerRace(fx.OwnerId);
                        int barrels = UnitMuzzlePoints.GetBarrelCount(fx.AttackerKind, fx.ToAir, false, atkRace);
                        float cr = 1.0f;
                        float cg = fx.HighGroundBonus ? 0.92f : 0.88f;
                        float cb = fx.HighGroundBonus ? 0.32f : 0.46f;
                        if (fx.EffectStyle == 5 || (fx.AttackerKind == UnitKind.Turret && atkRace == RaceKind.Protoss))
                        { cr = 0.35f; cg = 0.96f; cb = 1.0f; }
                        else if (fx.AttackerKind == UnitKind.Turret && atkRace == RaceKind.Zerg)
                        { cr = 0.52f; cg = 0.98f; cb = 0.24f; }

                        for (int bIdx = 0; bIdx < barrels; bIdx++)
                        {
                            float bsx = sx, bsy = sy, bsz = sz;
                            if (barrels > 1)
                            {
                                UnitMuzzlePoints.GetMuzzleWorldPos(
                                    rts, terrain, fx.AttackerId, fx.AttackerKind,
                                    fx.FromXmm, fx.FromYmm, fx.ToXmm, fx.ToYmm,
                                    fx.FromAir, fx.ToAir, alpha, _animTime, bIdx, false,
                                    out bsx, out bsy, out bsz);
                            }
                            if (age01 < 0.42f)
                            {
                                GlNative.glPushMatrix();
                                GlNative.glTranslatef(bsx, bsy, bsz);
                                DrawOctahedron(0.36f * (1f - age01 * 2.2f), cr, cg, cb);
                                GlNative.glPopMatrix();
                            }
                            float bdx = tx - bsx, bdy = ty - bsy, bdz = tz - bsz;
                            GlNative.glLineWidth(2.4f);
                            GlNative.glBegin(GlNative.GL_LINES);
                            for (int b = 0; b < 2; b++)
                            {
                                float t0 = Clamp(age01 * 1.15f + b * 0.34f - 0.16f, 0f, 1f);
                                float t1 = Clamp(t0 + 0.18f, 0f, 1f);
                                if (t1 <= t0 + 0.01f) continue;
                                GlNative.glColor4f(cr, cg, cb, 0.28f * fade);
                                GlNative.glVertex3f(bsx + bdx * t0, bsy + bdy * t0, bsz + bdz * t0);
                                GlNative.glColor4f(1.0f, 0.98f, 0.85f, 0.96f * fade);
                                GlNative.glVertex3f(bsx + bdx * t1, bsy + bdy * t1, bsz + bdz * t1);
                            }
                            GlNative.glEnd();
                        }
                    }
                }

                // 스플래시·폭발 링 표시 (시간에 따라 부드럽게 확장하며 페이드아웃!)
                if (fx.RadiusMm > 0)
                {
                    float ry = tgy + (fx.ToAir ? 4.4f : 0.22f);
                    float rad = (fx.RadiusMm / 1000f) * (0.45f + 0.58f * age01);
                    if (fx.EffectStyle == 3)
                    {
                        DrawRing(tx, ry, tz, rad, 2.8f, 1.0f, 0.68f, 0.18f, 0.92f * fade);
                        DrawRing(tx, ry + 0.08f, tz, rad * 0.55f, 2.0f, 1.0f, 0.92f, 0.45f, 0.85f * fade);
                    }
                    else if (fx.EffectStyle == 5)
                        DrawRing(tx, ry, tz, rad, 2.4f, 0.35f, 0.95f, 1.0f, 0.88f * fade);
                    else
                        DrawRing(tx, ry, tz, rad, 2.0f, 0.95f, 0.55f, 0.25f, 0.80f * fade);
                }
            }
        }

        /// <summary>사이오닉 스톰 / 아콘용 지그재그 전기 번개선 (결정론 해시 지터).</summary>
        private static void DrawJaggedBolt3D(float x0, float y0, float z0, float x1, float y1, float z1, float amp, int segs, int seed, float r, float g, float b, float a)
        {
            GlNative.glLineWidth(2.6f);
            GlNative.glBegin(GlNative.GL_LINE_STRIP);
            GlNative.glColor4f(1f, 1f, 1f, a);
            for (int k = 0; k <= segs; k++)
            {
                float t = (float)k / segs;
                float bx = x0 + (x1 - x0) * t;
                float by = y0 + (y1 - y0) * t;
                float bz = z0 + (z1 - z0) * t;
                if (k > 0 && k < segs)
                {
                    int h1 = unchecked((seed * 73856093) ^ (k * 19349663));
                    int h2 = unchecked((seed * 83492791) ^ (k * 297121507));
                    float jx = (((h1 & 255) / 127.5f) - 1f) * amp;
                    float jz = (((h2 & 255) / 127.5f) - 1f) * amp;
                    bx += jx; bz += jz;
                }
                if (k == 1) GlNative.glColor4f(r, g, b, a);
                GlNative.glVertex3f(bx, by, bz);
            }
            GlNative.glEnd();
        }

        /// <summary>질럿/다크템플러/저글링/울트라용 입체 3D 검기 리본 호(Ribbon Slash Arc) + 타격 십자 섬광!</summary>
        private static void DrawSlashArc3D(float cx, float cy, float cz, float nx, float nz, float px, float pz, float rad, float age01, float r, float g, float b, float a, bool dual)
        {
            int passes = dual ? 2 : 1;
            float innerRad = rad * 0.58f;
            GlNative.glBegin(GlNative.GL_QUADS);
            for (int p = 0; p < passes; p++)
            {
                float tilt = p == 0 ? 0.58f : -0.58f;
                for (int s = 0; s < 6; s++)
                {
                    float f0 = s / 6f, f1 = (s + 1) / 6f;
                    float a0 = (-1.25f + f0 * 2.50f) + (age01 - 0.5f) * 0.9f;
                    float a1 = (-1.25f + f1 * 2.50f) + (age01 - 0.5f) * 0.9f;
                    float c0 = (float)Math.Cos(a0), s0 = (float)Math.Sin(a0);
                    float c1 = (float)Math.Cos(a1), s1 = (float)Math.Sin(a1);
                    float w0 = (float)Math.Sin(f0 * Math.PI);
                    float w1 = (float)Math.Sin(f1 * Math.PI);
                    float bx = cx - nx * (rad * 0.42f), bz = cz - nz * (rad * 0.42f);

                    // 외곽 날 (밝은 백색-색상 코어)
                    GlNative.glColor4f(r + (1f - r) * 0.65f, g + (1f - g) * 0.65f, b + (1f - b) * 0.65f, a * w0 * 0.96f);
                    GlNative.glVertex3f(bx + (nx * c0 + px * s0) * rad, cy + s0 * rad * tilt, bz + (nz * c0 + pz * s0) * rad);
                    GlNative.glColor4f(r + (1f - r) * 0.65f, g + (1f - g) * 0.65f, b + (1f - b) * 0.65f, a * w1 * 0.96f);
                    GlNative.glVertex3f(bx + (nx * c1 + px * s1) * rad, cy + s1 * rad * tilt, bz + (nz * c1 + pz * s1) * rad);
                    // 내측 잔상 꼬리 (부드럽게 투명해짐)
                    GlNative.glColor4f(r, g, b, a * w1 * 0.14f);
                    GlNative.glVertex3f(bx + (nx * c1 + px * s1) * innerRad, cy + s1 * innerRad * tilt, bz + (nz * c1 + pz * s1) * innerRad);
                    GlNative.glColor4f(r, g, b, a * w0 * 0.14f);
                    GlNative.glVertex3f(bx + (nx * c0 + px * s0) * innerRad, cy + s0 * innerRad * tilt, bz + (nz * c0 + pz * s0) * innerRad);
                }
            }
            GlNative.glEnd();

            // 타격 중심 임팩트 십자 섬광!
            if (age01 < 0.55f)
            {
                float sf = (1f - age01 / 0.55f) * rad * 0.62f;
                GlNative.glLineWidth(2.8f);
                GlNative.glBegin(GlNative.GL_LINES);
                GlNative.glColor4f(1f, 1f, 1f, a);
                GlNative.glVertex3f(cx - px * sf, cy - sf * 0.7f, cz - pz * sf);
                GlNative.glVertex3f(cx + px * sf, cy + sf * 0.7f, cz + pz * sf);
                GlNative.glVertex3f(cx - px * sf, cy + sf * 0.7f, cz - pz * sf);
                GlNative.glVertex3f(cx + px * sf, cy - sf * 0.7f, cz + pz * sf);
                GlNative.glEnd();
            }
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

        private void DrawHealthBars2D(PlaytestRtsSystem rts, float alpha, HashSet<int> selectedIds, bool fogActive, int viewerId)
        {
            var terrain = rts.Terrain;
            for (int i = 0; i < rts.Units.Count; i++)
            {
                var u = rts.Units[i];
                if (fogActive && u.OwnerId != viewerId && (!rts.FogOfWar.IsVisibleAtMm(viewerId, u.Xmm, u.Ymm) || !rts.IsUnitDetectedBy(u, viewerId))) continue;
                bool selected = selectedIds != null && selectedIds.Contains(u.Id);
                bool isBldg = PlaytestRtsSystem.IsBuilding(u.Kind);
                bool isGathering = u.Kind == UnitKind.Worker && u.Order == UnitOrder.Gather && u.GatherWorkTicks > 0 && u.GatherTotalTicks > 0;
                bool isTraining = isBldg && !u.IsUnderConstruction && u.TrainQueue.Count > 0 && u.TrainTotalTicks > 0;
                bool showHp = u.Hp < u.MaxHp || u.Shield < u.MaxShield || isBldg || selected;
                if (!showHp && !isGathering) continue;

                float x = Lerp(u.PrevXmm, u.Xmm, alpha) / 1000f;
                float z = Lerp(u.PrevYmm, u.Ymm, alpha) / 1000f;
                float groundY = terrain != null ? terrain.GetVisualHeightM(x, z) : 0f;
                float topY = groundY + (u.IsFlying ? 6.6f : (u.Kind == UnitKind.Base ? 5.8f : (isBldg ? 3.8f : 2.6f)));

                if (!WorldToScreen(x, topY, z, out var sp)) continue;

                float bw = u.Kind == UnitKind.Base ? 52f : (isBldg ? 40f : 28f);
                float bh = isBldg ? 6f : 4f;
                float bx = sp.X - bw * 0.5f;
                float by = sp.Y - bh;

                if (showHp)
                {
                    // 프로토스 쉴드 바 (HP 바로 위!)
                    if (u.MaxShield > 0)
                    {
                        float sRatio = Clamp((float)u.Shield / u.MaxShield, 0f, 1f);
                        GlNative.glColor4f(0.06f, 0.09f, 0.15f, 0.85f);
                        DrawRect2D(bx - 1, by - 5, bw + 2, 4);
                        GlNative.glColor4f(0.24f, 0.84f, 1.0f, 0.96f);
                        DrawRect2D(bx, by - 4, bw * sRatio, 2.5f);
                    }

                    float ratio = Clamp((float)u.Hp / u.MaxHp, 0f, 1f);

                    // 배경
                    GlNative.glColor4f(0.06f, 0.09f, 0.15f, 0.85f);
                    DrawRect2D(bx - 1, by - 1, bw + 2, bh + 2);

                    // HP 채움
                    if (ratio > 0.5f) GlNative.glColor4f(0.29f, 0.87f, 0.50f, 0.95f);
                    else if (ratio > 0.25f) GlNative.glColor4f(0.98f, 0.80f, 0.08f, 0.95f);
                    else GlNative.glColor4f(0.97f, 0.44f, 0.44f, 0.95f);
                    DrawRect2D(bx, by, bw * ratio, bh);

                    // 에너지 바 (마법/메딕/배틀크루저)
                    if (u.MaxEnergy > 0 && !isBldg)
                    {
                        float eRatio = Clamp((float)u.Energy / u.MaxEnergy, 0f, 1f);
                        GlNative.glColor4f(0.06f, 0.09f, 0.15f, 0.85f);
                        DrawRect2D(bx - 1, by + bh + 1, bw + 2, 3.5f);
                        GlNative.glColor4f(0.76f, 0.42f, 1.0f, 0.96f);
                        DrawRect2D(bx, by + bh + 1.5f, bw * eRatio, 2.2f);
                    }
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

        private static float _primitiveAlpha = 1f;

        private static void DrawBox(float cx, float cy, float cz, float sx, float sy, float sz, float r, float g, float b)
        {
            float hx = sx * 0.5f, hy = sy * 0.5f, hz = sz * 0.5f;
            float x0 = cx - hx, x1 = cx + hx;
            float y0 = cy - hy, y1 = cy + hy;
            float z0 = cz - hz, z1 = cz + hz;

            // 물리 폭 기반 균일 베벨 비율 (작은 포신부터 거대 커맨드센터까지 동일한 둥근 모서리 곡률!)
            float bX = Clamp(0.24f / Math.Max(0.16f, sx), 0.11f, 0.38f);
            float bY = Clamp(0.24f / Math.Max(0.16f, sy), 0.11f, 0.38f);
            float bZ = Clamp(0.24f / Math.Max(0.16f, sz), 0.11f, 0.38f);

            GlNative.glColor4f(r, g, b, _primitiveAlpha);
            GlNative.glBegin(GlNative.GL_QUADS);
            // 상면 (+Y: T=+X, B=+Z)
            GlNative.glNormal3f(0, 1, 0);
            GlNative.glTexCoord4f(-1f, -1f, bX, bZ); GlNative.glVertex3f(x0, y1, z0);
            GlNative.glTexCoord4f(-1f,  1f, bX, bZ); GlNative.glVertex3f(x0, y1, z1);
            GlNative.glTexCoord4f( 1f,  1f, bX, bZ); GlNative.glVertex3f(x1, y1, z1);
            GlNative.glTexCoord4f( 1f, -1f, bX, bZ); GlNative.glVertex3f(x1, y1, z0);
            // 앞면 (+Z: T=+X, B=+Y)
            GlNative.glNormal3f(0, 0, 1);
            GlNative.glTexCoord4f(-1f, -1f, bX, bY); GlNative.glVertex3f(x0, y0, z1);
            GlNative.glTexCoord4f( 1f, -1f, bX, bY); GlNative.glVertex3f(x1, y0, z1);
            GlNative.glTexCoord4f( 1f,  1f, bX, bY); GlNative.glVertex3f(x1, y1, z1);
            GlNative.glTexCoord4f(-1f,  1f, bX, bY); GlNative.glVertex3f(x0, y1, z1);
            // 뒷면 (-Z: T=+X, B=+Y)
            GlNative.glNormal3f(0, 0, -1);
            GlNative.glTexCoord4f( 1f, -1f, bX, bY); GlNative.glVertex3f(x1, y0, z0);
            GlNative.glTexCoord4f(-1f, -1f, bX, bY); GlNative.glVertex3f(x0, y0, z0);
            GlNative.glTexCoord4f(-1f,  1f, bX, bY); GlNative.glVertex3f(x0, y1, z0);
            GlNative.glTexCoord4f( 1f,  1f, bX, bY); GlNative.glVertex3f(x1, y1, z0);
            // 우측면 (+X: T=+Z, B=+Y)
            GlNative.glNormal3f(1, 0, 0);
            GlNative.glTexCoord4f( 1f, -1f, bZ, bY); GlNative.glVertex3f(x1, y0, z1);
            GlNative.glTexCoord4f(-1f, -1f, bZ, bY); GlNative.glVertex3f(x1, y0, z0);
            GlNative.glTexCoord4f(-1f,  1f, bZ, bY); GlNative.glVertex3f(x1, y1, z0);
            GlNative.glTexCoord4f( 1f,  1f, bZ, bY); GlNative.glVertex3f(x1, y1, z1);
            // 좌측면 (-X: T=+Z, B=+Y)
            GlNative.glNormal3f(-1, 0, 0);
            GlNative.glTexCoord4f(-1f, -1f, bZ, bY); GlNative.glVertex3f(x0, y0, z0);
            GlNative.glTexCoord4f( 1f, -1f, bZ, bY); GlNative.glVertex3f(x0, y0, z1);
            GlNative.glTexCoord4f( 1f,  1f, bZ, bY); GlNative.glVertex3f(x0, y1, z1);
            GlNative.glTexCoord4f(-1f,  1f, bZ, bY); GlNative.glVertex3f(x0, y1, z0);
            GlNative.glEnd();
            GlNative.glTexCoord4f(0f, 0f, 0f, 0f);
        }

        private static void DrawPyramid(float cx, float y0, float cz, float baseSize, float height, float r, float g, float b)
        {
            float h = baseSize * 0.5f;
            float y1 = y0 + height;
            GlNative.glColor4f(r, g, b, _primitiveAlpha);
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

        /// <summary>+Z 방향으로 경사진 3D 쐐기(Wedge) 장갑판 · 날개 · 선체 프리미티브.</summary>
        private static void DrawWedge(float cx, float cy, float cz, float sx, float sy, float sz, float r, float g, float b)
        {
            float hx = sx * 0.5f, hy = sy * 0.5f, hz = sz * 0.5f;
            float x0 = cx - hx, x1 = cx + hx, y0 = cy - hy, y1 = cy + hy, z0 = cz - hz, z1 = cz + hz;
            float slLen = (float)Math.Sqrt(sy * sy + sz * sz);
            float ny = sz / Math.Max(0.001f, slLen), nz = sy / Math.Max(0.001f, slLen);
            GlNative.glColor4f(r, g, b, _primitiveAlpha);
            GlNative.glTexCoord4f(0f, 0f, 0f, 0f);
            GlNative.glBegin(GlNative.GL_QUADS);
            // 바닥 (-Y)
            GlNative.glNormal3f(0, -1, 0);
            GlNative.glVertex3f(x0, y0, z0); GlNative.glVertex3f(x1, y0, z0); GlNative.glVertex3f(x1, y0, z1); GlNative.glVertex3f(x0, y0, z1);
            // 뒷면 (-Z)
            GlNative.glNormal3f(0, 0, -1);
            GlNative.glVertex3f(x1, y0, z0); GlNative.glVertex3f(x0, y0, z0); GlNative.glVertex3f(x0, y1, z0); GlNative.glVertex3f(x1, y1, z0);
            // 경사 상면 (+Y/+Z)
            GlNative.glNormal3f(0, ny, nz);
            GlNative.glVertex3f(x0, y1, z0); GlNative.glVertex3f(x0, y0, z1); GlNative.glVertex3f(x1, y0, z1); GlNative.glVertex3f(x1, y1, z0);
            GlNative.glEnd();
            GlNative.glBegin(GlNative.GL_TRIANGLES);
            // 좌측면 (-X)
            GlNative.glNormal3f(-1, 0, 0);
            GlNative.glVertex3f(x0, y0, z0); GlNative.glVertex3f(x0, y0, z1); GlNative.glVertex3f(x0, y1, z0);
            // 우측면 (+X)
            GlNative.glNormal3f(1, 0, 0);
            GlNative.glVertex3f(x1, y0, z1); GlNative.glVertex3f(x1, y0, z0); GlNative.glVertex3f(x1, y1, z0);
            GlNative.glEnd();
        }

        /// <summary>Z축 6각 원통 (포신 · 총열 · 제트 노즐 · 로켓포드용).</summary>
        private static void DrawHexCylZ(float cx, float cy, float cz, float rad, float len, float r, float g, float b)
        {
            float hz = len * 0.5f, z0 = cz - hz, z1 = cz + hz;
            GlNative.glColor4f(r, g, b, _primitiveAlpha);
            GlNative.glTexCoord4f(0f, 0f, 0f, 0f);
            GlNative.glBegin(GlNative.GL_QUADS);
            for (int i = 0; i < 6; i++)
            {
                double a0 = i * (Math.PI / 3.0), a1 = (i + 1) * (Math.PI / 3.0);
                float c0 = (float)Math.Cos(a0), s0 = (float)Math.Sin(a0);
                float c1 = (float)Math.Cos(a1), s1 = (float)Math.Sin(a1);
                GlNative.glNormal3f((c0 + c1) * 0.5f, (s0 + s1) * 0.5f, 0f);
                GlNative.glVertex3f(cx + c0 * rad, cy + s0 * rad, z0);
                GlNative.glVertex3f(cx + c1 * rad, cy + s1 * rad, z0);
                GlNative.glVertex3f(cx + c1 * rad, cy + s1 * rad, z1);
                GlNative.glVertex3f(cx + c0 * rad, cy + s0 * rad, z1);
            }
            GlNative.glEnd();
            GlNative.glBegin(GlNative.GL_TRIANGLE_FAN);
            GlNative.glNormal3f(0, 0, 1);
            GlNative.glVertex3f(cx, cy, z1);
            for (int i = 0; i <= 6; i++)
            {
                double a = i * (Math.PI / 3.0);
                GlNative.glVertex3f(cx + (float)Math.Cos(a) * rad, cy + (float)Math.Sin(a) * rad, z1);
            }
            GlNative.glEnd();
        }

        /// <summary>Y축 6각 원통 (굴뚝 · 연료탱크 · 관제탑 · 큐폴라용).</summary>
        private static void DrawHexCylY(float cx, float cy, float cz, float rad, float height, float r, float g, float b)
        {
            float hy = height * 0.5f, y0 = cy - hy, y1 = cy + hy;
            GlNative.glColor4f(r, g, b, _primitiveAlpha);
            GlNative.glTexCoord4f(0f, 0f, 0f, 0f);
            GlNative.glBegin(GlNative.GL_QUADS);
            for (int i = 0; i < 6; i++)
            {
                double a0 = i * (Math.PI / 3.0), a1 = (i + 1) * (Math.PI / 3.0);
                float c0 = (float)Math.Cos(a0), s0 = (float)Math.Sin(a0);
                float c1 = (float)Math.Cos(a1), s1 = (float)Math.Sin(a1);
                GlNative.glNormal3f((c0 + c1) * 0.5f, 0f, (s0 + s1) * 0.5f);
                GlNative.glVertex3f(cx + c0 * rad, y0, cz + s0 * rad);
                GlNative.glVertex3f(cx + c1 * rad, y0, cz + s1 * rad);
                GlNative.glVertex3f(cx + c1 * rad, y1, cz + s1 * rad);
                GlNative.glVertex3f(cx + c0 * rad, y1, cz + s0 * rad);
            }
            GlNative.glEnd();
            GlNative.glBegin(GlNative.GL_TRIANGLE_FAN);
            GlNative.glNormal3f(0, 1, 0);
            GlNative.glVertex3f(cx, y1, cz);
            for (int i = 0; i <= 6; i++)
            {
                double a = i * (Math.PI / 3.0);
                GlNative.glVertex3f(cx + (float)Math.Cos(a) * rad, y1, cz + (float)Math.Sin(a) * rad);
            }
            GlNative.glEnd();
        }

        private static void DrawOctahedron(float s, float r, float g, float b)
        {
            GlNative.glColor4f(r, g, b, _primitiveAlpha);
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

        private void DrawConstructionOverlay3D(RaceKind race, PlaytestRtsSystem.UnitState u, float x, float groundY, float z, float r)
        {
            float prog = Clamp((float)u.BuildProgress / Math.Max(1, u.BuildTotalTicks), 0.05f, 1f);
            float fullH = u.Kind == UnitKind.Base ? 4.4f : (u.Kind == UnitKind.Factory ? 3.5f : (u.Kind == UnitKind.Turret ? 2.6f : 3.1f));

            if (race == RaceKind.Protoss)
            {
                // ── 프로토스 소환(Warp-In): 바닥 시안 워프 균열 + 상승 소환 링 + 수직 에너지 광선 ──
                float pulse = 0.5f + 0.5f * (float)Math.Sin(_animTime * 6.5f + u.Id);
                DrawFilledDisc(x, groundY + 0.045f, z, r * (1.28f + 0.08f * pulse), 0.18f, 0.86f, 1.0f, 0.26f + 0.12f * pulse);
                DrawRing(x, groundY + 0.06f, z, r * 1.32f, 2.2f, 0.34f, 0.95f, 1.0f, 0.92f);
                DrawRing(x, groundY + 0.07f, z, r * (0.78f + 0.45f * (1f - prog)), 1.6f, 0.96f, 0.86f, 0.36f, 0.78f);

                // 현재 소환 높이에서 반짝이는 수평 에너지 스캔 링
                float scanY = groundY + fullH * prog;
                DrawRing(x, scanY, z, r * (1.08f - 0.16f * prog), 2.6f, 0.48f, 0.98f, 1.0f, 0.95f);

                // 하늘에서 내려꽂히는 회전 수직 워프 광선 6줄
                GlNative.glLineWidth(1.8f);
                GlNative.glBegin(GlNative.GL_LINES);
                for (int i = 0; i < 6; i++)
                {
                    double ang = _animTime * 1.35 + i * (Math.PI / 3.0) + u.Id * 0.4;
                    float bx = x + (float)Math.Cos(ang) * r * 1.12f;
                    float bz = z + (float)Math.Sin(ang) * r * 1.12f;
                    GlNative.glColor4f(0.32f, 0.94f, 1.0f, 0.82f);
                    GlNative.glVertex3f(bx, groundY + 0.08f, bz);
                    GlNative.glColor4f(0.75f, 0.98f, 1.0f, 0.08f);
                    GlNative.glVertex3f(bx, groundY + fullH + 2.6f, bz);
                }
                GlNative.glEnd();
            }
            else if (race == RaceKind.Zerg)
            {
                // ── 저그 변태(Morph): 맥동하는 보라-자주 생체 크립 웅덩이 + 유기체 맥박 링 ──
                float throb = (float)Math.Sin(_animTime * 5.2f + u.Id * 1.3f);
                float poolR = r * (1.30f + 0.18f * prog + 0.06f * throb);
                DrawFilledDisc(x, groundY + 0.04f, z, poolR, 0.34f, 0.11f, 0.30f, 0.62f);
                DrawFilledDisc(x, groundY + 0.05f, z, poolR * 0.72f, 0.56f, 0.18f, 0.44f, 0.48f);
                DrawRing(x, groundY + 0.06f, z, poolR * 0.96f, 2.0f, 0.84f, 0.28f, 0.72f, 0.68f + 0.20f * throb);
                DrawRing(x, groundY + 0.65f + prog * 0.85f, z, r * (0.95f + 0.08f * throb), 1.6f, 0.58f, 0.95f, 0.30f, 0.55f);
            }
            else
            {
                // ── 테란 건설(Construction): 황색/강철 X-트러스 철골 비계 + 상승 조립 프레임 + 코너 경고등 ──
                float half = r * 1.08f;
                float x0 = x - half, x1 = x + half;
                float z0 = z - half, z1 = z + half;
                float y0 = groundY + 0.06f;
                float y1 = groundY + fullH;
                float curY = groundY + fullH * prog;

                // 외곽 철골 케이지 (강철 그레이)
                DrawWireBox(x, groundY + fullH * 0.5f, z, half * 2f, fullH, half * 2f, 0.62f, 0.68f, 0.74f, 0.82f);

                // 4면 X자 안전 대각선 트러스 (안전 옐로우-오렌지)
                GlNative.glLineWidth(1.6f);
                GlNative.glColor4f(0.96f, 0.72f, 0.16f, 0.78f);
                GlNative.glBegin(GlNative.GL_LINES);
                GlNative.glVertex3f(x0, y0, z1); GlNative.glVertex3f(x1, y1, z1);
                GlNative.glVertex3f(x1, y0, z1); GlNative.glVertex3f(x0, y1, z1);
                GlNative.glVertex3f(x0, y0, z0); GlNative.glVertex3f(x1, y1, z0);
                GlNative.glVertex3f(x1, y0, z0); GlNative.glVertex3f(x0, y1, z0);
                GlNative.glVertex3f(x0, y0, z0); GlNative.glVertex3f(x0, y1, z1);
                GlNative.glVertex3f(x0, y0, z1); GlNative.glVertex3f(x0, y1, z0);
                GlNative.glVertex3f(x1, y0, z0); GlNative.glVertex3f(x1, y1, z1);
                GlNative.glVertex3f(x1, y0, z1); GlNative.glVertex3f(x1, y1, z0);
                GlNative.glEnd();

                // 현재 조립 높이 수평 크레인/용접 프레임 (밝은 주황)
                GlNative.glLineWidth(2.6f);
                GlNative.glColor4f(1.0f, 0.78f, 0.22f, 0.95f);
                GlNative.glBegin(GlNative.GL_LINE_LOOP);
                GlNative.glVertex3f(x0, curY, z0);
                GlNative.glVertex3f(x1, curY, z0);
                GlNative.glVertex3f(x1, curY, z1);
                GlNative.glVertex3f(x0, curY, z1);
                GlNative.glEnd();

                // 코너 점멸 경고등
                if (((int)(_animTime * 4.5f) + u.Id) % 2 == 0)
                {
                    DrawFilledDisc(x0, y0 + 0.04f, z0, 0.24f, 1.0f, 0.62f, 0.12f, 0.92f);
                    DrawFilledDisc(x1, y0 + 0.04f, z0, 0.24f, 1.0f, 0.62f, 0.12f, 0.92f);
                    DrawFilledDisc(x1, y0 + 0.04f, z1, 0.24f, 1.0f, 0.62f, 0.12f, 0.92f);
                    DrawFilledDisc(x0, y0 + 0.04f, z1, 0.24f, 1.0f, 0.62f, 0.12f, 0.92f);
                }
            }
        }

        private void DrawTerranScaffoldPillars3D(float r, float fullH, float prog)
        {
            float p = r * 1.04f;
            float h = fullH * 0.96f;
            for (int sx = -1; sx <= 1; sx += 2)
                for (int sz = -1; sz <= 1; sz += 2)
                {
                    DrawBox(sx * p, h * 0.5f, sz * p, 0.18f, h, 0.18f, 0.46f, 0.50f, 0.55f);
                    DrawBox(sx * p, h * prog, sz * p, 0.30f, 0.22f, 0.30f, 0.95f, 0.70f, 0.16f);
                }
        }

        private void DrawZergMorphCocoon3D(float r, float fullH, float morph01, int unitId, float cr, float cg, float cb)
        {
            // 숨 쉬듯 꿈틀거리는 저그 변태 고치(Egg Sac / Cocoon)
            float throb = (float)Math.Sin(_animTime * 5.8f + unitId * 1.37f);
            float throb2 = (float)Math.Cos(_animTime * 3.7f + unitId * 0.83f);
            float grow = 0.52f + 0.48f * morph01;
            float sx = grow * (1f + 0.09f * throb);
            float sy = grow * (1f - 0.07f * throb + 0.04f * throb2);
            float sz = grow * (1f + 0.09f * throb2);
            float cocH = Math.Min(fullH * 0.78f, r * 1.45f);

            GlNative.glPushMatrix();
            GlNative.glScalef(sx, sy, sz);
            // 하부 점액 받침 + 거대 유기체 고치 몸통
            DrawHexCylY(0f, cocH * 0.20f, 0f, r * 1.12f, cocH * 0.42f, 0.34f, 0.14f, 0.28f);
            DrawHexCylY(0f, cocH * 0.58f, 0f, r * 0.92f, cocH * 0.62f, 0.48f * 0.65f + cr * 0.35f, 0.18f * 0.65f + cg * 0.35f, 0.38f * 0.65f + cb * 0.35f);
            DrawPyramid(0f, cocH * 0.84f, 0f, r * 1.15f, cocH * 0.52f, 0.58f * 0.55f + cr * 0.45f, 0.20f * 0.55f + cg * 0.45f, 0.46f * 0.55f + cb * 0.45f);
            // 맥동하는 생체 핏줄/기낭 돌기 4개
            for (int i = 0; i < 4; i++)
            {
                float ang = i * 90f + 45f;
                GlNative.glPushMatrix();
                GlNative.glRotatef(ang, 0f, 1f, 0f);
                DrawBox(r * 0.74f, cocH * 0.48f, 0f, 0.36f, cocH * 0.46f, 0.44f, 0.68f, 0.24f, 0.52f);
                GlNative.glPopMatrix();
            }
            // 상단 발광 생체 핵 (부화가 가까워질수록 밝아짐)
            float glow = 0.45f + 0.55f * morph01;
            DrawHexCylY(0f, cocH * 0.92f, 0f, r * 0.34f, 0.28f, 0.45f * glow, 0.94f * glow, 0.28f * glow);
            GlNative.glPopMatrix();
        }

        private void DrawZergMorphCocoonShell3D(float r, float fullH, float shellScale, int unitId)
        {
            float cocH = Math.Min(fullH * 0.60f, r * 1.15f) * shellScale;
            for (int i = 0; i < 4; i++)
            {
                float ang = i * 90f + (unitId * 17 % 45);
                GlNative.glPushMatrix();
                GlNative.glRotatef(ang, 0f, 1f, 0f);
                GlNative.glTranslatef(r * (0.85f + (1f - shellScale) * 0.45f), cocH * 0.45f, 0f);
                GlNative.glRotatef(-28f * (1f - shellScale), 0f, 0f, 1f);
                DrawBox(0f, 0f, 0f, 0.42f * shellScale + 0.12f, cocH, r * 0.72f * shellScale + 0.25f, 0.42f, 0.16f, 0.34f);
                GlNative.glPopMatrix();
            }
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
