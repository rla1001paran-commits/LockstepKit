using System;
using System.Runtime.InteropServices;

namespace LockstepKit.Playtest.Rendering
{
    /// <summary>
    /// 외부 NuGet 패키지 없이 Windows 내장 opengl32.dll / gdi32.dll / user32.dll을 직접 호출하는 최소 WGL/OpenGL 바인딩.
    /// </summary>
    internal static class GlNative
    {
        public const uint PFD_DOUBLEBUFFER = 0x00000001;
        public const uint PFD_DRAW_TO_WINDOW = 0x00000004;
        public const uint PFD_SUPPORT_OPENGL = 0x00000020;
        public const byte PFD_TYPE_RGBA = 0;
        public const byte PFD_MAIN_PLANE = 0;

        public const uint GL_COLOR_BUFFER_BIT = 0x00004000;
        public const uint GL_DEPTH_BUFFER_BIT = 0x00000100;

        public const uint GL_LINES = 0x0001;
        public const uint GL_LINE_LOOP = 0x0002;
        public const uint GL_TRIANGLES = 0x0004;
        public const uint GL_TRIANGLE_FAN = 0x0006;
        public const uint GL_QUADS = 0x0007;

        public const uint GL_MODELVIEW = 0x1700;
        public const uint GL_PROJECTION = 0x1701;

        public const uint GL_DEPTH_TEST = 0x0B71;
        public const uint GL_LEQUAL = 0x0203;
        public const uint GL_BLEND = 0x0BE2;
        public const uint GL_SRC_ALPHA = 0x0302;
        public const uint GL_ONE_MINUS_SRC_ALPHA = 0x0303;
        public const uint GL_LINE_SMOOTH = 0x0B20;
        public const uint GL_CULL_FACE = 0x0B44;
        public const uint GL_LIGHTING = 0x0B50;
        public const uint GL_LIGHT0 = 0x4000;
        public const uint GL_COLOR_MATERIAL = 0x0B57;
        public const uint GL_NORMALIZE = 0x0BA1;
        public const uint GL_SMOOTH = 0x1D01;
        public const uint GL_LINE_STRIP = 0x0003;

        public const uint GL_AMBIENT = 0x1200;
        public const uint GL_DIFFUSE = 0x1201;
        public const uint GL_SPECULAR = 0x1202;
        public const uint GL_POSITION = 0x1203;
        public const uint GL_FRONT_AND_BACK = 0x0408;
        public const uint GL_AMBIENT_AND_DIFFUSE = 0x1602;
        public const uint GL_COMPILE = 0x1300;
        public const uint GL_PACK_ALIGNMENT = 0x0D05;
        public const uint GL_UNPACK_ALIGNMENT = 0x0CF5;
        public const uint GL_BGRA_EXT = 0x80E1;
        public const uint GL_RGBA = 0x1908;
        public const uint GL_UNSIGNED_BYTE = 0x1401;
        public const uint GL_BACK = 0x0405;

        public const uint GL_TEXTURE_2D = 0x0DE1;
        public const uint GL_TEXTURE_MIN_FILTER = 0x2801;
        public const uint GL_TEXTURE_MAG_FILTER = 0x2800;
        public const uint GL_TEXTURE_WRAP_S = 0x2802;
        public const uint GL_TEXTURE_WRAP_T = 0x2803;
        public const int GL_LINEAR = 0x2601;
        public const int GL_NEAREST = 0x2600;
        public const int GL_CLAMP = 0x2900;
        public const uint GL_TEXTURE_ENV = 0x2300;
        public const uint GL_TEXTURE_ENV_MODE = 0x2200;
        public const int GL_MODULATE = 0x2100;
        public const uint GL_SCISSOR_TEST = 0x0C11;
        public const uint GL_POLYGON_OFFSET_FILL = 0x8037;

        public const uint GL_NONE = 0;
        public const uint GL_FRONT = 0x0404;
        public const uint GL_FLOAT = 0x1406;
        public const uint GL_DEPTH_COMPONENT = 0x1902;
        public const int GL_DEPTH_COMPONENT24 = 0x81A6;
        public const int GL_CLAMP_TO_EDGE = 0x812F;
        public const int GL_CLAMP_TO_BORDER = 0x812D;
        public const uint GL_TEXTURE_BORDER_COLOR = 0x1004;
        public const uint GL_TEXTURE0 = 0x84C0;
        public const uint GL_TEXTURE1 = 0x84C1;

