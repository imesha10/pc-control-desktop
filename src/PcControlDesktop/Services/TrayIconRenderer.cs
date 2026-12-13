using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;

namespace PcControlDesktop.Services;

public enum TrayVisualState
{
    Checking,
    Online,
    OnlineBridge,
    Busy,
    Offline
}

/// <summary>
/// Dynamically renders crisp multi-resolution (16/20/24/32px) Windows 11 system tray icons
/// showing both live PC power state and an optional glowing SSH Bridge indicator pip.
/// </summary>
public static class TrayIconRenderer
{
    public static Icon CreateStatusIcon(TrayVisualState state)
    {
        Size targetSize = System.Windows.Forms.SystemInformation.SmallIconSize;
        int[] sizes = [32, 24, 20, 16];
        var frames = new List<(int Size, byte[] Png)>(sizes.Length);

        foreach (int size in sizes)
        {
            using var bmp = RenderBitmap(state, size);
            using var ms = new MemoryStream();
            bmp.Save(ms, ImageFormat.Png);
            frames.Add((size, ms.ToArray()));
        }

        return PackPngFramesAsIcon(frames, targetSize);
    }

    public static Bitmap RenderBitmap(TrayVisualState state, int size)
    {
        var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.Clear(Color.Transparent);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.CompositingQuality = CompositingQuality.HighQuality;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;

        float s = size / 32f;

        var (bezelColor, glowColor, glyphColor, accentColor) = state switch
        {
            TrayVisualState.Online or TrayVisualState.OnlineBridge => (
                Color.FromArgb(0x00, 0xF5, 0x7A),
                Color.FromArgb(0x55, 0x00, 0xFF, 0x88),
                Color.FromArgb(0x7C, 0xFF, 0xC4),
                Color.FromArgb(0x00, 0xE5, 0xFF)),

            TrayVisualState.Offline => (
                Color.FromArgb(0xFF, 0x3B, 0x6B),
                Color.FromArgb(0x50, 0xFF, 0x2E, 0x63),
                Color.FromArgb(0xFF, 0xDE, 0x4D),
                Color.FromArgb(0xFF, 0x75, 0x97)),

            TrayVisualState.Busy => (
                Color.FromArgb(0xFF, 0xBE, 0x0B),
                Color.FromArgb(0x55, 0xFF, 0xC3, 0x00),
                Color.FromArgb(0xFF, 0xF0, 0x7A),
                Color.FromArgb(0xFF, 0x8C, 0x00)),

            _ => (
                Color.FromArgb(0x38, 0xBD, 0xF8),
                Color.FromArgb(0x4A, 0x38, 0xBD, 0xF8),
                Color.FromArgb(0x9E, 0xE6, 0xFF),
                Color.FromArgb(0x0E, 0xA5, 0xE9))
        };

        // Dark outer halo ensures crisp contrast on both Light & Dark Windows 11 taskbars
        var haloRect = new RectangleF(0.6f * s, 1.1f * s, 30.8f * s, 23.8f * s);
        using (var haloPath = CreateRoundedRect(haloRect, 5.6f * s))
        using (var haloBrush = new SolidBrush(Color.FromArgb(0xD8, 0x0B, 0x10, 0x1E)))
            g.FillPath(haloBrush, haloPath);

        var outerRect = new RectangleF(1.5f * s, 2.0f * s, 29.0f * s, 22.0f * s);
        using (var outerPath = CreateRoundedRect(outerRect, 5.0f * s))
        using (var bezelBrush = new LinearGradientBrush(
            new PointF(outerRect.Left, outerRect.Top),
            new PointF(outerRect.Right, outerRect.Bottom),
            bezelColor,
            Mix(bezelColor, accentColor, 0.35f)))
            g.FillPath(bezelBrush, outerPath);

        float inset = size <= 16 ? 3.2f * s : 2.8f * s;
        var screenRect = new RectangleF(
            outerRect.X + inset,
            outerRect.Y + inset,
            outerRect.Width - inset * 2f,
            outerRect.Height - inset * 2f);
        using (var screenPath = CreateRoundedRect(screenRect, Math.Max(1.5f, 2.6f * s)))
        using (var screenBrush = new LinearGradientBrush(
            new PointF(screenRect.Left, screenRect.Top),
            new PointF(screenRect.Left, screenRect.Bottom),
            Color.FromArgb(0x0E, 0x15, 0x28),
            Color.FromArgb(0x07, 0x0B, 0x14)))
            g.FillPath(screenBrush, screenPath);

        // Monitor stand
        using (var standOutline = new SolidBrush(Color.FromArgb(0xD8, 0x0B, 0x10, 0x1E)))
        {
            g.FillRectangle(standOutline, 12.1f * s, 23.2f * s, 7.8f * s, 4.4f * s);
            using var baseOutline = CreateRoundedRect(new RectangleF(7.1f * s, 25.9f * s, 17.8f * s, 5.1f * s), 2.2f * s);
            g.FillPath(standOutline, baseOutline);
        }
        using (var standBrush = new SolidBrush(bezelColor))
        {
            g.FillRectangle(standBrush, 13.0f * s, 23.5f * s, 6.0f * s, 3.8f * s);
            using var basePath = CreateRoundedRect(new RectangleF(8.0f * s, 26.8f * s, 16.0f * s, 3.4f * s), 1.7f * s);
            g.FillPath(standBrush, basePath);
        }

        switch (state)
        {
            case TrayVisualState.Online:
            case TrayVisualState.OnlineBridge:
                DrawPulseWave(g, screenRect, s, glowColor, glyphColor, bezelColor);
                if (state == TrayVisualState.OnlineBridge)
                    DrawBridgePip(g, s);
                break;

            case TrayVisualState.Offline:
                DrawCrescentMoon(g, screenRect, s, glyphColor);
                break;

            case TrayVisualState.Busy:
                DrawWakeBolt(g, screenRect, s, glyphColor, bezelColor);
                break;

            default:
                DrawProbeDots(g, screenRect, s, glyphColor);
                break;
        }

        return bmp;
    }

