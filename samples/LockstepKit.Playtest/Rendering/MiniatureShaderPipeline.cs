using System;
using System.Text;

namespace LockstepKit.Playtest.Rendering
{
    /// <summary>
    /// 외부 에셋·NuGet 0바이트 — 순수 GLSL 1.20 텍스트(~3.5KB) + FBO로 구현한
    /// '미니어쳐 디오라마(Tilt-Shift + 2048x2048 PCF 소프트 그림자 + 림라이트/스페큘러 + 마이크로 블룸)' 파이프라인.
    /// 구형 GPU/소프트웨어 드라이버에서 미지원 시 안전하게 비활성화되어 기존 고정 파이프라인으로 자동 폴백합니다.
    /// </summary>
    internal sealed class MiniatureShaderPipeline : IDisposable
    {
        public const int ShadowSize = 2048;

        private readonly GlExt _gl = new GlExt();
        private bool _initialized;

        public bool IsSupported { get; private set; }
        public bool HasShadowFbo { get; private set; }
        public bool HasPostFbo { get; private set; }
        public string StatusSummary { get; private set; } = "초기화 전";

        // 셰이더 프로그램
        private uint _shadowProg;
        private uint _worldProg;
        private uint _postProg;

        // World 셰이더 유니폼 위치
        private int _uInvView = -1;
        private int _uLightVP = -1;
        private int _uCamPos = -1;
        private int _uSunDir = -1;
        private int _uTime = -1;
        private int _uUseShadow = -1;
        private int _uShadowMap = -1;
        private int _uRimBoost = -1;

        // Post (Tilt-Shift + 폭발 공간 왜곡 충격파) 셰이더 유니폼 위치
        private int _uSceneTex = -1;
        private int _uTexelSize = -1;
        private int _uBlurRadius = -1;
        private int _uPostTime = -1;
        private int _uAspect = -1;
        private int _uWaveCount = -1;
        private readonly int[] _uWaves = new int[MaxShockwaves];

        private const int MaxShockwaves = 6;
        private struct Shockwave
        {
            public bool Active;
            public float Wx, Wy, Wz;
            public float Age, Life, MaxUvRadius, Strength;
        }
        private readonly Shockwave[] _shockwaves = new Shockwave[MaxShockwaves];
        private int _shockwaveCursor;

        // Shadow Map FBO (2048x2048 Depth)
        private uint _shadowFbo;
        private uint _shadowDepthTex;
        private GlMat4 _lightView;
        private GlMat4 _lightProj;
        private GlMat4 _lightVP;

        // Scene Color FBO (Viewport 크기 동적 추적)
        private uint _sceneFbo;
        private uint _sceneColorTex;
        private uint _sceneDepthRbo;
        private int _sceneW;
        private int _sceneH;

        private readonly uint[] _tmpId = new uint[1];
        private static readonly float[] SunDirNorm = NormalizeVec3(18f, 38f, 22f);

        public bool Initialize()
        {
            if (_initialized) return IsSupported;
            _initialized = true;

            try
            {
                if (!_gl.Load() || !_gl.HasShaders)
                {
                    StatusSummary = "GLSL 미지원 (고정 파이프라인 폴백)";
                    IsSupported = false;
                    return false;
                }

                _worldProg = LinkProgram(WorldVertGlsl, WorldFragGlsl, out string wErr);
                if (_worldProg == 0)
                {
                    StatusSummary = $"World 셰이더 폴백: {wErr}";
                    IsSupported = false;
                    return false;
                }

                _uInvView = _gl.GetUniformLocation(_worldProg, "uInvView");
                _uLightVP = _gl.GetUniformLocation(_worldProg, "uLightVP");
                _uCamPos = _gl.GetUniformLocation(_worldProg, "uCamPos");
                _uSunDir = _gl.GetUniformLocation(_worldProg, "uSunDir");
                _uTime = _gl.GetUniformLocation(_worldProg, "uTime");
                _uUseShadow = _gl.GetUniformLocation(_worldProg, "uUseShadow");
                _uShadowMap = _gl.GetUniformLocation(_worldProg, "uShadowMap");
                _uRimBoost = _gl.GetUniformLocation(_worldProg, "uRimBoost");

                if (_gl.HasFbo)
                {
                    _shadowProg = LinkProgram(ShadowVertGlsl, ShadowFragGlsl, out _);
                    if (_shadowProg != 0)
                        HasShadowFbo = CreateShadowFbo();

                    _postProg = LinkProgram(PostVertGlsl, PostFragGlsl, out _);
                    if (_postProg != 0)
                    {
                        _uSceneTex = _gl.GetUniformLocation(_postProg, "uSceneTex");
                        _uTexelSize = _gl.GetUniformLocation(_postProg, "uTexelSize");
                        _uBlurRadius = _gl.GetUniformLocation(_postProg, "uBlurRadius");
                        _uPostTime = _gl.GetUniformLocation(_postProg, "uTime");
                        _uAspect = _gl.GetUniformLocation(_postProg, "uAspect");
                        _uWaveCount = _gl.GetUniformLocation(_postProg, "uWaveCount");
                        for (int wi = 0; wi < MaxShockwaves; wi++)
                            _uWaves[wi] = _gl.GetUniformLocation(_postProg, "uWave" + wi);
                        HasPostFbo = true;
                    }
                }

                IsSupported = true;
                StatusSummary = $"GLSL OK (Shadow={(HasShadowFbo ? "2048PCF" : "Off")}, TiltShift={(HasPostFbo ? "On" : "Off")})";
                return true;
            }
            catch (Exception ex)
            {
                StatusSummary = $"셰이더 폴백: {ex.Message}";
                IsSupported = false;
                return false;
            }
        }

