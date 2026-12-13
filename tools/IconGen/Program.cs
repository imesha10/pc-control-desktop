using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;

namespace IconGen;

internal static class Program
{
    public static int Main(string[] args)
    {
        string outDir = args.Length > 0
            ? args[0]
            : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "PcControlDesktop", "Assets", "Icons"));

        string docsDir = args.Length > 1
            ? args[1]
            : Path.GetFullPath(Path.Combine(outDir, "..", "..", "..", "..", "docs"));

        Directory.CreateDirectory(outDir);
        Directory.CreateDirectory(docsDir);

        // 1. Render app_256.png and multi-res app.ico
        int[] appSizes = [256, 128, 64, 48, 32, 24, 20, 16];
        var icoFrames = new List<(int Size, byte[] Png)>();

        foreach (int sz in appSizes)
        {
            using var bmp = RenderAppIcon(sz);
            using var ms = new MemoryStream();
            bmp.Save(ms, ImageFormat.Png);
            byte[] bytes = ms.ToArray();
            icoFrames.Add((sz, bytes));

            if (sz == 256)
            {
                File.WriteAllBytes(Path.Combine(outDir, "app_256.png"), bytes);
                File.WriteAllBytes(Path.Combine(docsDir, "app-icon.png"), bytes);
            }
        }

        WriteIco(Path.Combine(outDir, "app.ico"), icoFrames);
        Console.WriteLine($"Generated app.ico & app_256.png -> {outDir}");

        // 2. Render crisp README Tray Status Showcase sheet
        using (var sheet = RenderTrayShowcase())
        {
            string sheetPath = Path.Combine(docsDir, "tray-states.png");
            sheet.Save(sheetPath, ImageFormat.Png);
            Console.WriteLine($"Generated tray-states.png -> {sheetPath}");
        }

        // 3. If live UI screenshots already exist in docsDir, composite widescreen README hero banner
        string powerPath = Path.Combine(docsDir, "screen-power.png");
        string servicesPath = Path.Combine(docsDir, "screen-services.png");
        string bridgePath = Path.Combine(docsDir, "screen-bridge.png");
        string iconPath = Path.Combine(docsDir, "app-icon.png");
        if (File.Exists(powerPath) && File.Exists(servicesPath) && File.Exists(bridgePath) && File.Exists(iconPath))
        {
            using var hero = RenderHeroBanner(iconPath, powerPath, servicesPath, bridgePath);
            string heroPath = Path.Combine(docsDir, "hero-banner.png");
            hero.Save(heroPath, ImageFormat.Png);
            Console.WriteLine($"Generated hero-banner.png -> {heroPath}");
        }

        return 0;
    }

    private static Bitmap RenderHeroBanner(string iconPath, string powerPath, string servicesPath, string bridgePath)
    {
        const int width = 1600;
        const int height = 760;
        var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.CompositingQuality = CompositingQuality.HighQuality;

        // Deep obsidian backdrop with subtle cyan & emerald ambient light pools
        using (var bg = new LinearGradientBrush(
            new PointF(0, 0), new PointF(width, height),
            Color.FromArgb(0xFF, 0x06, 0x0B, 0x16),
            Color.FromArgb(0xFF, 0x09, 0x11, 0x20)))
            g.FillRectangle(bg, 0, 0, width, height);

        // Ambient glow behind right showcase
        using (var gp1 = new GraphicsPath())
        {
            gp1.AddEllipse(700, -120, 920, 740);
            using var pgb1 = new PathGradientBrush(gp1)
            {
                CenterColor = Color.FromArgb(0x3C, 0x10, 0xB9, 0x81),
                SurroundColors = [Color.FromArgb(0x00, 0x10, 0xB9, 0x81)]
            };
            g.FillPath(pgb1, gp1);
        }
        using (var gp2 = new GraphicsPath())
        {
            gp2.AddEllipse(520, 220, 860, 680);
            using var pgb2 = new PathGradientBrush(gp2)
            {
                CenterColor = Color.FromArgb(0x36, 0x0E, 0xA5, 0xE9),
                SurroundColors = [Color.FromArgb(0x00, 0x0E, 0xA5, 0xE9)]
            };
            g.FillPath(pgb2, gp2);
        }
        using (var gp3 = new GraphicsPath())
        {
            gp3.AddEllipse(-120, -140, 640, 560);
            using var pgb3 = new PathGradientBrush(gp3)
            {
                CenterColor = Color.FromArgb(0x28, 0x38, 0xBD, 0xF8),
                SurroundColors = [Color.FromArgb(0x00, 0x38, 0xBD, 0xF8)]
            };
            g.FillPath(pgb3, gp3);
        }

        // Left branding column
        float leftX = 72f;
        using (var iconImg = Image.FromFile(iconPath))
            g.DrawImage(iconImg, leftX, 134f, 76f, 76f);

        // Badge pill next to icon
        var badgeRect = new RectangleF(leftX + 94f, 152f, 292f, 40f);
        using (var bp = CreateRoundedRect(badgeRect, 20f))
        using (var bFill = new SolidBrush(Color.FromArgb(0x22, 0x38, 0xBD, 0xF8)))
        using (var bBorder = new Pen(Color.FromArgb(0x66, 0x38, 0xBD, 0xF8), 1.3f))
        {
            g.FillPath(bFill, bp);
            g.DrawPath(bBorder, bp);
        }
        using (var badgeFont = new Font("Segoe UI", 11.5f, FontStyle.Bold))
        using (var badgeBrush = new SolidBrush(Color.FromArgb(0xFF, 0x7D, 0xD3, 0xFC)))
        using (var badgeFmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            g.DrawString("WINDOWS 11  •  FLUENT MICA", badgeFont, badgeBrush, badgeRect, badgeFmt);

        // Hero title
        using (var titleFont = new Font("Segoe UI", 46f, FontStyle.Bold))
        using (var whiteBrush = new SolidBrush(Color.FromArgb(0xFF, 0xF8, 0xFA, 0xFC)))
            g.DrawString("PC Control\nDesktop", titleFont, whiteBrush, leftX - 4f, 224f);

        // Hero subtitle
        using (var subFont = new Font("Segoe UI", 16f, FontStyle.Regular))
        using (var subBrush = new SolidBrush(Color.FromArgb(0xFF, 0x94, 0xA3, 0xB8)))
            g.DrawString(
                "One sleek Windows 11 command center to wake,\nsleep, shut down, restart, control Windows services\n& local AI servers, and bridge loopback SSH ports.",
                subFont, subBrush, leftX, 404f);

        // 2x2 feature highlight pills
        var pills = new (string Label, Color Dot, float X, float Y, float W)[]
        {
            ("Wake-on-LAN + Auto MAC", Color.FromArgb(0xFF, 0x34, 0xD3, 0x99), leftX, 532f, 256f),
            ("True S3 Sleep & S5 Off", Color.FromArgb(0xFF, 0xA5, 0xB4, 0xFC), leftX + 268f, 532f, 238f),
            ("Sunshine & InferZero", Color.FromArgb(0xFF, 0x38, 0xBD, 0xF8), leftX, 584f, 240f),
            ("Loopback SSH Bridge", Color.FromArgb(0xFF, 0xFB, 0xBF, 0x24), leftX + 252f, 584f, 254f)
        };
        using var pillFont = new Font("Segoe UI", 11.2f, FontStyle.Bold);
        using var pillTextBrush = new SolidBrush(Color.FromArgb(0xFF, 0xE2, 0xE8, 0xF0));
        foreach (var p in pills)
        {
            var pr = new RectangleF(p.X, p.Y, p.W, 38f);
            using var pp = CreateRoundedRect(pr, 19f);
            using var pf = new SolidBrush(Color.FromArgb(0x88, 0x0F, 0x17, 0x2A));
            using var pb = new Pen(Color.FromArgb(0x38, 0x94, 0xA3, 0xB8), 1.1f);
            g.FillPath(pf, pp);
            g.DrawPath(pb, pp);
            using var db = new SolidBrush(p.Dot);
            g.FillEllipse(db, p.X + 15f, p.Y + 14f, 10f, 10f);
            g.DrawString(p.Label, pillFont, pillTextBrush, p.X + 33f, p.Y + 8f);
        }

        // Right showcase: 3 layered real Windows 11 app windows (Services left-back, Bridge right-back, Power front-center)
        using var powerImg = Image.FromFile(powerPath);
        using var servicesImg = Image.FromFile(servicesPath);
        using var bridgeImg = Image.FromFile(bridgePath);

        DrawWindowCard(g, servicesImg, x: 642f, y: 118f, w: 356f, h: 502f, opacityShadow: 0.45f);
        DrawWindowCard(g, bridgeImg, x: 1182f, y: 118f, w: 356f, h: 502f, opacityShadow: 0.45f);
        DrawWindowCard(g, powerImg, x: 874f, y: 54f, w: 432f, h: 610f, opacityShadow: 0.65f, highlightBorder: true);

        return bmp;
    }

    private static void DrawWindowCard(Graphics g, Image img, float x, float y, float w, float h, float opacityShadow, bool highlightBorder = false)
    {
        // Multi-layer soft elevation shadow
        for (int i = 4; i >= 1; i--)
        {
            float spread = i * 7f;
            int alpha = (int)(opacityShadow * 55 / i);
            var sr = new RectangleF(x - spread * 0.4f, y + spread * 0.6f, w + spread * 0.8f, h + spread * 0.8f);
            using var sp = CreateRoundedRect(sr, 18f);
            using var sb = new SolidBrush(Color.FromArgb(alpha, 0, 0, 0));
            g.FillPath(sb, sp);
        }

        var rect = new RectangleF(x, y, w, h);
        using var clipPath = CreateRoundedRect(rect, 14f);
        var state = g.Save();
        g.SetClip(clipPath);
        g.DrawImage(img, rect);
        g.Restore(state);

        using var borderPen = new Pen(
            highlightBorder ? Color.FromArgb(0x78, 0x34, 0xD3, 0x99) : Color.FromArgb(0x45, 0x94, 0xA3, 0xB8),
            highlightBorder ? 2.0f : 1.3f);
        g.DrawPath(borderPen, clipPath);
    }

    private static Bitmap RenderAppIcon(int size)
    {
        var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.Clear(Color.Transparent);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.CompositingQuality = CompositingQuality.HighQuality;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;

        float s = size / 256f;
        float pad = 10f * s;
        var bgRect = new RectangleF(pad, pad, size - pad * 2f, size - pad * 2f);
        float radius = 56f * s;

        // Outer soft shadow rim
        using (var bgPath = CreateRoundedRect(bgRect, radius))
        {
            using (var bgGrad = new LinearGradientBrush(
                new PointF(bgRect.Left, bgRect.Top),
                new PointF(bgRect.Right, bgRect.Bottom),
                Color.FromArgb(0xFF, 0x10, 0x1A, 0x2E),
                Color.FromArgb(0xFF, 0x06, 0x0A, 0x14)))
            {
                g.FillPath(bgGrad, bgPath);
            }

            // Ambient cyan-emerald radial glow inside squircle
            g.SetClip(bgPath);
            using (var glowPath = new GraphicsPath())
            {
                glowPath.AddEllipse(24f * s, 12f * s, 208f * s, 208f * s);
                using var pgb = new PathGradientBrush(glowPath)
                {
                    CenterColor = Color.FromArgb(0x46, 0x10, 0xB9, 0x81),
                    SurroundColors = [Color.FromArgb(0x00, 0x0E, 0xA5, 0xE9)]
                };
                g.FillPath(pgb, glowPath);
            }

            using (var topBloom = new GraphicsPath())
            {
                topBloom.AddEllipse(48f * s, -36f * s, 160f * s, 120f * s);
                using var pgb2 = new PathGradientBrush(topBloom)
                {
                    CenterColor = Color.FromArgb(0x44, 0x38, 0xBD, 0xF8),
                    SurroundColors = [Color.FromArgb(0x00, 0x38, 0xBD, 0xF8)]
                };
                g.FillPath(pgb2, topBloom);
            }
            g.ResetClip();

            // Specular border highlight
            using var borderGrad = new LinearGradientBrush(
                new PointF(bgRect.Left, bgRect.Top),
                new PointF(bgRect.Right, bgRect.Bottom),
                Color.FromArgb(0x78, 0x7D, 0xD3, 0xFC),
                Color.FromArgb(0x32, 0x10, 0xB9, 0x81));
            using var borderPen = new Pen(borderGrad, Math.Max(1.2f, 4.5f * s));
            g.DrawPath(borderPen, bgPath);
        }

        // Stylized Desktop Monitor Frame around Power Symbol (matches PC Control Android + Desktop fusion)
        var screenRect = new RectangleF(46f * s, 48f * s, 164f * s, 126f * s);
        float screenRadius = 24f * s;
        using (var screenPath = CreateRoundedRect(screenRect, screenRadius))
        {
            using var fill = new LinearGradientBrush(
                new PointF(screenRect.Left, screenRect.Top),
                new PointF(screenRect.Right, screenRect.Bottom),
                Color.FromArgb(0xCC, 0x0B, 0x13, 0x24),
                Color.FromArgb(0xE8, 0x07, 0x0C, 0x16));
            g.FillPath(fill, screenPath);

            using var frameGrad = new LinearGradientBrush(
                new PointF(screenRect.Left, screenRect.Top),
                new PointF(screenRect.Right, screenRect.Bottom),
                Color.FromArgb(0xFF, 0x38, 0xBD, 0xF8),
                Color.FromArgb(0xFF, 0x10, 0xB9, 0x81));
            using var framePen = new Pen(frameGrad, Math.Max(1.6f, 8.5f * s));
            g.DrawPath(framePen, screenPath);
        }

        // Luminous glowing Power Glyph centered inside the screen
        float cx = 128f * s;
        float cy = 112f * s;
        float r = 34f * s;

        using (var powerGrad = new LinearGradientBrush(
            new PointF(cx - r, cy - r),
            new PointF(cx + r, cy + r),
            Color.FromArgb(0xFF, 0x7D, 0xD3, 0xFC),
            Color.FromArgb(0xFF, 0x34, 0xD3, 0x99)))
        {
            // Soft outer glow
            using var glowPen = new Pen(Color.FromArgb(0x45, 0x34, 0xD3, 0x99), Math.Max(2.5f, 18f * s))
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round
            };
            g.DrawArc(glowPen, cx - r, cy - r, r * 2f, r * 2f, -52f, 284f);
            g.DrawLine(glowPen, cx, cy - r - 6f * s, cx, cy - 4f * s);

            // Crisp power ring & stem
            using var powerPen = new Pen(powerGrad, Math.Max(1.8f, 11.5f * s))
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round
            };
            g.DrawArc(powerPen, cx - r, cy - r, r * 2f, r * 2f, -52f, 284f);
            g.DrawLine(powerPen, cx, cy - r - 6f * s, cx, cy - 4f * s);
        }

        // Sleek floating monitor stand horizon bar (subtle bridge accent)
        float barW = 78f * s;
        float barH = 12f * s;
        var barRect = new RectangleF(cx - barW / 2f, 196f * s, barW, barH);
        using (var barPath = CreateRoundedRect(barRect, 6f * s))
        using (var barGrad = new LinearGradientBrush(
            new PointF(barRect.Left, barRect.Top),
            new PointF(barRect.Right, barRect.Bottom),
            Color.FromArgb(0xFF, 0x38, 0xBD, 0xF8),
            Color.FromArgb(0xFF, 0x10, 0xB9, 0x81)))
        {
            g.FillPath(barGrad, barPath);
        }

        return bmp;
    }

    private enum PreviewTrayState { Online, OnlineBridge, Busy, Offline, Checking }

    private static Bitmap RenderTrayShowcase()
    {
        int width = 920;
        int height = 212;
        var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;

        // Clean dark glass container
        g.Clear(Color.Transparent);
        var bgRect = new RectangleF(2, 2, width - 4, height - 4);
        using (var bgPath = CreateRoundedRect(bgRect, 20))
        {
            using var bgBrush = new LinearGradientBrush(
                new PointF(0, 0), new PointF(width, height),
                Color.FromArgb(0xFF, 0x0F, 0x16, 0x26),
                Color.FromArgb(0xFF, 0x09, 0x0E, 0x19));
            g.FillPath(bgBrush, bgPath);
            using var borderPen = new Pen(Color.FromArgb(0x36, 0x94, 0xA3, 0xB8), 1.5f);
            g.DrawPath(borderPen, bgPath);
        }

        var items = new (PreviewTrayState State, string Title, string Subtitle, Color Accent)[]
        {
            (PreviewTrayState.Online, "Online", "PC awake & ready", Color.FromArgb(0xFF, 0x34, 0xD3, 0x99)),
            (PreviewTrayState.OnlineBridge, "Online + Bridge", "SSH loopback live", Color.FromArgb(0xFF, 0x38, 0xBD, 0xF8)),
            (PreviewTrayState.Busy, "Waking / Busy", "Magic packet or SSH", Color.FromArgb(0xFF, 0xFB, 0xBF, 0x24)),
            (PreviewTrayState.Offline, "Offline / Sleep", "Standby S3 or S5", Color.FromArgb(0xFF, 0xFB, 0x71, 0x85)),
            (PreviewTrayState.Checking, "Checking", "Probing LAN / SSH", Color.FromArgb(0xFF, 0x7D, 0xD3, 0xFC))
        };

        float colW = (width - 48f) / items.Length;
        using var titleFont = new Font("Segoe UI", 11.5f, FontStyle.Bold);
        using var subFont = new Font("Segoe UI", 9.2f, FontStyle.Regular);
        using var tagFont = new Font("Segoe UI", 8.2f, FontStyle.Bold);
        using var centerFmt = new StringFormat { Alignment = StringAlignment.Center };

        for (int i = 0; i < items.Length; i++)
        {
            var item = items[i];
            float cx = 24f + colW * i + colW / 2f;

            // Subtle tile card
            var tileRect = new RectangleF(24f + colW * i + 7f, 18f, colW - 14f, height - 36f);
            using (var tilePath = CreateRoundedRect(tileRect, 14))
            {
                using var tileFill = new SolidBrush(Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF));
                g.FillPath(tileFill, tilePath);
                using var tileBorder = new Pen(Color.FromArgb(0x38, item.Accent.R, item.Accent.G, item.Accent.B), 1f);
                g.DrawPath(tileBorder, tilePath);
            }

            // Icon preview (dark taskbar pill + light taskbar pill side-by-side)
            using var icon64 = RenderTrayIcon(item.State, 64);
            var darkPill = new RectangleF(cx - 56f, 36f, 52f, 52f);
            var lightPill = new RectangleF(cx + 4f, 36f, 52f, 52f);

            using (var dp = CreateRoundedRect(darkPill, 11))
            using (var db = new SolidBrush(Color.FromArgb(0xFF, 0x18, 0x1C, 0x24)))
                g.FillPath(db, dp);

            using (var lp = CreateRoundedRect(lightPill, 11))
            using (var lb = new SolidBrush(Color.FromArgb(0xFF, 0xE8, 0xEE, 0xF5)))
                g.FillPath(lb, lp);

            g.DrawImage(icon64, darkPill.X + 10f, darkPill.Y + 10f, 32f, 32f);
            g.DrawImage(icon64, lightPill.X + 10f, lightPill.Y + 10f, 32f, 32f);

            // Labels
            using var titleBrush = new SolidBrush(Color.FromArgb(0xFF, 0xF8, 0xFA, 0xFC));
            using var subBrush = new SolidBrush(Color.FromArgb(0xFF, 0x94, 0xA3, 0xB8));
            using var tinyBrush = new SolidBrush(Color.FromArgb(0xAA, 0x64, 0x74, 0x8B));

            g.DrawString("DARK / LIGHT", tagFont, tinyBrush, cx, 95f, centerFmt);
            g.DrawString(item.Title, titleFont, titleBrush, cx, 120f, centerFmt);
            g.DrawString(item.Subtitle, subFont, subBrush, cx, 144f, centerFmt);
        }

        return bmp;
    }

    private static Bitmap RenderTrayIcon(PreviewTrayState state, int size)
    {
        var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.Clear(Color.Transparent);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.CompositingQuality = CompositingQuality.HighQuality;

        float s = size / 32f;
        var (bezelColor, glowColor, glyphColor, accentColor) = state switch
        {
            PreviewTrayState.Online or PreviewTrayState.OnlineBridge => (
                Color.FromArgb(0x00, 0xF5, 0x7A),
                Color.FromArgb(0x55, 0x00, 0xFF, 0x88),
                Color.FromArgb(0x7C, 0xFF, 0xC4),
                Color.FromArgb(0x00, 0xE5, 0xFF)),
            PreviewTrayState.Offline => (
                Color.FromArgb(0xFF, 0x3B, 0x6B),
                Color.FromArgb(0x50, 0xFF, 0x2E, 0x63),
                Color.FromArgb(0xFF, 0xDE, 0x4D),
                Color.FromArgb(0xFF, 0x75, 0x97)),
            PreviewTrayState.Busy => (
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

        var haloRect = new RectangleF(0.6f * s, 1.1f * s, 30.8f * s, 23.8f * s);
        using (var haloPath = CreateRoundedRect(haloRect, 5.6f * s))
        using (var haloBrush = new SolidBrush(Color.FromArgb(0xD8, 0x0B, 0x10, 0x1E)))
            g.FillPath(haloBrush, haloPath);

        var outerRect = new RectangleF(1.5f * s, 2.0f * s, 29.0f * s, 22.0f * s);
        using (var outerPath = CreateRoundedRect(outerRect, 5.0f * s))
        using (var bezelBrush = new LinearGradientBrush(
            new PointF(outerRect.Left, outerRect.Top), new PointF(outerRect.Right, outerRect.Bottom),
            bezelColor, accentColor))
            g.FillPath(bezelBrush, outerPath);

        float inset = 2.8f * s;
        var screenRect = new RectangleF(outerRect.X + inset, outerRect.Y + inset, outerRect.Width - inset * 2f, outerRect.Height - inset * 2f);
        using (var screenPath = CreateRoundedRect(screenRect, 2.6f * s))
        using (var screenBrush = new LinearGradientBrush(
            new PointF(screenRect.Left, screenRect.Top), new PointF(screenRect.Left, screenRect.Bottom),
            Color.FromArgb(0x0E, 0x15, 0x28), Color.FromArgb(0x07, 0x0B, 0x14)))
            g.FillPath(screenBrush, screenPath);

        // Stand
        using (var standOutline = new SolidBrush(Color.FromArgb(0xD8, 0x0B, 0x10, 0x1E)))
        {
            g.FillRectangle(standOutline, 12.1f * s, 23.2f * s, 7.8f * s, 4.4f * s);
            using var bo = CreateRoundedRect(new RectangleF(7.1f * s, 25.9f * s, 17.8f * s, 5.1f * s), 2.2f * s);
            g.FillPath(standOutline, bo);
        }
        using (var standBrush = new SolidBrush(bezelColor))
        {
            g.FillRectangle(standBrush, 13.0f * s, 23.5f * s, 6.0f * s, 3.8f * s);
            using var bp = CreateRoundedRect(new RectangleF(8.0f * s, 26.8f * s, 16.0f * s, 3.4f * s), 1.7f * s);
            g.FillPath(standBrush, bp);
        }

        // Interior glyphs
        if (state is PreviewTrayState.Online or PreviewTrayState.OnlineBridge)
        {
            float cy = screenRect.Y + screenRect.Height * 0.54f;
            var pts = new[]
            {
                new PointF(screenRect.Left + 1.4f * s, cy),
                new PointF(screenRect.Left + 5.8f * s, cy),
                new PointF(screenRect.Left + 8.6f * s, screenRect.Top + 2.4f * s),
                new PointF(screenRect.Left + 12.4f * s, screenRect.Bottom - 2.2f * s),
                new PointF(screenRect.Left + 16.0f * s, screenRect.Top + 4.4f * s),
                new PointF(screenRect.Left + 18.4f * s, cy),
                new PointF(screenRect.Right - 1.4f * s, cy)
            };
            using var gp = new Pen(glowColor, 4.4f * s) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round };
            using var mp = new Pen(bezelColor, 2.5f * s) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round };
            using var cp = new Pen(glyphColor, 1.2f * s) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawLines(gp, pts);
            g.DrawLines(mp, pts);
            g.DrawLines(cp, pts);

            if (state == PreviewTrayState.OnlineBridge)
            {
                // Luminous Electric Cyan bridge pip badge at top-right corner
                float pipR = 5.4f * s;
                float px = 25.8f * s;
                float py = 6.2f * s;
                using var darkRing = new SolidBrush(Color.FromArgb(0xFF, 0x07, 0x0B, 0x14));
                g.FillEllipse(darkRing, px - pipR - 1.3f * s, py - pipR - 1.3f * s, (pipR + 1.3f * s) * 2f, (pipR + 1.3f * s) * 2f);
                using var pipGrad = new LinearGradientBrush(
                    new PointF(px - pipR, py - pipR), new PointF(px + pipR, py + pipR),
                    Color.FromArgb(0xFF, 0x38, 0xBD, 0xF8), Color.FromArgb(0xFF, 0x02, 0x84, 0xC7));
                g.FillEllipse(pipGrad, px - pipR, py - pipR, pipR * 2f, pipR * 2f);
                using var slashPen = new Pen(Color.White, 1.8f * s) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                g.DrawLine(slashPen, px - 2.3f * s, py + 2.3f * s, px + 2.3f * s, py - 2.3f * s);
            }
        }
        else if (state == PreviewTrayState.Offline)
        {
            float cx = screenRect.X + screenRect.Width * 0.47f;
            float cy = screenRect.Y + screenRect.Height * 0.52f;
            float r = Math.Min(screenRect.Width, screenRect.Height) * 0.41f;
            using var outerCircle = new GraphicsPath();
            outerCircle.AddEllipse(cx - r, cy - r, r * 2f, r * 2f);
            using var cutoutCircle = new GraphicsPath();
            cutoutCircle.AddEllipse(cx + r * 0.56f - r * 0.88f, cy - r * 0.24f - r * 0.88f, r * 1.76f, r * 1.76f);
            using var region = new Region(outerCircle);
            region.Exclude(cutoutCircle);
            using var mb = new SolidBrush(glyphColor);
            g.FillRegion(mb, region);
            float starR = 1.55f * s;
            using var sb = new SolidBrush(Color.FromArgb(0xFF, 0xFA, 0xD1));
            g.FillEllipse(sb, cx + r * 0.72f - starR, cy - r * 0.36f - starR, starR * 2f, starR * 2f);
        }
        else if (state == PreviewTrayState.Busy)
        {
            float cx = screenRect.X + screenRect.Width * 0.5f;
            float top = screenRect.Top + 1.4f * s;
            float bot = screenRect.Bottom - 1.4f * s;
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
            using var fb = new LinearGradientBrush(new PointF(cx, top), new PointF(cx, bot), glyphColor, bezelColor);
            g.FillPolygon(fb, bolt);
        }
        else
        {
            float cy = screenRect.Y + screenRect.Height * 0.5f;
            float r = 2.0f * s;
            float spacing = 5.4f * s;
            float cx = screenRect.X + screenRect.Width * 0.5f;
            using var b = new SolidBrush(glyphColor);
            g.FillEllipse(b, cx - spacing - r, cy - r, r * 2f, r * 2f);
            g.FillEllipse(b, cx - r, cy - r, r * 2f, r * 2f);
            g.FillEllipse(b, cx + spacing - r, cy - r, r * 2f, r * 2f);
        }

        return bmp;
    }

    private static GraphicsPath CreateRoundedRect(RectangleF bounds, float radius)
    {
        float d = Math.Min(radius * 2f, Math.Min(bounds.Width, bounds.Height));
        var path = new GraphicsPath();
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    private static void WriteIco(string path, List<(int Size, byte[] Png)> frames)
    {
        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs);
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

        foreach (var frame in frames)
        {
            bw.Write(frame.Png);
        }
    }
}