        public const uint GL_FRAGMENT_SHADER = 0x8B30;
        public const uint GL_VERTEX_SHADER = 0x8B31;
        public const uint GL_COMPILE_STATUS = 0x8B81;
        public const uint GL_LINK_STATUS = 0x8B82;

        public const uint GL_FRAMEBUFFER = 0x8D40;
        public const uint GL_RENDERBUFFER = 0x8D41;
        public const uint GL_COLOR_ATTACHMENT0 = 0x8CE0;
        public const uint GL_DEPTH_ATTACHMENT = 0x8D00;
        public const uint GL_FRAMEBUFFER_COMPLETE = 0x8CD5;

        [StructLayout(LayoutKind.Sequential)]
        public struct PIXELFORMATDESCRIPTOR
        {
            public ushort nSize;
            public ushort nVersion;
            public uint dwFlags;
            public byte iPixelType;
            public byte cColorBits;
            public byte cRedBits;
            public byte cRedShift;
            public byte cGreenBits;
            public byte cGreenShift;
            public byte cBlueBits;
            public byte cBlueShift;
            public byte cAlphaBits;
            public byte cAlphaShift;
            public byte cAccumBits;
            public byte cAccumRedBits;
            public byte cAccumGreenBits;
            public byte cAccumBlueBits;
            public byte cAccumAlphaBits;
            public byte cDepthBits;
            public byte cStencilBits;
            public byte cAuxBuffers;
            public byte iLayerType;
            public byte bReserved;
            public uint dwLayerMask;
            public uint dwVisibleMask;
            public uint dwDamageMask;
        }