        private bool CreateShadowFbo()
        {
            _gl.GenFramebuffers(1, _tmpId);
            _shadowFbo = _tmpId[0];

            GlNative.glGenTextures(1, _tmpId);
            _shadowDepthTex = _tmpId[0];

            GlNative.glBindTexture(GlNative.GL_TEXTURE_2D, _shadowDepthTex);
            GlNative.glTexImage2D(GlNative.GL_TEXTURE_2D, 0, GlNative.GL_DEPTH_COMPONENT24, ShadowSize, ShadowSize, 0,
                GlNative.GL_DEPTH_COMPONENT, GlNative.GL_FLOAT, IntPtr.Zero);
            GlNative.glTexParameteri(GlNative.GL_TEXTURE_2D, GlNative.GL_TEXTURE_MIN_FILTER, GlNative.GL_NEAREST);
            GlNative.glTexParameteri(GlNative.GL_TEXTURE_2D, GlNative.GL_TEXTURE_MAG_FILTER, GlNative.GL_NEAREST);
            GlNative.glTexParameteri(GlNative.GL_TEXTURE_2D, GlNative.GL_TEXTURE_WRAP_S, GlNative.GL_CLAMP_TO_BORDER);
            GlNative.glTexParameteri(GlNative.GL_TEXTURE_2D, GlNative.GL_TEXTURE_WRAP_T, GlNative.GL_CLAMP_TO_BORDER);
            GlNative.glTexParameterfv(GlNative.GL_TEXTURE_2D, GlNative.GL_TEXTURE_BORDER_COLOR, new[] { 1f, 1f, 1f, 1f });
            GlNative.glBindTexture(GlNative.GL_TEXTURE_2D, 0);

            _gl.BindFramebuffer(GlNative.GL_FRAMEBUFFER, _shadowFbo);
            _gl.FramebufferTexture2D(GlNative.GL_FRAMEBUFFER, GlNative.GL_DEPTH_ATTACHMENT, GlNative.GL_TEXTURE_2D, _shadowDepthTex, 0);
            GlNative.glDrawBuffer(GlNative.GL_NONE);
            GlNative.glReadBuffer(GlNative.GL_NONE);

            uint status = _gl.CheckFramebufferStatus(GlNative.GL_FRAMEBUFFER);
            _gl.BindFramebuffer(GlNative.GL_FRAMEBUFFER, 0);
            GlNative.glDrawBuffer(GlNative.GL_BACK);
            GlNative.glReadBuffer(GlNative.GL_BACK);

            if (status != GlNative.GL_FRAMEBUFFER_COMPLETE)
            {
                DestroyShadowFbo();
                return false;
            }
            return true;
        }

        private bool EnsureSceneFbo(int w, int h)
        {
            if (!HasPostFbo || w <= 0 || h <= 0) return false;
            if (_sceneFbo != 0 && _sceneW == w && _sceneH == h) return true;

            DestroySceneFbo();
            _sceneW = w;
            _sceneH = h;

            _gl.GenFramebuffers(1, _tmpId);
            _sceneFbo = _tmpId[0];

            GlNative.glGenTextures(1, _tmpId);
            _sceneColorTex = _tmpId[0];
            GlNative.glBindTexture(GlNative.GL_TEXTURE_2D, _sceneColorTex);
            GlNative.glTexImage2D(GlNative.GL_TEXTURE_2D, 0, (int)GlNative.GL_RGBA, w, h, 0,
                GlNative.GL_RGBA, GlNative.GL_UNSIGNED_BYTE, IntPtr.Zero);
            GlNative.glTexParameteri(GlNative.GL_TEXTURE_2D, GlNative.GL_TEXTURE_MIN_FILTER, GlNative.GL_LINEAR);
            GlNative.glTexParameteri(GlNative.GL_TEXTURE_2D, GlNative.GL_TEXTURE_MAG_FILTER, GlNative.GL_LINEAR);
            GlNative.glTexParameteri(GlNative.GL_TEXTURE_2D, GlNative.GL_TEXTURE_WRAP_S, GlNative.GL_CLAMP_TO_EDGE);
            GlNative.glTexParameteri(GlNative.GL_TEXTURE_2D, GlNative.GL_TEXTURE_WRAP_T, GlNative.GL_CLAMP_TO_EDGE);
            GlNative.glBindTexture(GlNative.GL_TEXTURE_2D, 0);

            _gl.GenRenderbuffers(1, _tmpId);
            _sceneDepthRbo = _tmpId[0];
            _gl.BindRenderbuffer(GlNative.GL_RENDERBUFFER, _sceneDepthRbo);
            _gl.RenderbufferStorage(GlNative.GL_RENDERBUFFER, (uint)GlNative.GL_DEPTH_COMPONENT24, w, h);
            _gl.BindRenderbuffer(GlNative.GL_RENDERBUFFER, 0);

            _gl.BindFramebuffer(GlNative.GL_FRAMEBUFFER, _sceneFbo);
            _gl.FramebufferTexture2D(GlNative.GL_FRAMEBUFFER, GlNative.GL_COLOR_ATTACHMENT0, GlNative.GL_TEXTURE_2D, _sceneColorTex, 0);
            _gl.FramebufferRenderbuffer(GlNative.GL_FRAMEBUFFER, GlNative.GL_DEPTH_ATTACHMENT, GlNative.GL_RENDERBUFFER, _sceneDepthRbo);

            uint status = _gl.CheckFramebufferStatus(GlNative.GL_FRAMEBUFFER);
            _gl.BindFramebuffer(GlNative.GL_FRAMEBUFFER, 0);
            if (status != GlNative.GL_FRAMEBUFFER_COMPLETE)
            {
                DestroySceneFbo();
                HasPostFbo = false;
                return false;
            }
            return true;
        }

