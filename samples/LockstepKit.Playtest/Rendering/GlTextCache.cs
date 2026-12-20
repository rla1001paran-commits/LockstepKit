using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;

namespace LockstepKit.Playtest.Rendering
{
    /// <summary>
    /// 외부 패키지 없이 GDI+ → OpenGL 2D 텍스처 캐시로 선명한 한글/영문/모노스페이스 HUD 텍스트를 렌더링합니다.
    /// 동일 문자열은 GL 텍스처로 영구 캐시되며, 60fps 프레임 루프에서 최소 비용으로 출력합니다.
    /// </summary>
    internal sealed class GlTextCache : IDisposable
    {
        private readonly struct TextKey : IEquatable<TextKey>
        {
            public readonly string Text;
            public readonly int SizePx;
            public readonly bool Bold;
            public readonly bool Mono;

            public TextKey(string text, int sizePx, bool bold, bool mono)
            {
                Text = text;
                SizePx = sizePx;
                Bold = bold;
                Mono = mono;
            }

            public bool Equals(TextKey other)
                => SizePx == other.SizePx && Bold == other.Bold && Mono == other.Mono && string.Equals(Text, other.Text, StringComparison.Ordinal);

            public override bool Equals(object obj) => obj is TextKey other && Equals(other);

            public override int GetHashCode()
            {
                unchecked
                {
                    int h = Text != null ? Text.GetHashCode() : 0;
                    h = (h * 397) ^ SizePx;
                    h = (h * 397) ^ (Bold ? 1 : 0);
                    h = (h * 397) ^ (Mono ? 2 : 0);
                    return h;
                }
            }
        }

        private sealed class CachedGlyphRun
        {
            public uint TexId;
            public int Width;
            public int Height;
            public long LastUsedFrame;
        }

        private readonly Dictionary<TextKey, CachedGlyphRun> _cache = new Dictionary<TextKey, CachedGlyphRun>(256);
        private readonly Dictionary<int, Font> _fonts = new Dictionary<int, Font>(16);
        private readonly Bitmap _measureBmp = new Bitmap(4, 4, PixelFormat.Format32bppArgb);
        private readonly Graphics _measureGfx;
        private readonly StringFormat _fmt;
        private readonly uint[] _texBuf = new uint[1];
        private long _frameCounter;
        private const int MaxEntries = 480;

        public GlTextCache()
        {
            _measureGfx = Graphics.FromImage(_measureBmp);
            _measureGfx.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            _fmt = new StringFormat(StringFormat.GenericTypographic)
            {
                FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces
            };
        }

        public void BeginFrame()
        {
            _frameCounter++;
            if (_cache.Count > MaxEntries)
                EvictOldEntries();
        }

        public SizeF Measure(string text, int sizePx, bool bold = false, bool mono = false)
        {
            if (string.IsNullOrEmpty(text)) return SizeF.Empty;
            var run = GetOrCreate(text, sizePx, bold, mono);
            return run != null ? new SizeF(run.Width, run.Height) : SizeF.Empty;
        }

        public void Draw(string text, float x, float y, int sizePx, float r, float g, float b, float a = 1f, bool bold = false, bool mono = false)
        {
            if (string.IsNullOrEmpty(text)) return;
            var run = GetOrCreate(text, sizePx, bold, mono);
            if (run == null || run.TexId == 0) return;

            float rx = (float)Math.Round(x);
            float ry = (float)Math.Round(y);

            GlNative.glEnable(GlNative.GL_TEXTURE_2D);
            GlNative.glTexEnvi(GlNative.GL_TEXTURE_ENV, GlNative.GL_TEXTURE_ENV_MODE, GlNative.GL_MODULATE);
            GlNative.glBindTexture(GlNative.GL_TEXTURE_2D, run.TexId);
            GlNative.glColor4f(r, g, b, a);

            GlNative.glBegin(GlNative.GL_QUADS);
            GlNative.glTexCoord2f(0f, 0f); GlNative.glVertex2f(rx, ry);
            GlNative.glTexCoord2f(1f, 0f); GlNative.glVertex2f(rx + run.Width, ry);
            GlNative.glTexCoord2f(1f, 1f); GlNative.glVertex2f(rx + run.Width, ry + run.Height);
            GlNative.glTexCoord2f(0f, 1f); GlNative.glVertex2f(rx, ry + run.Height);
            GlNative.glEnd();

            GlNative.glBindTexture(GlNative.GL_TEXTURE_2D, 0);
            GlNative.glDisable(GlNative.GL_TEXTURE_2D);
        }

        public void DrawCentered(string text, float cx, float cy, int sizePx, float r, float g, float b, float a = 1f, bool bold = false, bool mono = false)
        {
            if (string.IsNullOrEmpty(text)) return;
            var run = GetOrCreate(text, sizePx, bold, mono);
            if (run == null || run.TexId == 0) return;
            Draw(text, cx - run.Width * 0.5f, cy - run.Height * 0.5f, sizePx, r, g, b, a, bold, mono);
        }