        [DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr hWnd);
        [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

        [DllImport("gdi32.dll")] public static extern int ChoosePixelFormat(IntPtr hdc, ref PIXELFORMATDESCRIPTOR ppfd);
        [DllImport("gdi32.dll")] public static extern bool SetPixelFormat(IntPtr hdc, int iPixelFormat, ref PIXELFORMATDESCRIPTOR ppfd);
        [DllImport("gdi32.dll")] public static extern bool SwapBuffers(IntPtr hdc);

        [DllImport("opengl32.dll")] public static extern IntPtr wglCreateContext(IntPtr hdc);
        [DllImport("opengl32.dll")] public static extern bool wglDeleteContext(IntPtr hglrc);
        [DllImport("opengl32.dll")] public static extern bool wglMakeCurrent(IntPtr hdc, IntPtr hglrc);
        [DllImport("opengl32.dll", CharSet = CharSet.Ansi, ExactSpelling = true)]
        public static extern IntPtr wglGetProcAddress(string procName);

        [DllImport("opengl32.dll")] public static extern void glViewport(int x, int y, int width, int height);
        [DllImport("opengl32.dll")] public static extern void glDrawBuffer(uint mode);
        [DllImport("opengl32.dll")] public static extern void glReadBuffer(uint mode);
        [DllImport("opengl32.dll")] public static extern void glCullFace(uint mode);
        [DllImport("opengl32.dll")] public static extern void glPixelStorei(uint pname, int param);
        [DllImport("opengl32.dll")] public static extern void glReadPixels(int x, int y, int width, int height, uint format, uint type, byte[] pixels);
        [DllImport("opengl32.dll")] public static extern void glFinish();
        [DllImport("opengl32.dll")] public static extern void glClearColor(float r, float g, float b, float a);
        [DllImport("opengl32.dll")] public static extern void glClear(uint mask);
        [DllImport("opengl32.dll")] public static extern void glEnable(uint cap);
        [DllImport("opengl32.dll")] public static extern void glDisable(uint cap);
        [DllImport("opengl32.dll")] public static extern void glDepthFunc(uint func);
        [DllImport("opengl32.dll")] public static extern void glPolygonOffset(float factor, float units);
        [DllImport("opengl32.dll")] public static extern void glDepthMask(bool flag);
        [DllImport("opengl32.dll")] public static extern void glBlendFunc(uint sfactor, uint dfactor);
        [DllImport("opengl32.dll")] public static extern void glShadeModel(uint mode);
        [DllImport("opengl32.dll")] public static extern void glLineWidth(float width);

        [DllImport("opengl32.dll")] public static extern void glMatrixMode(uint mode);
        [DllImport("opengl32.dll")] public static extern void glLoadIdentity();
        [DllImport("opengl32.dll")] public static extern void glLoadMatrixf(float[] m);
        [DllImport("opengl32.dll")] public static extern void glPushMatrix();
        [DllImport("opengl32.dll")] public static extern void glPopMatrix();
        [DllImport("opengl32.dll")] public static extern void glTranslatef(float x, float y, float z);
        [DllImport("opengl32.dll")] public static extern void glRotatef(float angle, float x, float y, float z);
        [DllImport("opengl32.dll")] public static extern void glScalef(float x, float y, float z);
        [DllImport("opengl32.dll")] public static extern void glOrtho(double left, double right, double bottom, double top, double zNear, double zFar);

        [DllImport("opengl32.dll")] public static extern void glLightfv(uint light, uint pname, float[] param);
        [DllImport("opengl32.dll")] public static extern void glColorMaterial(uint face, uint mode);

        [DllImport("opengl32.dll")] public static extern void glBegin(uint mode);
        [DllImport("opengl32.dll")] public static extern void glEnd();
        [DllImport("opengl32.dll")] public static extern void glColor3f(float r, float g, float b);
        [DllImport("opengl32.dll")] public static extern void glColor4f(float r, float g, float b, float a);
        [DllImport("opengl32.dll")] public static extern void glNormal3f(float nx, float ny, float nz);
        [DllImport("opengl32.dll")] public static extern void glVertex2f(float x, float y);
        [DllImport("opengl32.dll")] public static extern void glVertex3f(float x, float y, float z);

        [DllImport("opengl32.dll")] public static extern uint glGenLists(int range);
        [DllImport("opengl32.dll")] public static extern void glNewList(uint list, uint mode);
        [DllImport("opengl32.dll")] public static extern void glEndList();
        [DllImport("opengl32.dll")] public static extern void glCallList(uint list);
        [DllImport("opengl32.dll")] public static extern void glDeleteLists(uint list, int range);

        [DllImport("opengl32.dll")] public static extern void glGenTextures(int n, uint[] textures);
        [DllImport("opengl32.dll")] public static extern void glBindTexture(uint target, uint texture);
        [DllImport("opengl32.dll")] public static extern void glDeleteTextures(int n, uint[] textures);
        [DllImport("opengl32.dll")] public static extern void glTexParameteri(uint target, uint pname, int param);
        [DllImport("opengl32.dll")] public static extern void glTexParameterfv(uint target, uint pname, float[] param);
        [DllImport("opengl32.dll")] public static extern void glTexEnvi(uint target, uint pname, int param);
        [DllImport("opengl32.dll")] public static extern void glTexImage2D(uint target, int level, int internalformat, int width, int height, int border, uint format, uint type, IntPtr pixels);
        [DllImport("opengl32.dll")] public static extern void glTexCoord2f(float s, float t);
        [DllImport("opengl32.dll")] public static extern void glTexCoord4f(float s, float t, float r, float q);
        [DllImport("opengl32.dll")] public static extern void glScissor(int x, int y, int width, int height);
    }