        /// <summary>1단계: 태양광 시점 2048x2048 섀도우 맵 패스 시작.</summary>
        public bool BeginShadowPass(float focusX, float focusZ, float camDist)
        {
            if (!IsSupported || !HasShadowFbo || _shadowProg == 0) return false;

            float halfExtent = Math.Max(38f, Math.Min(115f, camDist * 1.18f));
            // 텍셀 격자 스냅으로 카메라 팬 시 그림자 떨림(Shimmer) 제거!
            float texelWorld = (halfExtent * 2f) / ShadowSize;
            float snapX = (float)Math.Floor(focusX / texelWorld) * texelWorld;
            float snapZ = (float)Math.Floor(focusZ / texelWorld) * texelWorld;

            float lightDist = 110f;
            float lx = snapX + SunDirNorm[0] * lightDist;
            float ly = SunDirNorm[1] * lightDist;
            float lz = snapZ + SunDirNorm[2] * lightDist;

            _lightView = GlMat4.LookAt(lx, ly, lz, snapX, 0f, snapZ, 0f, 1f, 0f);
            _lightProj = GlMat4.Ortho(-halfExtent, halfExtent, -halfExtent, halfExtent, 10f, 240f);
            _lightVP = GlMat4.Multiply(_lightProj, _lightView);

            _gl.BindFramebuffer(GlNative.GL_FRAMEBUFFER, _shadowFbo);
            GlNative.glViewport(0, 0, ShadowSize, ShadowSize);
            GlNative.glClear(GlNative.GL_DEPTH_BUFFER_BIT);
            GlNative.glEnable(GlNative.GL_DEPTH_TEST);
            GlNative.glDepthMask(true);
            GlNative.glEnable(GlNative.GL_POLYGON_OFFSET_FILL);
            GlNative.glPolygonOffset(2.2f, 4.5f);

            GlNative.glMatrixMode(GlNative.GL_PROJECTION);
            GlNative.glLoadMatrixf(_lightProj.M);
            GlNative.glMatrixMode(GlNative.GL_MODELVIEW);
            GlNative.glLoadMatrixf(_lightView.M);

            _gl.UseProgram(_shadowProg);
            return true;
        }

        public void EndShadowPass()
        {
            if (!IsSupported) return;
            _gl.UseProgram(0);
            GlNative.glDisable(GlNative.GL_POLYGON_OFFSET_FILL);
            _gl.BindFramebuffer(GlNative.GL_FRAMEBUFFER, 0);
        }

        /// <summary>2단계: 3D 씬을 오프스크린 Color FBO로 캡처 시작 (Tilt-Shift 후처리용).</summary>
        public bool BeginSceneCapture(int w, int h)
        {
            if (!IsSupported || !EnsureSceneFbo(w, h)) return false;
            _gl.BindFramebuffer(GlNative.GL_FRAMEBUFFER, _sceneFbo);
            GlNative.glViewport(0, 0, w, h);
            return true;
        }

        /// <summary>2-A: 월드 미니어쳐 표면 셰이더 바인딩 (지형·자원·유닛·건물 공용).</summary>
        public void BeginWorldShader(in GlMat4 invView, float camEx, float camEy, float camEz, float animTime, float rimBoost, bool useShadow = true)
        {
            if (!IsSupported || _worldProg == 0) return;

            _gl.UseProgram(_worldProg);
            if (_uInvView >= 0) _gl.UniformMatrix4fv(_uInvView, 1, false, invView.M);
            if (_uLightVP >= 0 && _lightVP.M != null) _gl.UniformMatrix4fv(_uLightVP, 1, false, _lightVP.M);
            if (_uCamPos >= 0) _gl.Uniform3f(_uCamPos, camEx, camEy, camEz);
            if (_uSunDir >= 0) _gl.Uniform3f(_uSunDir, SunDirNorm[0], SunDirNorm[1], SunDirNorm[2]);
            if (_uTime >= 0) _gl.Uniform1f(_uTime, animTime);
            if (_uRimBoost >= 0) _gl.Uniform1f(_uRimBoost, rimBoost);

            bool bindShadow = useShadow && HasShadowFbo && _shadowDepthTex != 0 && _lightVP.M != null;
            if (_uUseShadow >= 0) _gl.Uniform1i(_uUseShadow, bindShadow ? 1 : 0);
            if (bindShadow && _uShadowMap >= 0)
            {
                _gl.ActiveTexture(GlNative.GL_TEXTURE1);
                GlNative.glBindTexture(GlNative.GL_TEXTURE_2D, _shadowDepthTex);
                _gl.Uniform1i(_uShadowMap, 1);
                _gl.ActiveTexture(GlNative.GL_TEXTURE0);
            }
        }

        public void SetRimBoost(float rimBoost)
        {
            if (IsSupported && _worldProg != 0 && _uRimBoost >= 0)
                _gl.Uniform1f(_uRimBoost, rimBoost);
        }

        public void PauseWorldShader()
        {
            if (IsSupported) _gl.UseProgram(0);
        }

        public void ResumeWorldShader()
        {
            if (IsSupported && _worldProg != 0) _gl.UseProgram(_worldProg);
        }

        public void EndWorldShader()
        {
            if (!IsSupported) return;
            _gl.UseProgram(0);
            if (HasShadowFbo)
            {
                _gl.ActiveTexture(GlNative.GL_TEXTURE1);
                GlNative.glBindTexture(GlNative.GL_TEXTURE_2D, 0);
                _gl.ActiveTexture(GlNative.GL_TEXTURE0);
            }
        }

        /// <summary>폭발 월드 좌표에 화면 공간 충격파 굴절(공간 왜곡)을 등록합니다 (Zero-GC · 표현 전용).</summary>
        public void AddShockwave(float wx, float wy, float wz, float maxUvRadius, float strength, float duration)
        {
            int slot = -1;
            for (int i = 0; i < MaxShockwaves; i++)
            {
                if (!_shockwaves[i].Active) { slot = i; break; }
            }
            if (slot < 0)
            {
                slot = _shockwaveCursor;
                _shockwaveCursor = (_shockwaveCursor + 1) % MaxShockwaves;
            }
            _shockwaves[slot] = new Shockwave
            {
                Active = true,
                Wx = wx, Wy = wy, Wz = wz,
                Age = 0f,
                Life = Math.Max(0.18f, duration),
                MaxUvRadius = maxUvRadius,
                Strength = strength,
            };
        }

        public void UpdateShockwaves(float dt)
        {
            if (dt <= 0f) return;
            for (int i = 0; i < MaxShockwaves; i++)
            {
                if (!_shockwaves[i].Active) continue;
                _shockwaves[i].Age += dt;
                if (_shockwaves[i].Age >= _shockwaves[i].Life)
                    _shockwaves[i].Active = false;
            }
        }

