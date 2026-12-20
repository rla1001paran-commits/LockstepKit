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

        [DllImport("opengl32.dll")] public static extern void glViewport(int x, int y, int width, int height);
        [DllImport("opengl32.dll")] public static extern void glReadBuffer(uint mode);
        [DllImport("opengl32.dll")] public static extern void glPixelStorei(uint pname, int param);
        [DllImport("opengl32.dll")] public static extern void glReadPixels(int x, int y, int width, int height, uint format, uint type, byte[] pixels);
        [DllImport("opengl32.dll")] public static extern void glFinish();
        [DllImport("opengl32.dll")] public static extern void glClearColor(float r, float g, float b, float a);
        [DllImport("opengl32.dll")] public static extern void glClear(uint mask);
        [DllImport("opengl32.dll")] public static extern void glEnable(uint cap);
        [DllImport("opengl32.dll")] public static extern void glDisable(uint cap);
        [DllImport("opengl32.dll")] public static extern void glDepthFunc(uint func);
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
        [DllImport("opengl32.dll")] public static extern void glTexEnvi(uint target, uint pname, int param);
        [DllImport("opengl32.dll")] public static extern void glTexImage2D(uint target, int level, int internalformat, int width, int height, int border, uint format, uint type, IntPtr pixels);
        [DllImport("opengl32.dll")] public static extern void glTexCoord2f(float s, float t);
        [DllImport("opengl32.dll")] public static extern void glScissor(int x, int y, int width, int height);
    }

    /// <summary>
    /// OpenGL 열-우선(column-major) 4x4 행렬 및 투영/역투영 유틸리티 (glu32 비의존).
    /// </summary>
    internal struct GlMat4
    {
        public float[] M; // 길이 16, OpenGL column-major: M[col * 4 + row]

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