    /// <summary>
    /// 외부 NuGet 없이 WGL wglGetProcAddress로 OpenGL 2.0+ GLSL 셰이더 및 FBO(OpenGL 3.0 / EXT) 함수를 동적 바인딩합니다.
    /// 구형 드라이버에서 미지원 시 안전하게 false를 반환해 기존 고정 파이프라인으로 자동 폴백합니다.
    /// </summary>
    internal sealed class GlExt
    {
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void ActiveTextureDelegate(uint texture);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate uint CreateShaderDelegate(uint type);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void ShaderSourceDelegate(uint shader, int count, string[] source, int[] length);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void CompileShaderDelegate(uint shader);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void GetShaderivDelegate(uint shader, uint pname, out int param);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void GetShaderInfoLogDelegate(uint shader, int maxLength, out int length, System.Text.StringBuilder infoLog);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate uint CreateProgramDelegate();
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void AttachShaderDelegate(uint program, uint shader);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void LinkProgramDelegate(uint program);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void GetProgramivDelegate(uint program, uint pname, out int param);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void GetProgramInfoLogDelegate(uint program, int maxLength, out int length, System.Text.StringBuilder infoLog);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void UseProgramDelegate(uint program);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void DeleteShaderDelegate(uint shader);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void DeleteProgramDelegate(uint program);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int GetUniformLocationDelegate(uint program, [MarshalAs(UnmanagedType.LPStr)] string name);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void Uniform1iDelegate(int location, int v0);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void Uniform1fDelegate(int location, float v0);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void Uniform2fDelegate(int location, float v0, float v1);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void Uniform3fDelegate(int location, float v0, float v1, float v2);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void Uniform4fDelegate(int location, float v0, float v1, float v2, float v3);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void UniformMatrix4fvDelegate(int location, int count, [MarshalAs(UnmanagedType.I1)] bool transpose, float[] value);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void GenFramebuffersDelegate(int n, uint[] ids);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void BindFramebufferDelegate(uint target, uint framebuffer);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void DeleteFramebuffersDelegate(int n, uint[] ids);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void FramebufferTexture2DDelegate(uint target, uint attachment, uint textarget, uint texture, int level);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void GenRenderbuffersDelegate(int n, uint[] ids);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void BindRenderbufferDelegate(uint target, uint renderbuffer);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void DeleteRenderbuffersDelegate(int n, uint[] ids);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void RenderbufferStorageDelegate(uint target, uint internalformat, int width, int height);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void FramebufferRenderbufferDelegate(uint target, uint attachment, uint renderbuffertarget, uint renderbuffer);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate uint CheckFramebufferStatusDelegate(uint target);

        public ActiveTextureDelegate ActiveTexture;
        public CreateShaderDelegate CreateShader;
        public ShaderSourceDelegate ShaderSource;
        public CompileShaderDelegate CompileShader;
        public GetShaderivDelegate GetShaderiv;
        public GetShaderInfoLogDelegate GetShaderInfoLog;
        public CreateProgramDelegate CreateProgram;
        public AttachShaderDelegate AttachShader;
        public LinkProgramDelegate LinkProgram;
        public GetProgramivDelegate GetProgramiv;
        public GetProgramInfoLogDelegate GetProgramInfoLog;
        public UseProgramDelegate UseProgram;
        public DeleteShaderDelegate DeleteShader;
        public DeleteProgramDelegate DeleteProgram;
        public GetUniformLocationDelegate GetUniformLocation;
        public Uniform1iDelegate Uniform1i;
        public Uniform1fDelegate Uniform1f;
        public Uniform2fDelegate Uniform2f;
        public Uniform3fDelegate Uniform3f;
        public Uniform4fDelegate Uniform4f;
        public UniformMatrix4fvDelegate UniformMatrix4fv;

        public GenFramebuffersDelegate GenFramebuffers;
        public BindFramebufferDelegate BindFramebuffer;
        public DeleteFramebuffersDelegate DeleteFramebuffers;
        public FramebufferTexture2DDelegate FramebufferTexture2D;
        public GenRenderbuffersDelegate GenRenderbuffers;
        public BindRenderbufferDelegate BindRenderbuffer;
        public DeleteRenderbuffersDelegate DeleteRenderbuffers;
        public RenderbufferStorageDelegate RenderbufferStorage;
        public FramebufferRenderbufferDelegate FramebufferRenderbuffer;
        public CheckFramebufferStatusDelegate CheckFramebufferStatus;

        public bool HasShaders { get; private set; }
        public bool HasFbo { get; private set; }