        /// <summary>3단계: 오프스크린 3D 씬을 틸트시프트 미니어쳐 보케 + 폭발 공간 왜곡 충격파 + 마이크로블룸으로 출력!</summary>
        public void EndSceneCaptureAndPresentTiltShift(int w, int h, float camDist, float animTime, GlMat4 viewProj, bool matricesValid, float blurScale = 1f)
        {
            if (!IsSupported || _sceneFbo == 0 || _postProg == 0) return;

            _gl.BindFramebuffer(GlNative.GL_FRAMEBUFFER, 0);
            GlNative.glViewport(0, 0, w, h);
            GlNative.glDisable(GlNative.GL_DEPTH_TEST);
            GlNative.glDisable(GlNative.GL_LIGHTING);
            GlNative.glDisable(GlNative.GL_BLEND);

            GlNative.glMatrixMode(GlNative.GL_PROJECTION);
            GlNative.glLoadIdentity();
            GlNative.glOrtho(0, 1, 0, 1, -1, 1);
            GlNative.glMatrixMode(GlNative.GL_MODELVIEW);
            GlNative.glLoadIdentity();

            _gl.UseProgram(_postProg);
            _gl.ActiveTexture(GlNative.GL_TEXTURE0);
            GlNative.glBindTexture(GlNative.GL_TEXTURE_2D, _sceneColorTex);
            if (_uSceneTex >= 0) _gl.Uniform1i(_uSceneTex, 0);
            if (_uTexelSize >= 0) _gl.Uniform2f(_uTexelSize, 1f / Math.Max(1, w), 1f / Math.Max(1, h));

            // 해상도(1080p 기준) 비례 틸트시프트 보케 반경: FHD/QHD에서도 미니어쳐 아웃포커싱이 선명하게 체감!
            float resScale = Math.Max(0.75f, h / 1080f);
            float blurRad = Math.Max(5.2f, Math.Min(11.8f, 9.6f * resScale * (58f / Math.Max(30f, camDist)))) * Math.Max(0f, blurScale);
            if (_uBlurRadius >= 0) _gl.Uniform1f(_uBlurRadius, blurRad);
            if (_uPostTime >= 0) _gl.Uniform1f(_uPostTime, animTime);
            if (_uAspect >= 0) _gl.Uniform1f(_uAspect, (float)w / Math.Max(1, h));

            // 활성 폭발 공간 왜곡 충격파를 화면 UV로 투영해 Post 셰이더로 전달
            int waveCount = 0;
            if (matricesValid && viewProj.M != null && _gl.Uniform4f != null)
            {
                float zoomScale = Math.Max(0.55f, Math.Min(1.35f, 44f / Math.Max(22f, camDist)));
                for (int i = 0; i < MaxShockwaves; i++)
                {
                    if (!_shockwaves[i].Active) continue;
                    ref var sw = ref _shockwaves[i];
                    viewProj.Transform4(sw.Wx, sw.Wy, sw.Wz, 1f, out float cx, out float cy, out _, out float cw);
                    if (cw <= 0.1f) continue;
                    float u = (cx / cw) * 0.5f + 0.5f;
                    float v = (cy / cw) * 0.5f + 0.5f;
                    if (u < -0.45f || u > 1.45f || v < -0.45f || v > 1.45f) continue;

                    float p = Math.Max(0f, Math.Min(1f, sw.Age / sw.Life));
                    float curR = sw.MaxUvRadius * zoomScale * (float)Math.Pow(p, 0.70);
                    float fade = (1f - p) * (1f - p);
                    float curStr = sw.Strength * fade;
                    if (curStr <= 0.0005f) continue;

                    if (_uWaves[waveCount] >= 0)
                        _gl.Uniform4f(_uWaves[waveCount], u, v, curR, curStr);
                    waveCount++;
                }
            }
            if (_uWaveCount >= 0) _gl.Uniform1i(_uWaveCount, waveCount);

            GlNative.glBegin(GlNative.GL_QUADS);
            GlNative.glTexCoord2f(0f, 0f); GlNative.glVertex2f(0f, 0f);
            GlNative.glTexCoord2f(1f, 0f); GlNative.glVertex2f(1f, 0f);
            GlNative.glTexCoord2f(1f, 1f); GlNative.glVertex2f(1f, 1f);
            GlNative.glTexCoord2f(0f, 1f); GlNative.glVertex2f(0f, 1f);
            GlNative.glEnd();

            _gl.UseProgram(0);
            GlNative.glBindTexture(GlNative.GL_TEXTURE_2D, 0);
            GlNative.glEnable(GlNative.GL_BLEND);
            GlNative.glEnable(GlNative.GL_DEPTH_TEST);
        }

        private uint LinkProgram(string vertSrc, string fragSrc, out string err)
        {
            err = "";
            uint vs = CompileShader(GlNative.GL_VERTEX_SHADER, vertSrc, out string vErr);
            if (vs == 0) { err = "VS: " + vErr; return 0; }
            uint fs = CompileShader(GlNative.GL_FRAGMENT_SHADER, fragSrc, out string fErr);
            if (fs == 0) { _gl.DeleteShader(vs); err = "FS: " + fErr; return 0; }

            uint prog = _gl.CreateProgram();
            _gl.AttachShader(prog, vs);
            _gl.AttachShader(prog, fs);
            _gl.LinkProgram(prog);
            _gl.DeleteShader(vs);
            _gl.DeleteShader(fs);

            _gl.GetProgramiv(prog, GlNative.GL_LINK_STATUS, out int ok);
            if (ok == 0)
            {
                var sb = new StringBuilder(512);
                _gl.GetProgramInfoLog?.Invoke(prog, sb.Capacity, out _, sb);
                err = sb.ToString();
                _gl.DeleteProgram(prog);
                return 0;
            }
            return prog;
        }

