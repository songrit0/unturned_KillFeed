using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;

namespace KillFeed
{
    /// <summary>
    /// Draws kill positions onto the map chart image.
    /// Pure System.Drawing - no Unity/Rocket types - so it runs on background threads
    /// and is reused by the standalone render test harness.
    /// Note: on a Linux/Mono host System.Drawing needs libgdiplus installed.
    /// </summary>
    public sealed class MapRender
    {
        private readonly Bitmap _base;      // downscaled base map, copied per render
        private readonly object _lock = new object();

        // World edges. The 4 configured corners are averaged into a rectangle;
        // ponytail: corner skew on this chart is <0.5% (a few px) - not worth a bilinear solve.
        private readonly float _left, _right, _bottom, _top;

        public float MetersPerPixel { get; private set; }

        /// <param name="source">local image path or http(s) URL; webp is converted via ImageSharp</param>
        /// <param name="cacheFile">where a downloaded+converted chart is cached (null = no cache)</param>
        /// <param name="corners">bl, br, tl, tr - each "x,z" in world coords</param>
        public MapRender(string source, string cacheFile, string[] corners, int maxWidth)
        {
            float[] bl = ParseXZ(corners[0]), br = ParseXZ(corners[1]),
                    tl = ParseXZ(corners[2]), tr = ParseXZ(corners[3]);
            _left = (bl[0] + tl[0]) / 2f;
            _right = (br[0] + tr[0]) / 2f;
            _bottom = (bl[1] + br[1]) / 2f;
            _top = (tl[1] + tr[1]) / 2f;

            byte[] bytes = LoadSourceBytes(source, cacheFile);
            using (var ms = new MemoryStream(bytes))
            using (var raw = new Bitmap(ms))
            {
                if (raw.Width > maxWidth)
                    _base = new Bitmap(raw, maxWidth, (int)((long)raw.Height * maxWidth / raw.Width));
                else
                    _base = new Bitmap(raw);
            }
            MetersPerPixel = (_right - _left) / _base.Width;
        }

        /// <summary>Reads the chart from disk or URL; webp becomes PNG. URL failures fall back to the cache.</summary>
        private static byte[] LoadSourceBytes(string source, string cacheFile)
        {
            byte[] bytes;
            bool isUrl = source.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                      || source.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
            if (isUrl)
            {
                try
                {
                    System.Net.ServicePointManager.SecurityProtocol |= System.Net.SecurityProtocolType.Tls12;
                    using (var wc = new System.Net.WebClient())
                        bytes = wc.DownloadData(source);
                }
                catch
                {
                    if (cacheFile == null || !File.Exists(cacheFile)) throw;
                    return File.ReadAllBytes(cacheFile); // offline: last good copy
                }
            }
            else
            {
                bytes = File.ReadAllBytes(source);
            }

            if (IsWebp(bytes)) bytes = WebpToPng(bytes);

            if (isUrl && cacheFile != null)
            {
                try { File.WriteAllBytes(cacheFile, bytes); } catch { /* cache is best-effort */ }
            }
            return bytes;
        }

        private static bool IsWebp(byte[] b)
        {
            return b.Length > 12 && b[0] == 'R' && b[1] == 'I' && b[2] == 'F' && b[3] == 'F'
                && b[8] == 'W' && b[9] == 'E' && b[10] == 'B' && b[11] == 'P';
        }

        /// <summary>GDI+ has no webp codec; ImageSharp (managed-only) converts to PNG. Isolated here so
        /// a missing SixLabors.ImageSharp.dll only breaks webp sources, not the whole plugin.</summary>
        private static byte[] WebpToPng(byte[] webp)
        {
            using (var img = SixLabors.ImageSharp.Image.Load(webp))
            using (var ms = new MemoryStream())
            {
                img.Save(ms, new SixLabors.ImageSharp.Formats.Png.PngEncoder());
                return ms.ToArray();
            }
        }