        public bool Load()
        {
            ActiveTexture = LoadProc<ActiveTextureDelegate>("glActiveTexture", "glActiveTextureARB");
            CreateShader = LoadProc<CreateShaderDelegate>("glCreateShader");
            ShaderSource = LoadProc<ShaderSourceDelegate>("glShaderSource");
            CompileShader = LoadProc<CompileShaderDelegate>("glCompileShader");
            GetShaderiv = LoadProc<GetShaderivDelegate>("glGetShaderiv");
            GetShaderInfoLog = LoadProc<GetShaderInfoLogDelegate>("glGetShaderInfoLog");
            CreateProgram = LoadProc<CreateProgramDelegate>("glCreateProgram");
            AttachShader = LoadProc<AttachShaderDelegate>("glAttachShader");
            LinkProgram = LoadProc<LinkProgramDelegate>("glLinkProgram");
            GetProgramiv = LoadProc<GetProgramivDelegate>("glGetProgramiv");
            GetProgramInfoLog = LoadProc<GetProgramInfoLogDelegate>("glGetProgramInfoLog");
            UseProgram = LoadProc<UseProgramDelegate>("glUseProgram");
            DeleteShader = LoadProc<DeleteShaderDelegate>("glDeleteShader");
            DeleteProgram = LoadProc<DeleteProgramDelegate>("glDeleteProgram");
            GetUniformLocation = LoadProc<GetUniformLocationDelegate>("glGetUniformLocation");
            Uniform1i = LoadProc<Uniform1iDelegate>("glUniform1i");
            Uniform1f = LoadProc<Uniform1fDelegate>("glUniform1f");
            Uniform2f = LoadProc<Uniform2fDelegate>("glUniform2f");
            Uniform3f = LoadProc<Uniform3fDelegate>("glUniform3f");
            Uniform4f = LoadProc<Uniform4fDelegate>("glUniform4f");
            UniformMatrix4fv = LoadProc<UniformMatrix4fvDelegate>("glUniformMatrix4fv");

            HasShaders = ActiveTexture != null && CreateShader != null && ShaderSource != null &&
                         CompileShader != null && GetShaderiv != null && CreateProgram != null &&
                         AttachShader != null && LinkProgram != null && GetProgramiv != null &&
                         UseProgram != null && GetUniformLocation != null &&
                         Uniform1i != null && Uniform1f != null && Uniform2f != null &&
                         Uniform3f != null && UniformMatrix4fv != null;

            GenFramebuffers = LoadProc<GenFramebuffersDelegate>("glGenFramebuffers", "glGenFramebuffersEXT");
            BindFramebuffer = LoadProc<BindFramebufferDelegate>("glBindFramebuffer", "glBindFramebufferEXT");
            DeleteFramebuffers = LoadProc<DeleteFramebuffersDelegate>("glDeleteFramebuffers", "glDeleteFramebuffersEXT");
            FramebufferTexture2D = LoadProc<FramebufferTexture2DDelegate>("glFramebufferTexture2D", "glFramebufferTexture2DEXT");
            GenRenderbuffers = LoadProc<GenRenderbuffersDelegate>("glGenRenderbuffers", "glGenRenderbuffersEXT");
            BindRenderbuffer = LoadProc<BindRenderbufferDelegate>("glBindRenderbuffer", "glBindRenderbufferEXT");
            DeleteRenderbuffers = LoadProc<DeleteRenderbuffersDelegate>("glDeleteRenderbuffers", "glDeleteRenderbuffersEXT");
            RenderbufferStorage = LoadProc<RenderbufferStorageDelegate>("glRenderbufferStorage", "glRenderbufferStorageEXT");
            FramebufferRenderbuffer = LoadProc<FramebufferRenderbufferDelegate>("glFramebufferRenderbuffer", "glFramebufferRenderbufferEXT");
            CheckFramebufferStatus = LoadProc<CheckFramebufferStatusDelegate>("glCheckFramebufferStatus", "glCheckFramebufferStatusEXT");

            HasFbo = GenFramebuffers != null && BindFramebuffer != null && DeleteFramebuffers != null &&
                     FramebufferTexture2D != null && GenRenderbuffers != null && BindRenderbuffer != null &&
                     DeleteRenderbuffers != null && RenderbufferStorage != null &&
                     FramebufferRenderbuffer != null && CheckFramebufferStatus != null;

            return HasShaders;
        }

        private static T LoadProc<T>(string name, string fallback = null) where T : class
        {
            IntPtr p = GlNative.wglGetProcAddress(name);
            if (!IsValidProc(p) && fallback != null)
                p = GlNative.wglGetProcAddress(fallback);
            if (!IsValidProc(p)) return null;
            return Marshal.GetDelegateForFunctionPointer<T>(p);
        }