        private uint CompileShader(uint type, string src, out string err)
        {
            err = "";
            uint sh = _gl.CreateShader(type);
            _gl.ShaderSource(sh, 1, new[] { src }, null);
            _gl.CompileShader(sh);
            _gl.GetShaderiv(sh, GlNative.GL_COMPILE_STATUS, out int ok);
            if (ok == 0)
            {
                var sb = new StringBuilder(512);
                _gl.GetShaderInfoLog?.Invoke(sh, sb.Capacity, out _, sb);
                err = sb.ToString();
                _gl.DeleteShader(sh);
                return 0;
            }
            return sh;
        }

        private void DestroyShadowFbo()
        {
            if (_shadowDepthTex != 0) { _tmpId[0] = _shadowDepthTex; GlNative.glDeleteTextures(1, _tmpId); _shadowDepthTex = 0; }
            if (_shadowFbo != 0 && _gl.DeleteFramebuffers != null) { _tmpId[0] = _shadowFbo; _gl.DeleteFramebuffers(1, _tmpId); _shadowFbo = 0; }
        }

        private void DestroySceneFbo()
        {
            if (_sceneColorTex != 0) { _tmpId[0] = _sceneColorTex; GlNative.glDeleteTextures(1, _tmpId); _sceneColorTex = 0; }
            if (_sceneDepthRbo != 0 && _gl.DeleteRenderbuffers != null) { _tmpId[0] = _sceneDepthRbo; _gl.DeleteRenderbuffers(1, _tmpId); _sceneDepthRbo = 0; }
            if (_sceneFbo != 0 && _gl.DeleteFramebuffers != null) { _tmpId[0] = _sceneFbo; _gl.DeleteFramebuffers(1, _tmpId); _sceneFbo = 0; }
            _sceneW = 0; _sceneH = 0;
        }

        public void ReleaseGlResources()
        {
            if (!_initialized) return;
            DestroyShadowFbo();
            DestroySceneFbo();
            if (_shadowProg != 0 && _gl.DeleteProgram != null) { _gl.DeleteProgram(_shadowProg); _shadowProg = 0; }
            if (_worldProg != 0 && _gl.DeleteProgram != null) { _gl.DeleteProgram(_worldProg); _worldProg = 0; }
            if (_postProg != 0 && _gl.DeleteProgram != null) { _gl.DeleteProgram(_postProg); _postProg = 0; }
            IsSupported = false;
            HasShadowFbo = false;
            HasPostFbo = false;
            _initialized = false;
        }

        public void Dispose() => ReleaseGlResources();

        private static float[] NormalizeVec3(float x, float y, float z)
        {
            float l = (float)Math.Sqrt(x * x + y * y + z * z);
            return new[] { x / l, y / l, z / l };
        }

        #region GLSL 1.20 셰이더 소스 (총 ~3.5 KB ASCII — 외부 파일 0바이트!)

        private const string ShadowVertGlsl = @"
#version 120
void main() {
    gl_Position = gl_ModelViewProjectionMatrix * gl_Vertex;
}";

        private const string ShadowFragGlsl = @"
#version 120
void main() { }";

        private const string WorldVertGlsl = @"
#version 120
uniform mat4 uInvView;
uniform mat4 uLightVP;
varying vec4 vColor;
varying vec3 vWorldPos;
varying vec3 vWorldNormal;
varying vec3 vWorldTangent;
varying vec3 vWorldBitangent;
varying vec4 vBevelInfo;
varying vec4 vLightSpacePos;

void main() {
    vec4 eyePos = gl_ModelViewMatrix * gl_Vertex;
    vec4 worldPos = uInvView * eyePos;
    vWorldPos = worldPos.xyz;
    vWorldNormal = normalize(mat3(uInvView) * (gl_NormalMatrix * gl_Normal));

    // 박스 6면 법선(±X, ±Y, ±Z)에서 접선/종접선 자동 산출 → 폴리곤 0개 추가로 둥근 베벨 노멀 구현!
    vec3 an = abs(gl_Normal);
    vec3 localT = (an.x > 0.5) ? vec3(0.0, 0.0, 1.0) : vec3(1.0, 0.0, 0.0);
    vec3 localB = (an.y > 0.5) ? vec3(0.0, 0.0, 1.0) : vec3(0.0, 1.0, 0.0);
    vWorldTangent = normalize((uInvView * (gl_ModelViewMatrix * vec4(localT, 0.0))).xyz);
    vWorldBitangent = normalize((uInvView * (gl_ModelViewMatrix * vec4(localB, 0.0))).xyz);
    vBevelInfo = gl_MultiTexCoord0;

    vColor = gl_Color;
    vLightSpacePos = uLightVP * worldPos;
    gl_Position = gl_ProjectionMatrix * eyePos;
}";

