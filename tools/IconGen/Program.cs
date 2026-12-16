// Generates the AVDSaPM application/tray icon: an Azure-style blue "peak" shard behind a
// Task-Manager-style monitor window with a green performance graph.
// Usage: IconGen <out.ico> [previewDir]
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;

internal static class Program
{
    private static int Main(string[] args)
    {
        string ico = args.Length > 0 ? args[0] : "AVDSaPM.ico";
        string preview = args.Length > 1 ? args[1] : null;
        int[] sizes = { 16, 20, 24, 32, 40, 48, 64, 128, 256 };
        var frames = new List<Bitmap>();
        foreach (int s in sizes) frames.Add(Render(s));
        WriteIco(ico, frames);
        if (preview != null)
        {
            Directory.CreateDirectory(preview);
            using (var sheet = new Bitmap(16 + 20 + 24 + 32 + 48 + 64 + 128 + 256 + 9 * 16, 256 + 32))
            using (var g = Graphics.FromImage(sheet))
            {
                g.Clear(Color.FromArgb(243, 243, 243));
                int x = 16;
                foreach (var f in frames)
                {
                    if (f.Width == 40) continue;
                    g.DrawImageUnscaled(f, x, 16 + (256 - f.Height));
                    x += f.Width + 16;
                }
                sheet.Save(Path.Combine(preview, "icon-preview.png"), ImageFormat.Png);
            }
            frames[frames.Count - 1].Save(Path.Combine(preview, "icon-256.png"), ImageFormat.Png);
        }
        Console.WriteLine("wrote " + ico);
        return 0;
    }

