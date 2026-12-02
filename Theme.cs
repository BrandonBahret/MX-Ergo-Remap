using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace ErgoControl;

/// <summary>Colours, fonts and small drawing helpers shared by every control.</summary>
internal static class UI
{
    /// <summary>Device DPI / 96. Set once by MainForm before any control is created.</summary>
    public static float Scale = 1f;
    public static int Px(float v) => (int)Math.Round(v * Scale);
    public static float F(float v) => v * Scale;

    public static readonly Color Bg = Color.FromArgb(18, 19, 21);
    public static readonly Color Surface = Color.FromArgb(27, 28, 31);
    public static readonly Color SurfaceHover = Color.FromArgb(38, 40, 44);
    public static readonly Color Field = Color.FromArgb(21, 22, 24);
    public static readonly Color Border = Color.FromArgb(46, 48, 52);
    public static readonly Color BorderStrong = Color.FromArgb(76, 79, 85);
    public static readonly Color Text = Color.FromArgb(238, 240, 242);
    public static readonly Color TextDim = Color.FromArgb(155, 160, 166);
    public static readonly Color TextFaint = Color.FromArgb(110, 115, 121);
    public static readonly Color Accent = Color.FromArgb(0, 220, 199);
    public static readonly Color AccentPressed = Color.FromArgb(0, 172, 156);
    public static readonly Color OnAccent = Color.FromArgb(4, 28, 25);
    public static readonly Color Danger = Color.FromArgb(244, 112, 112);
    public static readonly Color Good = Color.FromArgb(76, 217, 130);

    static readonly Dictionary<string, Font> fonts = new();

    /// <summary>Cached Segoe UI font. "Semibold" reads as a proper weight instead of faux-bold.</summary>
    public static Font Fnt(float points, bool semibold = false)
    {
        string key = points.ToString("0.##") + (semibold ? "s" : "r");
        if (!fonts.TryGetValue(key, out var f))
            fonts[key] = f = new Font(semibold ? "Segoe UI Semibold" : "Segoe UI", points, FontStyle.Regular, GraphicsUnit.Point);
        return f;
    }

    public static int Clamp(int v, int lo, int hi) => v < lo ? lo : v > hi ? hi : v;
    public static float Clamp(float v, float lo, float hi) => v < lo ? lo : v > hi ? hi : v;

    public static bool Has(string haystack, string needle) =>
        haystack.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0;

    public static Color Mix(Color a, Color b, float t) => Color.FromArgb(
        (int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));