        private static float[] ParseXZ(string s)
        {
            string[] p = s.Split(',');
            return new[]
            {
                float.Parse(p[0].Trim(), CultureInfo.InvariantCulture),
                float.Parse(p[1].Trim(), CultureInfo.InvariantCulture)
            };
        }

        private PointF ToPixel(float x, float z)
        {
            float u = (x - _left) / (_right - _left);
            float v = (_top - z) / (_top - _bottom);
            return new PointF(u * (_base.Width - 1), v * (_base.Height - 1));
        }

        /// <summary>Level 2: translucent red circle covering the fight zone - no exact points revealed.
        /// Cropped (zoomed) around the circle with a 30% margin.</summary>
        public byte[] RenderZone(float centerX, float centerZ, float radiusMeters)
        {
            PointF c = ToPixel(centerX, centerZ);
            float r = radiusMeters / MetersPerPixel;
            using (Bitmap bmp = CopyBase())
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    using (var fill = new SolidBrush(Color.FromArgb(55, 255, 0, 0)))
                        g.FillEllipse(fill, c.X - r, c.Y - r, r * 2, r * 2);
                    using (var pen = new Pen(Color.Red, 5f))
                        g.DrawEllipse(pen, c.X - r, c.Y - r, r * 2, r * 2);
                }
                return CropAround(bmp, c.X, c.Y, r * 2f * 1.3f);
            }
        }

        /// <summary>Level 3: killer green dot, victim red dot, red line between - cropped around the action.</summary>
        public byte[] RenderKill(float killerX, float killerZ, float victimX, float victimZ)
        {
            PointF k = ToPixel(killerX, killerZ);
            PointF v = ToPixel(victimX, victimZ);
            using (Bitmap bmp = CopyBase())
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    using (var line = new Pen(Color.Red, 3f)) g.DrawLine(line, k, v);
                    DrawDot(g, k, Color.LimeGreen);
                    DrawDot(g, v, Color.Red);
                }

                // Crop a window around the fight so the dots are readable; min window 600 m.
                float winPx = Math.Max(600f / MetersPerPixel,
                    Math.Max(Math.Abs(k.X - v.X), Math.Abs(k.Y - v.Y)) * 1.4f);
                return CropAround(bmp, (k.X + v.X) / 2f, (k.Y + v.Y) / 2f, winPx);
            }
        }

        /// <summary>Crops a square window (px) centered on (cx, cy), clamped to the map bounds.</summary>
        private byte[] CropAround(Bitmap bmp, float cx, float cy, float winPx)
        {
            int x0 = Clamp((int)(cx - winPx / 2), 0, Math.Max(0, bmp.Width - (int)winPx));
            int y0 = Clamp((int)(cy - winPx / 2), 0, Math.Max(0, bmp.Height - (int)winPx));
            int w = Math.Min((int)winPx, bmp.Width - x0);
            int h = Math.Min((int)winPx, bmp.Height - y0);
            using (Bitmap crop = bmp.Clone(new Rectangle(x0, y0, w, h), bmp.PixelFormat))
                return ToJpeg(crop);
        }

        private static void DrawDot(Graphics g, PointF p, Color color)
        {
            const float r = 9f;
            using (var white = new SolidBrush(Color.White))
                g.FillEllipse(white, p.X - r - 2.5f, p.Y - r - 2.5f, (r + 2.5f) * 2, (r + 2.5f) * 2);
            using (var b = new SolidBrush(color))
                g.FillEllipse(b, p.X - r, p.Y - r, r * 2, r * 2);
        }

        private Bitmap CopyBase()
        {
            lock (_lock) return new Bitmap(_base);
        }

        private static byte[] ToJpeg(Bitmap bmp)
        {
            using (var ms = new MemoryStream())
            {
                bmp.Save(ms, ImageFormat.Jpeg);
                return ms.ToArray();
            }
        }

        private static int Clamp(int v, int min, int max)
        {
            return v < min ? min : (v > max ? max : v);
        }
    }
}