        private const string WorldFragGlsl = @"
#version 120
uniform vec3 uCamPos;
uniform vec3 uSunDir;
uniform float uTime;
uniform int uUseShadow;
uniform sampler2D uShadowMap;
uniform float uRimBoost;

varying vec4 vColor;
varying vec3 vWorldPos;
varying vec3 vWorldNormal;
varying vec3 vWorldTangent;
varying vec3 vWorldBitangent;
varying vec4 vBevelInfo;
varying vec4 vLightSpacePos;

float Hash21(vec2 p) {
    p = fract(p * vec2(123.34, 456.21));
    p += dot(p, p + 45.32);
    return fract(p.x * p.y);
}

float VNoise(vec2 p) {
    vec2 i = floor(p);
    vec2 f = fract(p);
    f = f * f * (3.0 - 2.0 * f);
    float a = Hash21(i);
    float b = Hash21(i + vec2(1.0, 0.0));
    float c = Hash21(i + vec2(0.0, 1.0));
    float d = Hash21(i + vec2(1.0, 1.0));
    return mix(mix(a, b, f.x), mix(c, d, f.x), f.y);
}

float SampleShadowPCF(vec4 lsPos, float ndl) {
    vec3 proj = lsPos.xyz / lsPos.w;
    proj = proj * 0.5 + 0.5;
    if (proj.x <= 0.002 || proj.x >= 0.998 || proj.y <= 0.002 || proj.y >= 0.998 || proj.z > 0.999)
        return 1.0;
    float bias = max(0.0014, 0.0038 * (1.0 - ndl));
    float texel = 1.0 / 2048.0;
    float lit = 0.0;
    for (int x = -1; x <= 1; x++) {
        for (int y = -1; y <= 1; y++) {
            float d = texture2D(uShadowMap, proj.xy + vec2(float(x), float(y)) * texel).r;
            lit += (proj.z - bias <= d) ? 1.0 : 0.0;
        }
    }
    return mix(0.28, 1.0, lit / 9.0);
}

void main() {
    vec3 N = normalize(vWorldNormal);
    vec3 L = normalize(uSunDir);
    vec3 V = normalize(uCamPos - vWorldPos);
    vec3 H = normalize(L + V);

    bool isWater = (vWorldPos.y < -0.10) && (vWorldPos.y > -0.22) && (vColor.a < 0.96) && (uRimBoost < 0.5);
    vec3 baseCol = vColor.rgb;
    float outAlpha = vColor.a;

    // 0) 프로시저럴 노멀 라운딩 (Bevel Shading) — 모든 유닛·건물 큐브를 매끈한 토이 블록 / 레진 피규어처럼!
    float bevelRimBoost = 0.0;
    if (uRimBoost >= 0.5 && vBevelInfo.z > 0.01 && vBevelInfo.w > 0.01) {
        vec2 uv = vBevelInfo.xy;
        vec2 bw = vBevelInfo.zw;
        float bx = sign(uv.x) * smoothstep(1.0 - bw.x, 1.0, abs(uv.x));
        float by = sign(uv.y) * smoothstep(1.0 - bw.y, 1.0, abs(uv.y));
        vec3 T = normalize(vWorldTangent);
        vec3 B = normalize(vWorldBitangent);
        N = normalize(N + T * (bx * 0.88) + B * (by * 0.88));

        // 맞닿은 블록 경계 이음새 미세 홈 음영(Seam AO) + 모서리 광택 강조
        float edgeU = smoothstep(1.0 - bw.x * 0.52, 1.0, abs(uv.x));
        float edgeV = smoothstep(1.0 - bw.y * 0.52, 1.0, abs(uv.y));
        float seam = max(edgeU, edgeV);
        float bevelBand = clamp(length(vec2(bx, by)), 0.0, 1.0);
        baseCol *= (1.0 - seam * 0.22);
        bevelRimBoost = bevelBand * 0.32;
    }

    float ndl = max(dot(N, L), 0.0);
    float shadow = (uUseShadow == 1) ? SampleShadowPCF(vLightSpacePos, ndl) : 1.0;

    // 1) 지형 프로시저럴 미니어쳐 잔디 플로킹 · 암석 층리 · 곡선 해안 모래사장 & 파도 거품!
    if (uRimBoost < 0.5 && !isWater) {
        float nMacro = VNoise(vWorldPos.xz * 0.28);
        float nMicro = VNoise(vWorldPos.xz * 2.65);
        float grain = mix(0.88, 1.12, nMacro * 0.65 + nMicro * 0.35);
        baseCol *= grain;
        if (N.y < 0.80) {
            float strata = VNoise(vec2(vWorldPos.x * 0.9 + vWorldPos.z * 0.9, vWorldPos.y * 2.4));
            baseCol *= mix(0.85, 1.13, strata);
        }
        // 물가 경계는 완만한 해안선에만 아주 은은한 수면 테두리 유지 (급경사 절벽 누수 방지)
        float shoreWave = (VNoise(vWorldPos.xz * 0.8 + vec2(uTime * 0.35, -uTime * 0.25)) - 0.5) * 0.035;
        float shoreDist = (vWorldPos.y + shoreWave) - (-0.16);
        float foamLine = (1.0 - smoothstep(0.0, 0.055, abs(shoreDist + 0.01))) * smoothstep(0.62, 0.88, N.y);
        baseCol = mix(baseCol, vec3(0.52, 0.66, 0.72), foamLine * 0.20);
    }

    // 2) 밝고 따뜻한 스튜디오 미니어쳐 반구 조명 (햇살 키 라이트 + 푸른 그림자 보색 대비!)
    float hemi = clamp(N.y * 0.5 + 0.5, 0.0, 1.0);
    vec3 ambient = mix(vec3(0.30, 0.28, 0.38), vec3(0.68, 0.80, 0.98), hemi);
    float heightAo = mix(0.84, 1.06, clamp((vWorldPos.y + 1.0) * 0.16, 0.0, 1.0));

    vec3 sunCol = vec3(1.26, 1.15, 0.96);
    vec3 diffuse = sunCol * ndl * shadow;
    vec3 shadowTint = mix(vec3(0.74, 0.82, 1.0), vec3(1.0), shadow);

    // 3) 듀얼-로브 미니어쳐 레진/장난감 광택 + 선명한 프레넬 림라이트 (+ 둥근 베벨 모서리 하이라이트!)
    float ndh = max(dot(N, H), 0.0);
    float specBroad = pow(ndh, 16.0) * (0.08 + 0.22 * uRimBoost) * shadow;
    float specSharp = pow(ndh, 64.0) * (0.04 + 0.48 * uRimBoost + bevelRimBoost * 0.45) * shadow;
    float fresnel = pow(1.0 - max(dot(N, V), 0.0), 2.8);
    vec3 rim = vec3(0.88, 0.96, 1.0) * fresnel * (0.06 + 0.34 * uRimBoost + bevelRimBoost * 0.25);

    // 4) 고해상도 프로시저럴 수면: 다중 주파수 잔물결 법선 + 커스틱스 + 부드러운 해안선 물거품!
    vec3 waterAdd = vec3(0.0);
    if (isWater) {
        vec2 wp = vWorldPos.xz;
        float r1 = VNoise(wp * 1.15 + vec2(uTime * 0.55, uTime * 0.32));
        float r2 = VNoise(wp * 2.60 - vec2(uTime * 0.42, -uTime * 0.64));
        float r3 = VNoise(wp * 5.20 + vec2(-uTime * 0.85, uTime * 0.70));
        float gx = (r1 - r2) * 0.22 + (r3 - 0.5) * 0.10;
        float gz = (r2 - r3) * 0.22 + (r1 - 0.5) * 0.10;
        vec3 wN = normalize(vec3(gx, 1.0, gz));

        float wSpec = pow(max(dot(wN, H), 0.0), 48.0) * 0.34 * shadow;
        float wFres = pow(1.0 - max(dot(wN, V), 0.0), 2.8) * 0.16;
        float caustic = smoothstep(0.58, 0.88, r1 * 0.55 + r2 * 0.45) * 0.08 * (1.0 - vColor.a * 0.5);

        // 과한 흰 물보라를 줄이고 차분한 물결 느낌만 남김
        float shallowFoam = (1.0 - smoothstep(0.32, 0.52, vColor.a)) * smoothstep(0.42, 0.75, r2 + sin(uTime * 2.2 + wp.x * 0.6 + wp.y * 0.6) * 0.10);
        baseCol = mix(baseCol, vec3(0.48, 0.64, 0.72), shallowFoam * 0.24);
        outAlpha = clamp(outAlpha + shallowFoam * 0.10, 0.0, 0.92);
        waterAdd = vec3(0.56, 0.74, 0.84) * (wSpec + wFres + caustic);
    }

    vec3 col = baseCol * (ambient * heightAo * 0.58 + diffuse * 0.78) * shadowTint + vec3(specBroad + specSharp) * vec3(1.0, 0.97, 0.90) + rim + waterAdd;

    // 원거리 부드러운 미니어쳐 스튜디오 대기 깊이감
    float dist = length(uCamPos - vWorldPos);
    float haze = smoothstep(75.0, 210.0, dist) * 0.12;
    col = mix(col, vec3(0.18, 0.26, 0.38), haze);

    gl_FragColor = vec4(col, outAlpha);
}";