        public void DrawRight(string text, float rightX, float y, int sizePx, float r, float g, float b, float a = 1f, bool bold = false, bool mono = false)
        {
            if (string.IsNullOrEmpty(text)) return;
            var run = GetOrCreate(text, sizePx, bold, mono);
            if (run == null || run.TexId == 0) return;
            Draw(text, rightX - run.Width, y, sizePx, r, g, b, a, bold, mono);
        }

        private CachedGlyphRun GetOrCreate(string text, int sizePx, bool bold, bool mono)
        {
            if (sizePx < 9) sizePx = 9;
            var key = new TextKey(text, sizePx, bold, mono);
            if (_cache.TryGetValue(key, out var existing))
            {
                existing.LastUsedFrame = _frameCounter;
                return existing;
            }

            var font = GetFont(sizePx, bold, mono);
            SizeF sz = _measureGfx.MeasureString(text, font, 2000, _fmt);
            int w = Math.Max(2, (int)Math.Ceiling(sz.Width) + 4);
            int h = Math.Max(2, (int)Math.Ceiling(sz.Height) + 2);
            if (w > 1024) w = 1024;
            if (h > 128) h = 128;

            using (var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb))
            {
                using (var g = Graphics.FromImage(bmp))
                {
                    g.Clear(Color.Transparent);
                    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                    g.DrawString(text, font, Brushes.White, 1f, 0.5f, _fmt);
                }

                var bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                try
                {
                    GlNative.glGenTextures(1, _texBuf);
                    uint texId = _texBuf[0];
                    GlNative.glBindTexture(GlNative.GL_TEXTURE_2D, texId);
                    GlNative.glPixelStorei(GlNative.GL_UNPACK_ALIGNMENT, 1);
                    GlNative.glTexParameteri(GlNative.GL_TEXTURE_2D, GlNative.GL_TEXTURE_MIN_FILTER, GlNative.GL_LINEAR);
                    GlNative.glTexParameteri(GlNative.GL_TEXTURE_2D, GlNative.GL_TEXTURE_MAG_FILTER, GlNative.GL_LINEAR);
                    GlNative.glTexParameteri(GlNative.GL_TEXTURE_2D, GlNative.GL_TEXTURE_WRAP_S, GlNative.GL_CLAMP);
                    GlNative.glTexParameteri(GlNative.GL_TEXTURE_2D, GlNative.GL_TEXTURE_WRAP_T, GlNative.GL_CLAMP);
                    GlNative.glTexImage2D(GlNative.GL_TEXTURE_2D, 0, (int)GlNative.GL_RGBA, w, h, 0, GlNative.GL_BGRA_EXT, GlNative.GL_UNSIGNED_BYTE, bd.Scan0);
                    GlNative.glBindTexture(GlNative.GL_TEXTURE_2D, 0);

                    var run = new CachedGlyphRun
                    {
                        TexId = texId,
                        Width = w,
                        Height = h,
                        LastUsedFrame = _frameCounter
                    };
                    _cache[key] = run;
                    return run;
                }
                finally
                {
                    bmp.UnlockBits(bd);
                }
            }
        }

        private Font GetFont(int sizePx, bool bold, bool mono)
        {
            int fk = (sizePx << 2) | (bold ? 1 : 0) | (mono ? 2 : 0);
            if (_fonts.TryGetValue(fk, out var f)) return f;
            string family = mono ? "Consolas" : "Malgun Gothic";
            var style = bold ? FontStyle.Bold : FontStyle.Regular;
            f = new Font(family, sizePx, style, GraphicsUnit.Pixel);
            _fonts[fk] = f;
            return f;
        }

        private void EvictOldEntries()
        {
            long cutoff = _frameCounter - 120;
            var toRemove = new List<TextKey>(64);
            foreach (var kv in _cache)
            {
                if (kv.Value.LastUsedFrame < cutoff)
                    toRemove.Add(kv.Key);
            }
            for (int i = 0; i < toRemove.Count; i++)
            {
                var k = toRemove[i];
                if (_cache.TryGetValue(k, out var run))
                {
                    if (run.TexId != 0)
                    {
                        _texBuf[0] = run.TexId;
                        GlNative.glDeleteTextures(1, _texBuf);
                    }
                    _cache.Remove(k);
                }
            }
        }

        public void ReleaseGlResources()
        {
            foreach (var kv in _cache)
            {
                if (kv.Value.TexId != 0)
                {
                    _texBuf[0] = kv.Value.TexId;
                    GlNative.glDeleteTextures(1, _texBuf);
                }
            }
            _cache.Clear();
        }

        public void Dispose()
        {
            ReleaseGlResources();
            foreach (var f in _fonts.Values) f.Dispose();
            _fonts.Clear();
            _fmt.Dispose();
            _measureGfx.Dispose();
            _measureBmp.Dispose();
        }
    }
}