    private static void DrawBridgePip(Graphics g, float s)
    {
        float pipR = 5.4f * s;
        float px = 25.8f * s;
        float py = 6.2f * s;

        using var darkRing = new SolidBrush(Color.FromArgb(0xFF, 0x07, 0x0B, 0x14));
        g.FillEllipse(darkRing, px - pipR - 1.3f * s, py - pipR - 1.3f * s, (pipR + 1.3f * s) * 2f, (pipR + 1.3f * s) * 2f);

        using var pipGrad = new LinearGradientBrush(
            new PointF(px - pipR, py - pipR),
            new PointF(px + pipR, py + pipR),
            Color.FromArgb(0xFF, 0x38, 0xBD, 0xF8),
            Color.FromArgb(0xFF, 0x02, 0x84, 0xC7));
        g.FillEllipse(pipGrad, px - pipR, py - pipR, pipR * 2f, pipR * 2f);

        using var slashPen = new Pen(Color.White, Math.Max(1.1f, 1.8f * s))
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round
        };
        g.DrawLine(slashPen, px - 2.3f * s, py + 2.3f * s, px + 2.3f * s, py - 2.3f * s);
    }

    private static void DrawPulseWave(Graphics g, RectangleF screen, float s, Color glowColor, Color coreColor, Color brightColor)
    {
        float cy = screen.Y + screen.Height * 0.54f;
        var pts = new[]
        {
            new PointF(screen.Left + 1.4f * s, cy),
            new PointF(screen.Left + 5.8f * s, cy),
            new PointF(screen.Left + 8.6f * s, screen.Top + 2.4f * s),
            new PointF(screen.Left + 12.4f * s, screen.Bottom - 2.2f * s),
            new PointF(screen.Left + 16.0f * s, screen.Top + 4.4f * s),
            new PointF(screen.Left + 18.4f * s, cy),
            new PointF(screen.Right - 1.4f * s, cy)
        };

        using var glowPen = new Pen(glowColor, Math.Max(2.2f, 4.4f * s)) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round };
        using var mainPen = new Pen(brightColor, Math.Max(1.5f, 2.5f * s)) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round };
        using var corePen = new Pen(coreColor, Math.Max(0.9f, 1.2f * s)) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round };

        g.DrawLines(glowPen, pts);
        g.DrawLines(mainPen, pts);
        g.DrawLines(corePen, pts);
    }

    private static void DrawCrescentMoon(Graphics g, RectangleF screen, float s, Color moonColor)
    {
        float cx = screen.X + screen.Width * 0.47f;
        float cy = screen.Y + screen.Height * 0.52f;
        float r = Math.Min(screen.Width, screen.Height) * 0.41f;

        using var outerCircle = new GraphicsPath();
        outerCircle.AddEllipse(cx - r, cy - r, r * 2f, r * 2f);

        using var cutoutCircle = new GraphicsPath();
        cutoutCircle.AddEllipse(cx + r * 0.56f - r * 0.88f, cy - r * 0.24f - r * 0.88f, r * 1.76f, r * 1.76f);

        using var region = new Region(outerCircle);
        region.Exclude(cutoutCircle);
        using var moonBrush = new SolidBrush(moonColor);
        g.FillRegion(moonBrush, region);

        float starR = Math.Max(1.0f, 1.55f * s);
        using var starBrush = new SolidBrush(Color.FromArgb(0xFF, 0xFA, 0xD1));
        g.FillEllipse(starBrush, cx + r * 0.72f - starR, cy - r * 0.36f - starR, starR * 2f, starR * 2f);
    }

    private static void DrawWakeBolt(Graphics g, RectangleF screen, float s, Color coreColor, Color brightColor)
    {
        float cx = screen.X + screen.Width * 0.5f;
        float top = screen.Top + 1.4f * s;
        float bot = screen.Bottom - 1.4f * s;
        float midY = (top + bot) * 0.5f;

        var bolt = new[]
        {
            new PointF(cx + 2.0f * s, top),
            new PointF(cx - 4.6f * s, midY + 0.7f * s),
            new PointF(cx - 0.2f * s, midY + 0.7f * s),
            new PointF(cx - 2.2f * s, bot),
            new PointF(cx + 4.8f * s, midY - 0.7f * s),
            new PointF(cx + 0.4f * s, midY - 0.7f * s)
        };

        using var fillBrush = new LinearGradientBrush(new PointF(cx, top), new PointF(cx, bot), coreColor, brightColor);
        g.FillPolygon(fillBrush, bolt);
    }

    private static void DrawProbeDots(Graphics g, RectangleF screen, float s, Color dotColor)
    {
        float cy = screen.Y + screen.Height * 0.5f;
        float r = Math.Max(1.2f, 2.0f * s);
        float spacing = 5.4f * s;
        float cx = screen.X + screen.Width * 0.5f;

        using var brush = new SolidBrush(dotColor);
        g.FillEllipse(brush, cx - spacing - r, cy - r, r * 2f, r * 2f);
        g.FillEllipse(brush, cx - r, cy - r, r * 2f, r * 2f);
        g.FillEllipse(brush, cx + spacing - r, cy - r, r * 2f, r * 2f);
    }

    private static GraphicsPath CreateRoundedRect(RectangleF bounds, float radius)
    {
        float d = Math.Min(radius * 2f, Math.Min(bounds.Width, bounds.Height));
        var path = new GraphicsPath();
        if (d <= 0.5f)
        {
            path.AddRectangle(bounds);
            return path;
        }
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    private static Color Mix(Color a, Color b, float t) => Color.FromArgb(
        (int)(a.A + (b.A - a.A) * t),
        (int)(a.R + (b.R - a.R) * t),
        (int)(a.G + (b.G - a.G) * t),
        (int)(a.B + (b.B - a.B) * t));

    private static Icon PackPngFramesAsIcon(List<(int Size, byte[] Png)> frames, Size targetSize)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true);

        bw.Write((ushort)0);
        bw.Write((ushort)1);
        bw.Write((ushort)frames.Count);

        uint offset = (uint)(6 + 16 * frames.Count);
        foreach (var frame in frames)
        {
            byte dim = frame.Size >= 256 ? (byte)0 : (byte)frame.Size;
            bw.Write(dim);
            bw.Write(dim);
            bw.Write((byte)0);
            bw.Write((byte)0);
            bw.Write((ushort)1);
            bw.Write((ushort)32);
            bw.Write((uint)frame.Png.Length);
            bw.Write(offset);
            offset += (uint)frame.Png.Length;
        }

        foreach (var frame in frames) bw.Write(frame.Png);

        bw.Flush();
        ms.Position = 0;
        return new Icon(ms, targetSize);
    }
}