        private static bool IsValidProc(IntPtr p)
        {
            long v = p.ToInt64();
            return v != 0 && v != 1 && v != 2 && v != 3 && v != -1;
        }
    }

    /// <summary>
    /// OpenGL 열-우선(column-major) 4x4 행렬 및 투영/역투영 유틸리티 (glu32 비의존).
    /// </summary>
    internal struct GlMat4
    {
        public float[] M; // 길이 16, OpenGL column-major: M[col * 4 + row]

        public static GlMat4 Ortho(float left, float right, float bottom, float top, float zNear, float zFar)
        {
            var m = new float[16];
            m[0] = 2f / (right - left);
            m[5] = 2f / (top - bottom);
            m[10] = -2f / (zFar - zNear);
            m[12] = -(right + left) / (right - left);
            m[13] = -(top + bottom) / (top - bottom);
            m[14] = -(zFar + zNear) / (zFar - zNear);
            m[15] = 1f;
            return new GlMat4 { M = m };
        }

        public static GlMat4 Perspective(float fovYDeg, float aspect, float zNear, float zFar)
        {
            float f = 1f / (float)Math.Tan(fovYDeg * Math.PI / 360.0);
            var m = new float[16];
            m[0] = f / Math.Max(0.01f, aspect);
            m[5] = f;
            m[10] = (zFar + zNear) / (zNear - zFar);
            m[11] = -1f;
            m[14] = (2f * zFar * zNear) / (zNear - zFar);
            return new GlMat4 { M = m };
        }

        public static GlMat4 LookAt(float ex, float ey, float ez, float tx, float ty, float tz, float ux, float uy, float uz)
        {
            float fx = tx - ex, fy = ty - ey, fz = tz - ez;
            Normalize(ref fx, ref fy, ref fz);

            // s = f x u
            float sx = fy * uz - fz * uy;
            float sy = fz * ux - fx * uz;
            float sz = fx * uy - fy * ux;
            Normalize(ref sx, ref sy, ref sz);

            // u' = s x f
            float upx = sy * fz - sz * fy;
            float upy = sz * fx - sx * fz;
            float upz = sx * fy - sy * fx;

            var m = new float[16];
            m[0] = sx;  m[4] = sy;  m[8] = sz;   m[12] = -(sx * ex + sy * ey + sz * ez);
            m[1] = upx; m[5] = upy; m[9] = upz;  m[13] = -(upx * ex + upy * ey + upz * ez);
            m[2] = -fx; m[6] = -fy; m[10] = -fz; m[14] = (fx * ex + fy * ey + fz * ez);
            m[3] = 0f;  m[7] = 0f;  m[11] = 0f;  m[15] = 1f;
            return new GlMat4 { M = m };
        }

        public static GlMat4 Multiply(GlMat4 a, GlMat4 b)
        {
            var r = new float[16];
            for (int c = 0; c < 4; c++)
            {
                for (int row = 0; row < 4; row++)
                {
                    r[c * 4 + row] =
                        a.M[0 * 4 + row] * b.M[c * 4 + 0] +
                        a.M[1 * 4 + row] * b.M[c * 4 + 1] +
                        a.M[2 * 4 + row] * b.M[c * 4 + 2] +
                        a.M[3 * 4 + row] * b.M[c * 4 + 3];
                }
            }
            return new GlMat4 { M = r };
        }