    private static Bitmap Render(int size)
    {
        var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.Clear(Color.Transparent);
            float S = size / 256f;
            bool tiny = size <= 24;

            // --- Azure-style peak (two slanted shards), occupying the upper-left ---
            var left = new PointF[] { P(18, 196, S), P(92, 14, S), P(150, 14, S), P(70, 196, S) };
            var right = new PointF[] { P(112, 14, S), P(150, 14, S), P(236, 196, S), P(160, 196, S), P(132, 120, S) };
            using (var lb = new LinearGradientBrush(P(18, 196, S), P(150, 14, S), Color.FromArgb(0, 69, 160), Color.FromArgb(0, 120, 212)))
                g.FillPolygon(lb, left);
            using (var rb = new LinearGradientBrush(P(112, 14, S), P(236, 196, S), Color.FromArgb(80, 200, 255), Color.FromArgb(0, 120, 212)))
                g.FillPolygon(rb, right);

            // --- Task-manager-like monitor window, lower-right, overlapping the peak ---
            RectangleF win = tiny ? R(56, 72, 196, 180, S) : R(78, 92, 170, 150, S);
            float rad = Math.Max(2f, 22 * S);
            using (var shadow = RoundRect(Offset(win, 4 * S, 6 * S), rad))
            using (var sb = new SolidBrush(Color.FromArgb(70, 0, 0, 0)))
                g.FillPath(sb, shadow);
            using (var body = RoundRect(win, rad))
            {
                using (var bb = new LinearGradientBrush(win, Color.FromArgb(44, 48, 56), Color.FromArgb(22, 24, 28), 90f))
                    g.FillPath(bb, body);
                // title bar
                var title = new RectangleF(win.X, win.Y, win.Width, Math.Max(2f, 26 * S));
                var oldClip = g.Clip;
                g.SetClip(body);
                using (var tb = new SolidBrush(Color.FromArgb(0, 120, 212))) g.FillRectangle(tb, title);
                if (!tiny)
                {
                    using (var dot = new SolidBrush(Color.FromArgb(230, 255, 255, 255)))
                    {
                        float d = 9 * S, y = win.Y + (26 * S - d) / 2;
                        for (int i = 0; i < 3; i++) g.FillEllipse(dot, win.Right - (16 + i * 15) * S - d, y, d, d);
                    }
                }
                // grid
                var plot = new RectangleF(win.X + 12 * S, win.Y + 36 * S, win.Width - 24 * S, win.Height - 48 * S);
                if (!tiny)
                {
                    using (var gp = new Pen(Color.FromArgb(60, 140, 160, 180), Math.Max(1f, 2 * S)))
                    {
                        for (int i = 1; i < 4; i++) g.DrawLine(gp, plot.X, plot.Y + plot.Height * i / 4, plot.Right, plot.Y + plot.Height * i / 4);
                        for (int i = 1; i < 5; i++) g.DrawLine(gp, plot.X + plot.Width * i / 5, plot.Y, plot.X + plot.Width * i / 5, plot.Bottom);
                    }
                }
                // graph line (pulse)
                float[] ys = tiny ? new[] { 0.75f, 0.55f, 0.7f, 0.15f, 0.85f, 0.45f, 0.5f }
                                  : new[] { 0.78f, 0.7f, 0.74f, 0.55f, 0.62f, 0.12f, 0.9f, 0.5f, 0.58f, 0.4f, 0.46f };
                var pts = new PointF[ys.Length];
                for (int i = 0; i < ys.Length; i++)
                    pts[i] = new PointF(plot.X + plot.Width * i / (ys.Length - 1), plot.Y + plot.Height * ys[i]);
                using (var fill = new GraphicsPath())
                {
                    fill.AddLines(pts);
                    fill.AddLine(pts[pts.Length - 1], new PointF(plot.Right, plot.Bottom));
                    fill.AddLine(new PointF(plot.Right, plot.Bottom), new PointF(plot.X, plot.Bottom));
                    fill.CloseFigure();
                    using (var fb = new LinearGradientBrush(new RectangleF(plot.X, plot.Y - 1, plot.Width, plot.Height + 2), Color.FromArgb(150, 22, 198, 12), Color.FromArgb(10, 22, 198, 12), 90f))
                        g.FillPath(fb, fill);
                }
                using (var lp = new Pen(Color.FromArgb(60, 230, 80), Math.Max(1.4f, 9 * S)) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round })
                    g.DrawLines(lp, pts);
                g.Clip = oldClip;
                using (var border = new Pen(Color.FromArgb(200, 200, 210, 220), Math.Max(1f, 4 * S)))
                    g.DrawPath(border, body);
            }
        }
        return bmp;
    }

    private static PointF P(float x, float y, float s) => new PointF(x * s, y * s);
    private static RectangleF R(float x, float y, float w, float h, float s) => new RectangleF(x * s, y * s, w * s, h * s);
    private static RectangleF Offset(RectangleF r, float dx, float dy) => new RectangleF(r.X + dx, r.Y + dy, r.Width, r.Height);

    private static GraphicsPath RoundRect(RectangleF r, float rad)
    {
        float d = rad * 2;
        var p = new GraphicsPath();
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    // ICO writer: 32bpp DIB frames for <=128 px (best compatibility with System.Drawing.Icon),
    // PNG frame for 256 px.
    private static void WriteIco(string path, List<Bitmap> frames)
    {
        var blobs = new List<byte[]>();
        foreach (var f in frames) blobs.Add(f.Width >= 256 ? Png(f) : Dib(f));
        using (var fs = File.Create(path))
        using (var w = new BinaryWriter(fs))
        {
            w.Write((short)0); w.Write((short)1); w.Write((short)frames.Count);
            int offset = 6 + 16 * frames.Count;
            for (int i = 0; i < frames.Count; i++)
            {
                int s = frames[i].Width;
                w.Write((byte)(s >= 256 ? 0 : s)); w.Write((byte)(s >= 256 ? 0 : s));
                w.Write((byte)0); w.Write((byte)0);
                w.Write((short)1); w.Write((short)32);
                w.Write(blobs[i].Length); w.Write(offset);
                offset += blobs[i].Length;
            }
            foreach (var b in blobs) w.Write(b);
        }
    }

    private static byte[] Png(Bitmap b)
    {
        using (var ms = new MemoryStream()) { b.Save(ms, ImageFormat.Png); return ms.ToArray(); }
    }

    private static byte[] Dib(Bitmap b)
    {
        int s = b.Width;
        int maskStride = ((s + 31) / 32) * 4;
        using (var ms = new MemoryStream())
        using (var w = new BinaryWriter(ms))
        {
            w.Write(40); w.Write(s); w.Write(s * 2); w.Write((short)1); w.Write((short)32);
            w.Write(0); w.Write(s * s * 4 + maskStride * s); w.Write(0); w.Write(0); w.Write(0); w.Write(0);
            for (int y = s - 1; y >= 0; y--)
                for (int x = 0; x < s; x++)
                {
                    var c = b.GetPixel(x, y);
                    w.Write(c.B); w.Write(c.G); w.Write(c.R); w.Write(c.A);
                }
            for (int y = s - 1; y >= 0; y--)
            {
                var row = new byte[maskStride];
                for (int x = 0; x < s; x++)
                    if (b.GetPixel(x, y).A == 0) row[x / 8] |= (byte)(0x80 >> (x % 8));
                w.Write(row);
            }
            return ms.ToArray();
        }
    }
}