        private const string PostVertGlsl = @"
#version 120
varying vec2 vUv;
void main() {
    vUv = gl_MultiTexCoord0.xy;
    gl_Position = gl_ModelViewProjectionMatrix * gl_Vertex;
}";

        private const string PostFragGlsl = @"
#version 120
uniform sampler2D uSceneTex;
uniform vec2 uTexelSize;
uniform float uBlurRadius;
uniform float uTime;
uniform float uAspect;
uniform int uWaveCount;
uniform vec4 uWave0;
uniform vec4 uWave1;
uniform vec4 uWave2;
uniform vec4 uWave3;
uniform vec4 uWave4;
uniform vec4 uWave5;
varying vec2 vUv;

void ApplyShockwave(vec4 w, vec2 baseUv, float aspect, inout vec2 uvOff, inout vec2 cDir, inout float cAmt) {
    vec2 d = baseUv - w.xy;
    vec2 da = vec2(d.x * aspect, d.y);
    float dist = length(da);
    float ringWidth = max(0.024, w.z * 0.24);
    float diff = (dist - w.z) / ringWidth;
    float band = exp(-diff * diff);
    if (band < 0.004) return;
    vec2 dir = dist > 0.0001 ? (da / dist) : vec2(0.0);
    vec2 dirUv = vec2(dir.x / max(0.5, aspect), dir.y);
    // 도넛 파동 굴절: 파면 앞쪽을 밀고 뒤쪽을 당기는 렌즈 공간 왜곡!
    uvOff += dirUv * (band * w.w * (-diff * 1.45));
    cDir += dirUv * (band * w.w);
    cAmt += band * w.w;
}

vec3 AcesFilmic(vec3 x) {
    return clamp((x * (2.51 * x + 0.03)) / (x * (2.43 * x + 0.59) + 0.14), 0.0, 1.0);
}

// 경량 FXAA 3.11 안티앨리어싱 — 건물·포탑·경사로·유닛 외곽선 픽셀 계단 현상 제거!
vec3 SampleFxaa(vec2 uv) {
    vec3 lumaW = vec3(0.299, 0.587, 0.114);
    vec3 rgbM  = texture2D(uSceneTex, uv).rgb;
    vec3 rgbNW = texture2D(uSceneTex, uv + vec2(-1.0, -1.0) * uTexelSize).rgb;
    vec3 rgbNE = texture2D(uSceneTex, uv + vec2( 1.0, -1.0) * uTexelSize).rgb;
    vec3 rgbSW = texture2D(uSceneTex, uv + vec2(-1.0,  1.0) * uTexelSize).rgb;
    vec3 rgbSE = texture2D(uSceneTex, uv + vec2( 1.0,  1.0) * uTexelSize).rgb;

    float lM  = dot(rgbM,  lumaW);
    float lNW = dot(rgbNW, lumaW);
    float lNE = dot(rgbNE, lumaW);
    float lSW = dot(rgbSW, lumaW);
    float lSE = dot(rgbSE, lumaW);

    float lMin = min(lM, min(min(lNW, lNE), min(lSW, lSE)));
    float lMax = max(lM, max(max(lNW, lNE), max(lSW, lSE)));
    if (lMax - lMin < max(0.0312, lMax * 0.10)) return rgbM;

    vec2 dir;
    dir.x = -((lNW + lNE) - (lSW + lSE));
    dir.y =  ((lNW + lSW) - (lNE + lSE));
    float dirReduce = max((lNW + lNE + lSW + lSE) * 0.03125, 0.0078125);
    float rcpDirMin = 1.0 / (min(abs(dir.x), abs(dir.y)) + dirReduce);
    dir = clamp(dir * rcpDirMin, vec2(-8.0), vec2(8.0)) * uTexelSize;

    vec3 rgbA = 0.5 * (
        texture2D(uSceneTex, clamp(uv + dir * (1.0 / 3.0 - 0.5), vec2(0.001), vec2(0.999))).rgb +
        texture2D(uSceneTex, clamp(uv + dir * (2.0 / 3.0 - 0.5), vec2(0.001), vec2(0.999))).rgb);
    vec3 rgbB = rgbA * 0.5 + 0.25 * (
        texture2D(uSceneTex, clamp(uv + dir * -0.5, vec2(0.001), vec2(0.999))).rgb +
        texture2D(uSceneTex, clamp(uv + dir *  0.5, vec2(0.001), vec2(0.999))).rgb);

    float lB = dot(rgbB, lumaW);
    return (lB < lMin || lB > lMax) ? rgbA : rgbB;
}

void main() {
    // 0) 폭발 화면 공간 충격파 왜곡(Refraction Distortion) + 파면 미세 RGB 색수차
    vec2 uvOff = vec2(0.0);
    vec2 cDir = vec2(0.0);
    float cAmt = 0.0;
    if (uWaveCount > 0) ApplyShockwave(uWave0, vUv, uAspect, uvOff, cDir, cAmt);
    if (uWaveCount > 1) ApplyShockwave(uWave1, vUv, uAspect, uvOff, cDir, cAmt);
    if (uWaveCount > 2) ApplyShockwave(uWave2, vUv, uAspect, uvOff, cDir, cAmt);
    if (uWaveCount > 3) ApplyShockwave(uWave3, vUv, uAspect, uvOff, cDir, cAmt);
    if (uWaveCount > 4) ApplyShockwave(uWave4, vUv, uAspect, uvOff, cDir, cAmt);
    if (uWaveCount > 5) ApplyShockwave(uWave5, vUv, uAspect, uvOff, cDir, cAmt);
    vec2 sampleUv = clamp(vUv + uvOff, vec2(0.001), vec2(0.999));

    // 1) 틸트시프트(Tilt-Shift) 미니어쳐 초점 밴드 (상단 교전 가독성을 위해 상부 초점 밴드 확대 + 소프트 블러)
    float distTop = max(0.0, vUv.y - 0.52);
    float distBot = max(0.0, 0.46 - vUv.y);
    float blurAmt = max(smoothstep(0.18, 0.47, distTop), smoothstep(0.16, 0.45, distBot));
    float rad = blurAmt * uBlurRadius;

    vec3 col;
    if (rad > 0.35) {
        vec3 acc = vec3(0.0);
        float wSum = 0.0;
        const float golden = 2.3999632;
        for (int i = 0; i < 20; i++) {
            float fi = float(i);
            float r = sqrt((fi + 0.5) / 20.0) * rad;
            float a = fi * golden;
            vec2 off = vec2(cos(a), sin(a)) * r * uTexelSize;
            vec3 s = texture2D(uSceneTex, clamp(sampleUv + off, vec2(0.001), vec2(0.999))).rgb;
            float luma = dot(s, vec3(0.299, 0.587, 0.114));
            float w = 1.0 + smoothstep(0.45, 1.0, luma) * 1.65;
            acc += s * w;
            wSum += w;
        }
        col = acc / max(0.0001, wSum);
    } else {
        col = SampleFxaa(sampleUv);
    }

    if (cAmt > 0.0018) {
        vec2 caOff = cDir * 0.45;
        float rCh = texture2D(uSceneTex, clamp(sampleUv + caOff, vec2(0.001), vec2(0.999))).r;
        float bCh = texture2D(uSceneTex, clamp(sampleUv - caOff, vec2(0.001), vec2(0.999))).b;
        float caMix = clamp(cAmt * 24.0, 0.0, 0.72);
        col.r = mix(col.r, rCh, caMix);
        col.b = mix(col.b, bCh, caMix);
        col += vec3(0.90, 0.96, 1.0) * min(0.16, cAmt * 3.6);
    }

    // 2) 8-tap 마이크로 블룸 (수정·레이저·쉴드·스톰·핵 폭발에 몽환적 미니어쳐 광택 후광)
    vec3 bloom = vec3(0.0);
    vec2 b1 = uTexelSize * 2.6;
    vec2 b2 = uTexelSize * 5.8;
    bloom += max(texture2D(uSceneTex, clamp(sampleUv + vec2( b1.x,  b1.y), vec2(0.001), vec2(0.999))).rgb - vec3(0.72), vec3(0.0));
    bloom += max(texture2D(uSceneTex, clamp(sampleUv + vec2(-b1.x,  b1.y), vec2(0.001), vec2(0.999))).rgb - vec3(0.72), vec3(0.0));
    bloom += max(texture2D(uSceneTex, clamp(sampleUv + vec2( b1.x, -b1.y), vec2(0.001), vec2(0.999))).rgb - vec3(0.72), vec3(0.0));
    bloom += max(texture2D(uSceneTex, clamp(sampleUv + vec2(-b1.x, -b1.y), vec2(0.001), vec2(0.999))).rgb - vec3(0.72), vec3(0.0));
    bloom += max(texture2D(uSceneTex, clamp(sampleUv + vec2( b2.x,  0.0),  vec2(0.001), vec2(0.999))).rgb - vec3(0.74), vec3(0.0)) * 0.65;
    bloom += max(texture2D(uSceneTex, clamp(sampleUv + vec2(-b2.x,  0.0),  vec2(0.001), vec2(0.999))).rgb - vec3(0.74), vec3(0.0)) * 0.65;
    bloom += max(texture2D(uSceneTex, clamp(sampleUv + vec2( 0.0,   b2.y), vec2(0.001), vec2(0.999))).rgb - vec3(0.74), vec3(0.0)) * 0.65;
    bloom += max(texture2D(uSceneTex, clamp(sampleUv + vec2( 0.0,  -b2.y), vec2(0.001), vec2(0.999))).rgb - vec3(0.74), vec3(0.0)) * 0.65;
    col += bloom * 0.16;

    // 3) ACES 필르믹 톤매핑 + 미니어쳐 장난감 색감 보정 (따뜻한 햇살 + 생생한 채도 + 부드러운 렌즈 비네팅)
    col = mix(col, AcesFilmic(col * 1.12), 0.65);
    float lum = dot(col, vec3(0.299, 0.587, 0.114));
    col = mix(vec3(lum), col, 1.24);
    col *= vec3(1.03, 1.01, 0.98);

    vec2 vc = (vUv - 0.5) * vec2(1.12, 1.04);
    float vig = 1.0 - smoothstep(0.52, 1.10, length(vc)) * 0.22;
    col *= vig;

    gl_FragColor = vec4(clamp(col, 0.0, 1.0), 1.0);
}";

        #endregion
    }
}