        public bool TryInvert(out GlMat4 inv)
        {
            float[] m = M;
            float[] o = new float[16];

            o[0] = m[5] * m[10] * m[15] - m[5] * m[11] * m[14] - m[9] * m[6] * m[15] + m[9] * m[7] * m[14] + m[13] * m[6] * m[11] - m[13] * m[7] * m[10];
            o[4] = -m[4] * m[10] * m[15] + m[4] * m[11] * m[14] + m[8] * m[6] * m[15] - m[8] * m[7] * m[14] - m[12] * m[6] * m[11] + m[12] * m[7] * m[10];
            o[8] = m[4] * m[9] * m[15] - m[4] * m[11] * m[13] - m[8] * m[5] * m[15] + m[8] * m[7] * m[13] + m[12] * m[5] * m[11] - m[12] * m[7] * m[9];
            o[12] = -m[4] * m[9] * m[14] + m[4] * m[10] * m[13] + m[8] * m[5] * m[14] - m[8] * m[6] * m[13] - m[12] * m[5] * m[10] + m[12] * m[6] * m[9];

            o[1] = -m[1] * m[10] * m[15] + m[1] * m[11] * m[14] + m[9] * m[2] * m[15] - m[9] * m[3] * m[14] - m[13] * m[2] * m[11] + m[13] * m[3] * m[10];
            o[5] = m[0] * m[10] * m[15] - m[0] * m[11] * m[14] - m[8] * m[2] * m[15] + m[8] * m[3] * m[14] + m[12] * m[2] * m[11] - m[12] * m[3] * m[10];
            o[9] = -m[0] * m[9] * m[15] + m[0] * m[11] * m[13] + m[8] * m[1] * m[15] - m[8] * m[3] * m[13] - m[12] * m[1] * m[11] + m[12] * m[3] * m[9];
            o[13] = m[0] * m[9] * m[14] - m[0] * m[10] * m[13] - m[8] * m[1] * m[14] + m[8] * m[2] * m[13] + m[12] * m[1] * m[10] - m[12] * m[2] * m[9];

            o[2] = m[1] * m[6] * m[15] - m[1] * m[7] * m[14] - m[5] * m[2] * m[15] + m[5] * m[3] * m[14] + m[13] * m[2] * m[7] - m[13] * m[3] * m[6];
            o[6] = -m[0] * m[6] * m[15] + m[0] * m[7] * m[14] + m[4] * m[2] * m[15] - m[4] * m[3] * m[14] - m[12] * m[2] * m[7] + m[12] * m[3] * m[6];
            o[10] = m[0] * m[5] * m[15] - m[0] * m[7] * m[13] - m[4] * m[1] * m[15] + m[4] * m[3] * m[13] + m[12] * m[1] * m[7] - m[12] * m[3] * m[5];
            o[14] = -m[0] * m[5] * m[14] + m[0] * m[6] * m[13] + m[4] * m[1] * m[14] - m[4] * m[2] * m[13] - m[12] * m[1] * m[6] + m[12] * m[2] * m[5];

            o[3] = -m[1] * m[6] * m[11] + m[1] * m[7] * m[10] + m[5] * m[2] * m[11] - m[5] * m[3] * m[10] - m[9] * m[2] * m[7] + m[9] * m[3] * m[6];
            o[7] = m[0] * m[6] * m[11] - m[0] * m[7] * m[10] - m[4] * m[2] * m[11] + m[4] * m[3] * m[10] + m[8] * m[2] * m[7] - m[8] * m[3] * m[6];
            o[11] = -m[0] * m[5] * m[11] + m[0] * m[7] * m[9] + m[4] * m[1] * m[11] - m[4] * m[3] * m[9] - m[8] * m[1] * m[7] + m[8] * m[3] * m[5];
            o[15] = m[0] * m[5] * m[10] - m[0] * m[6] * m[9] - m[4] * m[1] * m[10] + m[4] * m[2] * m[9] + m[8] * m[1] * m[6] - m[8] * m[2] * m[5];

            float det = m[0] * o[0] + m[1] * o[4] + m[2] * o[8] + m[3] * o[12];
            if (Math.Abs(det) < 1e-8f) { inv = default; return false; }

            float invDet = 1f / det;
            for (int i = 0; i < 16; i++) o[i] *= invDet;
            inv = new GlMat4 { M = o };
            return true;
        }

        public void Transform4(float x, float y, float z, float w, out float ox, out float oy, out float oz, out float ow)
        {
            ox = M[0] * x + M[4] * y + M[8] * z + M[12] * w;
            oy = M[1] * x + M[5] * y + M[9] * z + M[13] * w;
            oz = M[2] * x + M[6] * y + M[10] * z + M[14] * w;
            ow = M[3] * x + M[7] * y + M[11] * z + M[15] * w;
        }

        private static void Normalize(ref float x, ref float y, ref float z)
        {
            float len = (float)Math.Sqrt(x * x + y * y + z * z);
            if (len > 1e-6f) { x /= len; y /= len; z /= len; }
        }
    }
}