    public static GraphicsPath RoundRect(RectangleF r, float radius)
    {
        var p = new GraphicsPath();
        float d = Math.Min(radius * 2f, Math.Min(r.Width, r.Height));
        if (d < 1f) { p.AddRectangle(r); return p; }
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    public static void FillRound(Graphics g, Color c, RectangleF r, float radius)
    {
        using var path = RoundRect(r, radius);
        using var brush = new SolidBrush(c);
        g.FillPath(brush, path);
    }

    public static void StrokeRound(Graphics g, Color c, RectangleF r, float radius, float width = 1f)
    {
        using var path = RoundRect(r, radius);
        using var pen = new Pen(c, width);
        g.DrawPath(pen, path);
    }

    /// <summary>Crisp GDI text. Colours must be opaque (TextRenderer ignores alpha).</summary>
    public static void DrawText(Graphics g, string text, Font font, Color color, Rectangle bounds,
        TextFormatFlags align = TextFormatFlags.Left)
    {
        if (string.IsNullOrEmpty(text) || bounds.Width <= 0 || bounds.Height <= 0) return;
        TextRenderer.DrawText(g, text, font, bounds, color,
            TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis |
            TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | align);
    }

    public static int TextWidth(string text, Font font) =>
        TextRenderer.MeasureText(text, font, new Size(int.MaxValue, int.MaxValue),
            TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width;
}

internal enum Glyph { Mouse, Bolt, Search, Close, Plus, Check, Settings, Global, Refresh, Keyboard, Terminal, Play }

/// <summary>Line icons drawn with paths, so they scale with DPI and never depend on installed fonts.</summary>
internal static class Icons
{
    public static void Draw(Graphics g, Glyph glyph, RectangleF r, Color color, float strokePx)
    {
        var old = g.SmoothingMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var pen = new Pen(color, strokePx) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        float x = r.X, y = r.Y, w = r.Width, h = r.Height;
        PointF P(float px, float py) => new PointF(x + px * w, y + py * h);

        switch (glyph)
        {
            case Glyph.Mouse:
            {
                var body = new RectangleF(x + w * .24f, y + h * .04f, w * .52f, h * .92f);
                using var path = UI.RoundRect(body, body.Width / 2f);
                g.DrawPath(pen, path);
                g.DrawLine(pen, P(.5f, .06f), P(.5f, .38f));
                g.DrawLine(pen, P(.25f, .38f), P(.75f, .38f));
                break;
            }
            case Glyph.Bolt:
                g.DrawPolygon(pen, new[] { P(.58f, .04f), P(.2f, .56f), P(.47f, .56f), P(.4f, .96f), P(.8f, .40f), P(.53f, .40f) });
                break;
            case Glyph.Search:
                g.DrawEllipse(pen, x + w * .08f, y + h * .08f, w * .6f, h * .6f);
                g.DrawLine(pen, P(.6f, .6f), P(.92f, .92f));
                break;
            case Glyph.Close:
                g.DrawLine(pen, P(.24f, .24f), P(.76f, .76f));
                g.DrawLine(pen, P(.76f, .24f), P(.24f, .76f));
                break;
            case Glyph.Plus:
                g.DrawLine(pen, P(.5f, .2f), P(.5f, .8f));
                g.DrawLine(pen, P(.2f, .5f), P(.8f, .5f));
                break;
            case Glyph.Check:
                g.DrawLines(pen, new[] { P(.18f, .54f), P(.42f, .78f), P(.84f, .26f) });
                break;
            case Glyph.Settings:
                g.DrawLine(pen, P(.12f, .30f), P(.88f, .30f));
                g.DrawLine(pen, P(.12f, .70f), P(.88f, .70f));
                g.DrawEllipse(pen, x + w * .34f, y + h * .18f, w * .24f, h * .24f);
                g.DrawEllipse(pen, x + w * .58f, y + h * .58f, w * .24f, h * .24f);
                break;
            case Glyph.Global:
                g.DrawEllipse(pen, x + w * .14f, y + h * .14f, w * .26f, h * .26f);
                g.DrawEllipse(pen, x + w * .60f, y + h * .14f, w * .26f, h * .26f);
                g.DrawEllipse(pen, x + w * .14f, y + h * .60f, w * .26f, h * .26f);
                g.DrawEllipse(pen, x + w * .60f, y + h * .60f, w * .26f, h * .26f);
                break;
            case Glyph.Keyboard:
            {
                var body = new RectangleF(x + w * .06f, y + h * .22f, w * .88f, h * .56f);
                using var path = UI.RoundRect(body, UI.F(2.5f));
                g.DrawPath(pen, path);
                foreach (float kx in new[] { .24f, .42f, .60f, .78f }) g.DrawLine(pen, P(kx, .41f), P(kx + .01f, .41f));
                g.DrawLine(pen, P(.30f, .62f), P(.70f, .62f));
                break;
            }
            case Glyph.Terminal:
            {
                var body = new RectangleF(x + w * .06f, y + h * .14f, w * .88f, h * .72f);
                using var path = UI.RoundRect(body, UI.F(2.5f));
                g.DrawPath(pen, path);
                g.DrawLines(pen, new[] { P(.24f, .38f), P(.40f, .50f), P(.24f, .62f) });
                g.DrawLine(pen, P(.50f, .64f), P(.74f, .64f));
                break;
            }
            case Glyph.Play:
                g.DrawPolygon(pen, new[] { P(.30f, .18f), P(.82f, .50f), P(.30f, .82f) });
                break;
            case Glyph.Refresh:
                g.DrawArc(pen, x + w * .18f, y + h * .18f, w * .64f, h * .64f, 35, 285);
                g.DrawLines(pen, new[] { P(.76f, .08f), P(.88f, .36f), P(.58f, .34f) });
                break;
        }
        g.SmoothingMode = old;
    }
}

/// <summary>Generates the window / tray icon so the app no longer shows the generic Windows one.</summary>
internal static class AppIcon
{
    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr handle);

    public static Icon Create(int size = 32)
    {
        using var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            var rect = new RectangleF(0, 0, size, size);
            using (var path = UI.RoundRect(rect, size * .26f))
            using (var brush = new LinearGradientBrush(rect, Color.FromArgb(0, 232, 208), Color.FromArgb(0, 160, 150), 90f))
                g.FillPath(brush, path);
            float pad = size * .2f;
            Icons.Draw(g, Glyph.Mouse, new RectangleF(pad, pad, size - pad * 2, size - pad * 2), UI.OnAccent, Math.Max(1.5f, size / 11f));
        }
        IntPtr hIcon = bmp.GetHicon();
        try { using var tmp = Icon.FromHandle(hIcon); return (Icon)tmp.Clone(); }
        finally { DestroyIcon(hIcon); }
    }
}
