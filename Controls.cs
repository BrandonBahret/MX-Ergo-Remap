using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace ErgoControl;

/// <summary>Base for every owner-drawn control: double buffered, DPI-aware, keyboard friendly.</summary>
internal abstract class Surface : Control
{
    protected bool KeyActivates;

    protected Surface()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        BackColor = UI.Bg; ForeColor = UI.Text; Font = UI.Fnt(9.5f); TabStop = false;
    }

    /// <summary>What shows behind rounded corners: whatever the parent is painted with.</summary>
    protected Color Backdrop => Parent?.BackColor ?? UI.Bg;

    protected static void Smooth(Graphics g)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
    }

    protected void DrawFocus(Graphics g, RectangleF r, float radius)
    {
        if (Focused && ShowFocusCues)
            UI.StrokeRound(g, UI.Accent, new RectangleF(r.X + 1, r.Y + 1, r.Width - 2, r.Height - 2), radius, UI.F(1.5f));
    }

    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (KeyActivates && (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter))
        {
            e.Handled = true;
            OnClick(EventArgs.Empty);
        }
    }
}

internal class BufferedTable : TableLayoutPanel
{
    public bool BottomBorder { get; set; }

    public BufferedTable()
    {
        DoubleBuffered = true;
        Margin = Padding.Empty;
        BackColor = UI.Bg;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (!BottomBorder) return;
        using var pen = new Pen(UI.Border);
        e.Graphics.DrawLine(pen, 0, Height - 1, Width, Height - 1);
    }
}

// ───────────────────────────── text ─────────────────────────────

internal sealed class TextLabel : Surface
{
    bool autoFit = true;
    public int PadLeft { get; set; }
    public bool Wrap { get; set; }

    public bool AutoFit { get => autoFit; set { autoFit = value; if (value) FitWidth(); } }

    public TextLabel(string text = "", float size = 9.5f, bool semibold = false, Color? color = null)
    {
        Font = UI.Fnt(size, semibold);
        ForeColor = color ?? UI.Text;
        Text = text;
        FitWidth();
    }

    public void FitWidth()
    {
        Width = UI.TextWidth(Text, Font) + PadLeft + UI.Px(2);
        Height = Font.Height + UI.Px(6);
    }

    protected override void OnTextChanged(EventArgs e)
    {
        base.OnTextChanged(e);
        if (autoFit) FitWidth();
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Backdrop);
        var bounds = new Rectangle(PadLeft, 0, Math.Max(0, Width - PadLeft), Height);
        if (Wrap)
            TextRenderer.DrawText(g, Text, Font, bounds, ForeColor,
                TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.WordBreak | TextFormatFlags.Left | TextFormatFlags.Top);
        else
            UI.DrawText(g, Text, Font, ForeColor, bounds);
    }
}

/// <summary>Screen / panel title with an optional control (button) pinned to the right.</summary>
internal sealed class Heading : Surface
{
    readonly float titleSize;
    string title = "", subtitle = "";
    Control? trailing;

    public int PadX { get; set; } = UI.Px(32);
    public string Title { get => title; set { title = value; Invalidate(); } }
    public string Subtitle { get => subtitle; set { subtitle = value; Invalidate(); } }

    public Control? Trailing
    {
        get => trailing;
        set { trailing = value; if (value != null) Controls.Add(value); PerformLayout(); }
    }

    public Heading(float titleSize = 20f) { this.titleSize = titleSize; }

    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);
        if (trailing != null)
            trailing.Location = new Point(Width - PadX - trailing.Width, (Height - trailing.Height) / 2);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Backdrop);
        var tf = UI.Fnt(titleSize, true);
        var sf = UI.Fnt(9.5f);
        int th = tf.Height, sh = subtitle.Length > 0 ? sf.Height : 0;
        int block = th + (sh > 0 ? UI.Px(3) + sh : 0);
        int y = (Height - block) / 2;
        int w = Math.Max(0, Width - PadX * 2 - (trailing?.Width ?? 0) - UI.Px(16));
        UI.DrawText(g, title, tf, UI.Text, new Rectangle(PadX, y, w, th));
        if (sh > 0) UI.DrawText(g, subtitle, sf, UI.TextDim, new Rectangle(PadX, y + th + UI.Px(3), w, sh));
    }
}

internal sealed class FooterBar : Surface
{
    string message = "";
    int? percentage;
    bool connected, charging;
    readonly ToolTip toolTip = new();

    public FooterBar() => UpdateToolTip();

    public string Message { get => message; set { message = value; Invalidate(); } }

    public void SetConnected(bool value)
    {
        connected = value;
        if (!value) { percentage = null; charging = false; }
        UpdateToolTip();
        Invalidate();
    }

    public void SetBatteryStatus(int? value, bool isCharging)
    {
        percentage = value is >= 0 and <= 100 ? value : null;
        charging = isCharging;
        UpdateToolTip();
        Invalidate();
    }

    void UpdateToolTip()
    {
        string state = !connected ? "Not connected" : charging ? "Charging" : percentage.HasValue ? "On battery" : "Unavailable";
        string level = connected && percentage.HasValue ? $"{percentage.Value}%" : "Unknown";
        toolTip.SetToolTip(this, $"Battery: {level} · {state}");
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(UI.Bg);
        using (var pen = new Pen(UI.Border)) g.DrawLine(pen, 0, 0, Width, 0);

        Color iconColor = connected && charging ? UI.Good : UI.TextFaint;
        float iconHeight = UI.Px(12), contentTop = 1f;
        var body = new RectangleF(UI.Px(12), contentTop + (Height - contentTop - iconHeight) / 2f, UI.Px(18), iconHeight);
        using (var outline = new Pen(iconColor, UI.F(1.1f)))
        using (var path = UI.RoundRect(body, UI.F(2)))
            g.DrawPath(outline, path);

        var inner = new RectangleF(body.X + UI.Px(2), body.Y + UI.Px(2), body.Width - UI.Px(4), body.Height - UI.Px(4));
        if (connected && percentage is int level && level > 0)
        {
            var fill = new RectangleF(inner.X, inner.Y, inner.Width * level / 100f, inner.Height);
            using var brush = new SolidBrush(iconColor);
            g.FillRectangle(brush, fill);
        }

        var terminal = new RectangleF(body.Right + UI.Px(1), body.Y + UI.Px(3), UI.Px(2), UI.Px(6));
        using (var brush = new SolidBrush(iconColor))
            g.FillRectangle(brush, terminal);

        UI.DrawText(g, message, UI.Fnt(9f), UI.TextFaint, new Rectangle(UI.Px(52), 1, Width - UI.Px(84), Height - 1));
    }
}

// ───────────────────────────── containers ─────────────────────────────

internal sealed class Card : Surface
{
    /// <summary>Plain controls ignore Padding when docking children, so opt-in: children are inset by Padding plus the 1px border.</summary>
    public bool HonorPadding { get; set; }

    public override Rectangle DisplayRectangle
    {
        get
        {
            if (!HonorPadding) return base.DisplayRectangle;
            var p = Padding;
            return new Rectangle(p.Left + 1, p.Top + 1, Math.Max(0, Width - p.Horizontal - 2), Math.Max(0, Height - p.Vertical - 2));
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; Smooth(g);
        g.Clear(Backdrop);
        var r = new RectangleF(.5f, .5f, Width - 1, Height - 1);
        UI.FillRound(g, UI.Surface, r, UI.F(12));
        UI.StrokeRound(g, UI.Border, r, UI.F(12));
    }
}

/// <summary>Side panel with a hairline on its left edge.</summary>
internal sealed class Sheet : Surface
{
    public Sheet() { BackColor = UI.Surface; Padding = new Padding(1, 0, 0, 0); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(UI.Surface);
        using var pen = new Pen(UI.Border);
        g.DrawLine(pen, 0, 0, 0, Height);
    }
}

// ───────────────────────────── buttons ─────────────────────────────

internal enum BtnKind { Primary, Secondary, Ghost, Danger }

internal sealed class Btn : Surface
{
    bool hot, down;
    public BtnKind Kind { get; set; }
    public Glyph? Icon { get; set; }
    public bool AutoFit { get; set; } = true;
    public bool TextLeftAligned { get; set; }

    public Btn(string text, BtnKind kind = BtnKind.Secondary, Glyph? icon = null)
    {
        Kind = kind; Icon = icon; Text = text;
        Font = UI.Fnt(9.5f, true); Cursor = Cursors.Hand; TabStop = true; KeyActivates = true;
        Height = UI.Px(36);
        FitWidth();
    }

    public void FitWidth()
    {
        if (!AutoFit) return;
        int w = string.IsNullOrEmpty(Text) ? 0 : UI.TextWidth(Text, Font);
        Width = w + UI.Px(Icon.HasValue ? 56 : 40);
    }

    protected override void OnTextChanged(EventArgs e) { base.OnTextChanged(e); FitWidth(); Invalidate(); }
    protected override void OnEnabledChanged(EventArgs e) { base.OnEnabledChanged(e); Cursor = Enabled ? Cursors.Hand : Cursors.Default; Invalidate(); }
    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hot = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hot = down = false; Invalidate(); }
    protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); if (e.Button == MouseButtons.Left) { down = true; Invalidate(); } }
    protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); down = false; Invalidate(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; Smooth(g);
        g.Clear(Backdrop);
        var r = new RectangleF(.5f, .5f, Width - 1, Height - 1);
        float radius = UI.F(8);
        bool on = Enabled;
        Color fill = Color.Empty, border = Color.Empty, fg = UI.Text;

        switch (Kind)
        {
            case BtnKind.Primary:
                fill = !on ? UI.Mix(UI.Surface, UI.Accent, .16f)
                     : down ? UI.AccentPressed
                     : hot ? UI.Mix(UI.Accent, Color.White, .14f) : UI.Accent;
                fg = on ? UI.OnAccent : UI.TextFaint;
                break;
            case BtnKind.Secondary:
                fill = hot && on ? UI.SurfaceHover : UI.Surface;
                border = hot && on ? UI.BorderStrong : UI.Border;
                fg = on ? UI.Text : UI.TextFaint;
                break;
            case BtnKind.Ghost:
                if (hot && on) fill = UI.SurfaceHover;
                fg = on ? (hot ? UI.Text : UI.TextDim) : UI.TextFaint;
                break;
            case BtnKind.Danger:
                if (hot && on) fill = UI.Mix(Backdrop, UI.Danger, .16f);
                fg = on ? UI.Danger : UI.TextFaint;
                break;
        }

        if (fill.A > 0) UI.FillRound(g, fill, r, radius);
        if (border.A > 0) UI.StrokeRound(g, border, r, radius);

        int iconSize = UI.Px(16), gap = UI.Px(8);
        int tw = string.IsNullOrEmpty(Text) ? 0 : UI.TextWidth(Text, Font);
        int total = tw + (Icon.HasValue ? iconSize + (tw > 0 ? gap : 0) : 0);
        int x = TextLeftAligned ? UI.Px(12) : (Width - total) / 2;
        if (Icon.HasValue)
        {
            Icons.Draw(g, Icon.Value, new RectangleF(x, (Height - iconSize) / 2f, iconSize, iconSize), fg, UI.F(1.6f));
            x += iconSize + (tw > 0 ? gap : 0);
        }
        if (tw > 0) UI.DrawText(g, Text, Font, fg, new Rectangle(x, 0, tw + UI.Px(2), Height));
        DrawFocus(g, r, radius);
    }
}

internal sealed class AppProfileButton : Surface
{
    bool hot;
    bool selected;

    public bool IsGlobal { get; }
    public string? ProfileName { get; set; }
    public bool Selected { get => selected; set { selected = value; Invalidate(); } }

    public AppProfileButton(string name, Image? iconImage, bool isGlobal)
    {
        Text = name;
        IconImage = iconImage;
        IsGlobal = isGlobal;
        Width = UI.Px(40);
        Height = UI.Px(36);
        Cursor = Cursors.Hand;
        TabStop = true;
        KeyActivates = true;
        AccessibleName = name;
        AccessibleRole = AccessibleRole.PushButton;
    }

    public Image? IconImage { get; }

    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hot = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hot = false; Invalidate(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        Smooth(g);
        g.Clear(Backdrop);

        var bounds = new RectangleF(UI.Px(3), UI.Px(1), Width - UI.Px(6), Height - UI.Px(4));
        if (selected)
            UI.FillRound(g, UI.Mix(Backdrop, UI.Accent, .13f), bounds, UI.Px(7));
        else if (hot)
            UI.FillRound(g, UI.SurfaceHover, bounds, UI.Px(7));

        int size = Math.Min(UI.Px(26), Height - UI.Px(8));
        var iconBounds = new RectangleF((Width - size) / 2f, (Height - size) / 2f - UI.Px(1), size, size);
        if (IsGlobal)
            Icons.Draw(g, Glyph.Global, iconBounds, selected ? UI.Accent : (hot ? UI.Text : UI.TextDim), UI.F(1.7f));
        else if (IconImage != null)
            g.DrawImage(IconImage, Rectangle.Round(iconBounds));
        else
        {
            UI.FillRound(g, UI.Mix(UI.Surface, UI.Accent, .22f), iconBounds, UI.Px(6));
            string letter = string.IsNullOrWhiteSpace(Text) ? "?" : Text.Substring(0, 1).ToUpperInvariant();
            UI.DrawText(g, letter, UI.Fnt(10f, true), selected ? UI.Accent : UI.TextDim,
                Rectangle.Round(iconBounds), TextFormatFlags.HorizontalCenter);
        }

        if (selected)
            UI.FillRound(g, UI.Accent, new RectangleF(UI.Px(8), Height - UI.Px(3), Width - UI.Px(16), UI.Px(2)), UI.Px(1));
        DrawFocus(g, bounds, UI.Px(7));
    }
}

internal sealed class ToggleSwitch : Surface
{
    bool on, busy, hot;
    public bool Checked { get => on; set { on = value; Invalidate(); } }
    public bool Busy { get => busy; set { busy = value; Cursor = busy ? Cursors.Default : Cursors.Hand; Invalidate(); } }

    /// <summary>The user asked for a new state. The owner decides whether to apply it by setting Checked.</summary>
    public event Action<bool>? UserToggled;

    public ToggleSwitch(string label)
    {
        Text = label; Cursor = Cursors.Hand; TabStop = true; KeyActivates = true;
        Height = UI.Px(34);
        Width = UI.TextWidth(label, Font) + UI.Px(14) + UI.Px(40);
    }

    protected override void OnClick(EventArgs e)
    {
        base.OnClick(e);
        if (!busy && Enabled) UserToggled?.Invoke(!on);
    }

    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hot = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hot = false; Invalidate(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; Smooth(g);
        g.Clear(Backdrop);
        int tw = UI.Px(40), th = UI.Px(22), knob = UI.Px(16), inset = UI.Px(3);
        var track = new RectangleF(Width - tw - 1, (Height - th) / 2f, tw, th);
        Color trackColor = on ? UI.Accent : Color.FromArgb(64, 67, 72);
        if (busy) trackColor = UI.Mix(Backdrop, trackColor, .55f);
        else if (hot && !on) trackColor = Color.FromArgb(78, 81, 87);
        UI.FillRound(g, trackColor, track, th / 2f);

        float kx = on ? track.Right - knob - inset : track.X + inset;
        using (var b = new SolidBrush(on ? UI.OnAccent : Color.FromArgb(214, 217, 221)))
            g.FillEllipse(b, kx, track.Y + (th - knob) / 2f, knob, knob);

        UI.DrawText(g, Text, Font, UI.Text, new Rectangle(0, 0, Width - tw - UI.Px(12), Height));
        DrawFocus(g, new RectangleF(0, 0, Width - 1, Height - 1), UI.F(8));
    }
}

internal enum BadgeState { Searching, Connected, Disconnected }

internal sealed class ConnectionBadge : Surface
{
    BadgeState state = BadgeState.Searching;
    public BadgeState State { get => state; set { state = value; Invalidate(); } }

    public ConnectionBadge(string text)
    {
        Font = UI.Fnt(9.5f);
        Text = text;
        Height = UI.Px(28);
        FitWidth();
    }

    void FitWidth() => Width = UI.Px(22) + UI.TextWidth(Text, Font) + UI.Px(4);

    protected override void OnTextChanged(EventArgs e) { base.OnTextChanged(e); FitWidth(); Invalidate(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; Smooth(g);
        g.Clear(Backdrop);
        Color dot = state switch { BadgeState.Connected => UI.Good, BadgeState.Disconnected => UI.Danger, _ => UI.TextFaint };
        float d = UI.F(8), cy = Height / 2f, cx = UI.F(5);
        if (state != BadgeState.Searching)
            using (var halo = new SolidBrush(Color.FromArgb(48, dot)))
                g.FillEllipse(halo, cx - d, cy - d, d * 2, d * 2);
        using (var b = new SolidBrush(dot)) g.FillEllipse(b, cx - d / 2, cy - d / 2, d, d);
        UI.DrawText(g, Text, Font, UI.TextDim, new Rectangle(UI.Px(22), 0, Width - UI.Px(22), Height));
    }
}

internal sealed class NavItem : Surface
{
    bool hot, selected;
    readonly Glyph glyph;
    public bool Selected { get => selected; set { selected = value; Invalidate(); } }

    public NavItem(string text, Glyph glyph)
    {
        this.glyph = glyph; Text = text;
        Font = UI.Fnt(10f, true); Cursor = Cursors.Hand; TabStop = true; KeyActivates = true;
        Height = UI.Px(42);
    }

    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hot = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hot = false; Invalidate(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; Smooth(g);
        g.Clear(Backdrop);
        var r = new RectangleF(.5f, .5f, Width - 1, Height - 1);
        if (selected) UI.FillRound(g, UI.Surface, r, UI.F(8));
        else if (hot) UI.FillRound(g, UI.Mix(UI.Bg, UI.Surface, .7f), r, UI.F(8));

        if (selected)
            UI.FillRound(g, UI.Accent, new RectangleF(UI.F(3), (Height - UI.F(18)) / 2f, UI.F(3), UI.F(18)), UI.F(1.5f));

        int icon = UI.Px(18);
        Icons.Draw(g, glyph, new RectangleF(UI.Px(18), (Height - icon) / 2f, icon, icon), selected ? UI.Accent : (hot ? UI.Text : UI.TextDim), UI.F(1.6f));
        UI.DrawText(g, Text, Font, selected || hot ? UI.Text : UI.TextDim, new Rectangle(UI.Px(48), 0, Width - UI.Px(56), Height));
        DrawFocus(g, r, UI.F(8));
    }
}

// ───────────────────────────── inputs ─────────────────────────────

internal sealed class TextField : Surface
{
    readonly TextBox box = new();
    readonly Glyph? icon;
    bool focused;

    public event EventHandler? ValueChanged;
    public event KeyEventHandler? InputKeyDown;

    public string Value { get => box.Text; set => box.Text = value; }
    public void FocusInput() => box.Focus();

    public TextField(Glyph? icon = null, string placeholder = "")
    {
        this.icon = icon;
        Height = UI.Px(40);
        box.BorderStyle = BorderStyle.None;
        box.BackColor = UI.Field;
        box.ForeColor = UI.Text;
        box.Font = UI.Fnt(10f);
#if !CHECK
        box.PlaceholderText = placeholder;
#endif
        box.GotFocus += (_, _) => { focused = true; Invalidate(); };
        box.LostFocus += (_, _) => { focused = false; Invalidate(); };
        box.TextChanged += (s, e) => ValueChanged?.Invoke(this, e);
        box.KeyDown += (s, e) => InputKeyDown?.Invoke(this, e);
        Controls.Add(box);
        LayoutBox();
    }

    void LayoutBox()
    {
        int left = UI.Px(icon.HasValue ? 38 : 14);
        box.Width = Math.Max(10, Width - left - UI.Px(14));
        box.Location = new Point(left, (Height - box.Height) / 2);
    }

    protected override void OnResize(EventArgs e) { base.OnResize(e); LayoutBox(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; Smooth(g);
        g.Clear(Backdrop);
        var r = new RectangleF(.5f, .5f, Width - 1, Height - 1);
        UI.FillRound(g, UI.Field, r, UI.F(8));
        UI.StrokeRound(g, focused ? UI.Accent : UI.Border, r, UI.F(8), focused ? UI.F(1.5f) : 1f);
        if (icon.HasValue)
        {
            int s = UI.Px(16);
            Icons.Draw(g, icon.Value, new RectangleF(UI.Px(13), (Height - s) / 2f, s, s), focused ? UI.Accent : UI.TextFaint, UI.F(1.5f));
        }
    }
}

internal sealed class Segmented : Surface
{
    string[] items = Array.Empty<string>();
    int selected, hot = -1;

    public event EventHandler? SelectedIndexChanged;

    public string[] Items { get => items; set { items = value; Invalidate(); } }

    public int SelectedIndex
    {
        get => selected;
        set { if (value == selected) return; selected = value; Invalidate(); SelectedIndexChanged?.Invoke(this, EventArgs.Empty); }
    }

    public Segmented() { Height = UI.Px(40); Cursor = Cursors.Hand; TabStop = true; Font = UI.Fnt(9.5f, true); }

    protected override bool IsInputKey(Keys keyData) => keyData == Keys.Left || keyData == Keys.Right || base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode == Keys.Left && selected > 0) { SelectedIndex = selected - 1; e.Handled = true; }
        else if (e.KeyCode == Keys.Right && selected < items.Length - 1) { SelectedIndex = selected + 1; e.Handled = true; }
    }

    int IndexAt(int x)
    {
        if (items.Length == 0) return -1;
        float inset = UI.F(3), w = (Width - inset * 2) / items.Length;
        int i = (int)((x - inset) / w);
        return i < 0 || i >= items.Length ? -1 : i;
    }

    protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); int i = IndexAt(e.X); if (i != hot) { hot = i; Invalidate(); } }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hot = -1; Invalidate(); }
    protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); int i = IndexAt(e.X); if (i >= 0) { SelectedIndex = i; Focus(); } }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; Smooth(g);
        g.Clear(Backdrop);
        var outer = new RectangleF(.5f, .5f, Width - 1, Height - 1);
        UI.FillRound(g, UI.Field, outer, UI.F(8));
        UI.StrokeRound(g, UI.Border, outer, UI.F(8));
        if (items.Length == 0) return;

        float inset = UI.F(3), segW = (Width - inset * 2) / items.Length;
        for (int i = 0; i < items.Length; i++)
        {
            var seg = new RectangleF(inset + i * segW, inset, segW, Height - inset * 2);
            bool sel = i == selected, over = i == hot;
            if (sel)
            {
                UI.FillRound(g, UI.Mix(UI.Field, UI.Accent, .16f), seg, UI.F(6));
                UI.StrokeRound(g, Color.FromArgb(120, UI.Accent), new RectangleF(seg.X + .5f, seg.Y + .5f, seg.Width - 1, seg.Height - 1), UI.F(6));
            }
            else if (over) UI.FillRound(g, UI.SurfaceHover, seg, UI.F(6));
            UI.DrawText(g, items[i], Font, sel ? UI.Accent : (over ? UI.Text : UI.TextDim), Rectangle.Round(seg), TextFormatFlags.HorizontalCenter);
        }
        DrawFocus(g, outer, UI.F(8));
    }
}

internal sealed class RangeSlider : Surface
{
    int value = 50;
    bool dragging;

    public event EventHandler? ValueChanged;

    public int Value
    {
        get => value;
        set
        {
            int next = UI.Clamp(value, 0, 100);
            if (next == this.value) return;
            this.value = next;
            Invalidate();
            ValueChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public RangeSlider()
    {
        Height = UI.Px(32);
        Cursor = Cursors.Hand;
        TabStop = true;
    }

    protected override bool IsInputKey(Keys keyData) => keyData == Keys.Left || keyData == Keys.Right || base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode == Keys.Left) { Value--; e.Handled = true; }
        else if (e.KeyCode == Keys.Right) { Value++; e.Handled = true; }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        dragging = true;
        Focus();
        SetValueFromX(e.X);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (dragging) SetValueFromX(e.X);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button == MouseButtons.Left) dragging = false;
    }

    void SetValueFromX(int x)
    {
        int inset = UI.Px(8);
        Value = (int)Math.Round(UI.Clamp((x - inset) / (float)Math.Max(1, Width - 2 * inset), 0f, 1f) * 100);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        Smooth(g);
        g.Clear(Backdrop);

        float inset = UI.F(8), cy = Height / 2f, radius = UI.F(7);
        float x = inset + (Width - 2 * inset) * value / 100f;
        using (var track = new Pen(UI.BorderStrong, UI.F(4)))
        {
            track.StartCap = track.EndCap = LineCap.Round;
            g.DrawLine(track, inset, cy, Width - inset, cy);
        }
        using (var track = new Pen(UI.Accent, UI.F(4)))
        {
            track.StartCap = track.EndCap = LineCap.Round;
            g.DrawLine(track, inset, cy, x, cy);
        }
        using (var fill = new SolidBrush(Backdrop)) g.FillEllipse(fill, x - radius, cy - radius, radius * 2, radius * 2);
        using (var fill = new SolidBrush(UI.Accent)) g.FillEllipse(fill, x - radius, cy - radius, radius * 2, radius * 2);
        using (var inner = new SolidBrush(Backdrop)) g.FillEllipse(inner, x - UI.F(3), cy - UI.F(3), UI.F(6), UI.F(6));
        DrawFocus(g, new RectangleF(0, 0, Width - 1, Height - 1), UI.F(6));
    }
}

// ───────────────────────────── list ─────────────────────────────

internal enum RowKind { Header, Item }

internal sealed class ListRow
{
    public RowKind Kind;
    public string Title = "";
    public string? Subtitle;
    public bool Selected;
    public bool Deletable;
    public object? Tag;
}

/// <summary>Scrolling list with section headers and a slim dark scrollbar (no native white scrollbars).</summary>
internal sealed class ItemList : Surface
{
    readonly List<ListRow> rows = new();
    int[] tops = Array.Empty<int>();
    int[] heights = Array.Empty<int>();
    int contentH, scroll, hot = -1, dragGrab;
    bool deleteHot, dragging, barHot, ensureSelected;

    public string EmptyText { get; set; } = "Nothing here.";
    public event Action<ListRow>? RowClicked;
    public event Action<ListRow>? DeleteClicked;

    public ItemList() { BackColor = UI.Surface; }

    int MaxScroll => Math.Max(0, contentH - Height);

    public void SetRows(IEnumerable<ListRow> items, bool keepScroll = false)
    {
        rows.Clear();
        rows.AddRange(items);
        tops = new int[rows.Count];
        heights = new int[rows.Count];
        int y = UI.Px(4);
        for (int i = 0; i < rows.Count; i++)
        {
            heights[i] = rows[i].Kind == RowKind.Header ? UI.Px(40) : rows[i].Subtitle != null ? UI.Px(56) : UI.Px(44);
            tops[i] = y;
            y += heights[i];
        }
        contentH = y + UI.Px(6);
        if (!keepScroll) scroll = 0;
        scroll = UI.Clamp(scroll, 0, MaxScroll);
        hot = -1;
        Invalidate();
    }

    /// <summary>Centres the selected row the next time the list is painted (height is only known then).</summary>
    public void ScrollToSelected() { ensureSelected = true; Invalidate(); }

    protected override void OnResize(EventArgs e) { base.OnResize(e); scroll = UI.Clamp(scroll, 0, MaxScroll); }

    int Gutter => MaxScroll > 0 ? UI.Px(12) : UI.Px(4);

    Rectangle Thumb()
    {
        if (MaxScroll <= 0) return Rectangle.Empty;
        int track = Height - UI.Px(8);
        int th = Math.Max(UI.Px(32), (int)((long)track * Height / contentH));
        int y = UI.Px(4) + (int)((long)(track - th) * scroll / MaxScroll);
        return new Rectangle(Width - UI.Px(8), y, UI.Px(4), th);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; Smooth(g);
        g.Clear(BackColor);

        if (ensureSelected)
        {
            ensureSelected = false;
            for (int i = 0; i < rows.Count; i++)
                if (rows[i].Selected) { scroll = UI.Clamp(tops[i] - (Height - heights[i]) / 2, 0, MaxScroll); break; }
        }

        if (rows.Count == 0)
        {
            UI.DrawText(g, EmptyText, UI.Fnt(9.5f), UI.TextFaint, new Rectangle(0, 0, Width, Height), TextFormatFlags.HorizontalCenter);
            return;
        }

        int gutter = Gutter;
        for (int i = 0; i < rows.Count; i++)
        {
            int top = tops[i] - scroll, h = heights[i];
            if (top + h < 0 || top > Height) continue;
            var row = rows[i];

            if (row.Kind == RowKind.Header)
            {
                UI.DrawText(g, row.Title.ToUpperInvariant(), UI.Fnt(8f, true), UI.TextFaint,
                    new Rectangle(UI.Px(16), top + UI.Px(10), Width - UI.Px(32), h - UI.Px(12)));
                continue;
            }

            var rr = new RectangleF(UI.Px(4), top + 1, Width - UI.Px(4) - gutter, h - 2);
            bool over = i == hot;
            if (row.Selected)
            {
                UI.FillRound(g, UI.Mix(BackColor, UI.Accent, .12f), rr, UI.F(8));
                UI.StrokeRound(g, Color.FromArgb(110, UI.Accent), new RectangleF(rr.X + .5f, rr.Y + .5f, rr.Width - 1, rr.Height - 1), UI.F(8));
            }
            else if (over) UI.FillRound(g, UI.SurfaceHover, rr, UI.F(8));

            int left = (int)rr.X + UI.Px(14);
            int reserve = row.Selected ? UI.Px(26) : (row.Deletable && over ? UI.Px(64) : 0);
            int width = Math.Max(0, (int)rr.Width - UI.Px(28) - reserve);
            if (row.Subtitle != null)
            {
                UI.DrawText(g, row.Title, UI.Fnt(10f, true), UI.Text, new Rectangle(left, (int)rr.Y + UI.Px(8), width, UI.Px(20)));
                UI.DrawText(g, row.Subtitle, UI.Fnt(8.75f), UI.TextDim, new Rectangle(left, (int)rr.Y + UI.Px(28), width, UI.Px(18)));
            }
            else UI.DrawText(g, row.Title, UI.Fnt(10f, true), UI.Text, new Rectangle(left, (int)rr.Y, width, (int)rr.Height));

            if (row.Selected)
            {
                int s = UI.Px(16);
                Icons.Draw(g, Glyph.Check, new RectangleF(rr.Right - UI.Px(14) - s, rr.Y + (rr.Height - s) / 2f, s, s), UI.Accent, UI.F(1.8f));
            }
            else if (row.Deletable && over)
            {
                UI.DrawText(g, "Delete", UI.Fnt(9f, true), deleteHot ? UI.Danger : UI.TextDim,
                    new Rectangle((int)rr.Right - UI.Px(14) - UI.Px(50), (int)rr.Y, UI.Px(50), (int)rr.Height), TextFormatFlags.Right);
            }
        }

        var thumb = Thumb();
        if (!thumb.IsEmpty)
            UI.FillRound(g, Color.FromArgb(dragging || barHot ? 120 : 60, 255, 255, 255), thumb, thumb.Width / 2f);
    }

    int RowAt(int y)
    {
        int content = y + scroll;
        for (int i = 0; i < rows.Count; i++)
            if (content >= tops[i] && content < tops[i] + heights[i]) return i;
        return -1;
    }

    void UpdateHot(Point p)
    {
        int i = RowAt(p.Y);
        if (i >= 0 && rows[i].Kind != RowKind.Item) i = -1;
        bool del = i >= 0 && rows[i].Deletable && p.X >= Width - Gutter - UI.Px(4) - UI.Px(84);
        bool bar = !Thumb().IsEmpty && p.X >= Width - UI.Px(14);
        if (i != hot || del != deleteHot || bar != barHot)
        {
            hot = i; deleteHot = del; barHot = bar;
            Cursor = i >= 0 ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (dragging)
        {
            int track = Height - UI.Px(8), th = Thumb().Height;
            float t = (e.Y - dragGrab - UI.Px(4)) / (float)Math.Max(1, track - th);
            scroll = (int)(UI.Clamp(t, 0f, 1f) * MaxScroll);
            Invalidate();
            return;
        }
        UpdateHot(e.Location);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        var thumb = Thumb();
        if (e.Button == MouseButtons.Left && !thumb.IsEmpty && e.X >= Width - UI.Px(14) && e.Y >= thumb.Y && e.Y <= thumb.Bottom)
        {
            dragging = true;
            dragGrab = e.Y - thumb.Y;
        }
    }

    protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); dragging = false; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hot = -1; deleteHot = barHot = false; Invalidate(); }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        scroll = UI.Clamp(scroll - e.Delta * UI.Px(56) / 120, 0, MaxScroll);
        UpdateHot(PointToClient(Cursor.Position));
        Invalidate();
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        if (e.Button != MouseButtons.Left || hot < 0 || e.X >= Width - UI.Px(14) && MaxScroll > 0) return;
        var row = rows[hot];
        if (deleteHot) DeleteClicked?.Invoke(row);
        else RowClicked?.Invoke(row);
    }
}

// ───────────────────────────── app picker ─────────────────────────────

internal enum AppRowKind { Header, App }

internal sealed class AppRow
{
    public AppRowKind Kind;
    public string Title = "";
    public string Key = "";
    public string? Tag;
    public Color? TagColor;
    public Bitmap? Icon;
    public bool Checked;
    public AppProfileActivationCondition ActivationCondition;
    public int Count;
}

/// <summary>
/// Owner-drawn app checklist with per-profile activation choices under category headers.
/// </summary>
internal sealed class AppList : Surface
{
    readonly List<AppRow> rows = new();
    int[] tops = Array.Empty<int>();
    int[] heights = Array.Empty<int>();
    int contentH, scroll, hot = -1, cursor = -1, dragGrab;
    bool dragging, barHot;

    public string EmptyText { get; set; } = "No applications were found.";
    public event Action<AppRow>? Toggled;
    public event Action<AppRow>? ActivationChanged;

    public AppList() { BackColor = UI.Surface; TabStop = true; }

    int MaxScroll => Math.Max(0, contentH - Height);
    int Gutter => MaxScroll > 0 ? UI.Px(12) : UI.Px(4);

    public void SetRows(IEnumerable<AppRow> items, bool keepScroll = false)
    {
        rows.Clear();
        rows.AddRange(items);
        tops = new int[rows.Count];
        heights = new int[rows.Count];
        int y = UI.Px(4);
        for (int i = 0; i < rows.Count; i++)
        {
            heights[i] = rows[i].Kind == AppRowKind.Header ? UI.Px(40) : UI.Px(64);
            tops[i] = y;
            y += heights[i];
        }
        contentH = y + UI.Px(6);
        if (!keepScroll) scroll = 0;
        scroll = UI.Clamp(scroll, 0, MaxScroll);
        hot = -1;
        cursor = -1;
        Invalidate();
    }

    protected override void OnResize(EventArgs e) { base.OnResize(e); scroll = UI.Clamp(scroll, 0, MaxScroll); }

    Rectangle Thumb()
    {
        if (MaxScroll <= 0) return Rectangle.Empty;
        int track = Height - UI.Px(8);
        int th = Math.Max(UI.Px(32), (int)((long)track * Height / contentH));
        int y = UI.Px(4) + (int)((long)(track - th) * scroll / MaxScroll);
        return new Rectangle(Width - UI.Px(8), y, UI.Px(4), th);
    }

    static void DrawFallbackIcon(Graphics g, string name, Rectangle r)
    {
        UI.FillRound(g, UI.Mix(UI.Surface, UI.Accent, .22f), r, UI.F(6));
        string letter = string.IsNullOrWhiteSpace(name) ? "?" : name.Substring(0, 1).ToUpperInvariant();
        UI.DrawText(g, letter, UI.Fnt(10f, true), UI.Accent, r, TextFormatFlags.HorizontalCenter);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; Smooth(g);
        g.Clear(BackColor);

        if (rows.Count == 0)
        {
            UI.DrawText(g, EmptyText, UI.Fnt(9.5f), UI.TextFaint,
                new Rectangle(UI.Px(16), 0, Width - UI.Px(32), Height), TextFormatFlags.HorizontalCenter);
            return;
        }

        int gutter = Gutter;
        for (int i = 0; i < rows.Count; i++)
        {
            int top = tops[i] - scroll, h = heights[i];
            if (top + h < 0 || top > Height) continue;
            var row = rows[i];

            if (row.Kind == AppRowKind.Header)
            {
                var hf = UI.Fnt(8f, true);
                string title = row.Title.ToUpperInvariant();
                var hr = new Rectangle(UI.Px(16), top + UI.Px(12), Width - UI.Px(32), h - UI.Px(14));
                UI.DrawText(g, title, hf, UI.TextFaint, hr);
                UI.DrawText(g, row.Count.ToString(), hf, UI.BorderStrong,
                    new Rectangle(hr.X + UI.TextWidth(title, hf) + UI.Px(8), hr.Y, UI.Px(40), hr.Height));
                continue;
            }

            var rr = new RectangleF(UI.Px(4), top + 1, Width - UI.Px(4) - gutter, h - 2);
            bool over = i == hot;
            if (row.Checked) UI.FillRound(g, UI.Mix(BackColor, UI.Accent, .10f), rr, UI.F(8));
            else if (over) UI.FillRound(g, UI.SurfaceHover, rr, UI.F(8));
            if (i == cursor && Focused && ShowFocusCues)
                UI.StrokeRound(g, UI.Accent, new RectangleF(rr.X + 1, rr.Y + 1, rr.Width - 2, rr.Height - 2), UI.F(8), UI.F(1.5f));

            int iconSize = UI.Px(26);
            var iconRect = new Rectangle((int)rr.X + UI.Px(12), (int)(rr.Y + (rr.Height - iconSize) / 2f), iconSize, iconSize);
            bool drewIcon = false;
            if (row.Icon != null)
            {
                try
                {
                    var oldMode = g.InterpolationMode;
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.DrawImage(row.Icon, iconRect);
                    g.InterpolationMode = oldMode;
                    drewIcon = true;
                }
                catch (ArgumentException) { }       // bitmap disposed by a rescan while this row was still on screen
                catch (InvalidOperationException) { }
            }
            if (!drewIcon) DrawFallbackIcon(g, row.Title, iconRect);

            int boxSize = UI.Px(20);
            var box = new RectangleF(rr.Right - UI.Px(14) - boxSize, rr.Y + UI.Px(7), boxSize, boxSize);
            if (row.Checked)
            {
                UI.FillRound(g, UI.Accent, box, UI.F(6));
                Icons.Draw(g, Glyph.Check, RectangleF.Inflate(box, -box.Width * .16f, -box.Height * .16f), UI.OnAccent, UI.F(1.9f));
            }
            else
            {
                UI.FillRound(g, UI.Field, box, UI.F(6));
                UI.StrokeRound(g, over ? UI.TextDim : UI.BorderStrong,
                    new RectangleF(box.X + .5f, box.Y + .5f, box.Width - 1, box.Height - 1), UI.F(6), UI.F(1.25f));
            }

            int textLeft = iconRect.Right + UI.Px(12);
            RectangleF activation = ActivationBounds(rr);
            int titleRight = (int)box.X - UI.Px(8);
            UI.DrawText(g, row.Title, UI.Fnt(10f), UI.Text,
                new Rectangle(textLeft, (int)rr.Y + UI.Px(4), Math.Max(0, titleRight - textLeft), UI.Px(20)));
            if (row.Tag != null)
            {
                var tf = UI.Fnt(8.75f);
                int textRight = (int)(row.Checked ? activation.Left : box.X) - UI.Px(8);
                int tw = Math.Min(UI.TextWidth(row.Tag, tf), Math.Max(0, textRight - textLeft));
                UI.DrawText(g, row.Tag, tf, row.TagColor ?? UI.TextFaint,
                    new Rectangle(textLeft, (int)rr.Y + UI.Px(34), tw, UI.Px(18)));
            }
            if (row.Checked) DrawActivationSelector(g, activation, row.ActivationCondition);
        }

        var thumb = Thumb();
        if (!thumb.IsEmpty)
            UI.FillRound(g, Color.FromArgb(dragging || barHot ? 120 : 60, 255, 255, 255), thumb, thumb.Width / 2f);
    }

    int RowAt(int y)
    {
        int content = y + scroll;
        for (int i = 0; i < rows.Count; i++)
            if (content >= tops[i] && content < tops[i] + heights[i]) return i;
        return -1;
    }

    RectangleF ActivationBounds(RectangleF row)
    {
        int boxSize = UI.Px(20);
        float width = UI.Px(132);
        return new RectangleF(
            row.Right - UI.Px(14) - boxSize - UI.Px(8) - width,
            row.Bottom - UI.Px(29),
            width,
            UI.Px(24));
    }

    static void DrawActivationSelector(Graphics g, RectangleF bounds, AppProfileActivationCondition condition)
    {
        UI.FillRound(g, UI.Field, bounds, UI.F(6));
        UI.StrokeRound(g, UI.Border, bounds, UI.F(6));
        float half = bounds.Width / 2f;
        var focused = new RectangleF(bounds.X + UI.F(2), bounds.Y + UI.F(2), half - UI.F(2), bounds.Height - UI.F(4));
        var open = new RectangleF(bounds.X + half, bounds.Y + UI.F(2), half - UI.F(2), bounds.Height - UI.F(4));
        bool whileRunning = condition == AppProfileActivationCondition.WhileRunning;
        var selected = whileRunning ? open : focused;
        UI.FillRound(g, UI.Mix(UI.Field, UI.Accent, .18f), selected, UI.F(4));
        UI.DrawText(g, "Focused", UI.Fnt(7.5f, !whileRunning), whileRunning ? UI.TextDim : UI.Accent,
            Rectangle.Round(focused), TextFormatFlags.HorizontalCenter);
        UI.DrawText(g, "While open", UI.Fnt(7.5f, whileRunning), whileRunning ? UI.Accent : UI.TextDim,
            Rectangle.Round(open), TextFormatFlags.HorizontalCenter);
    }

    void UpdateHot(Point p)
    {
        int i = RowAt(p.Y);
        if (i >= 0 && rows[i].Kind != AppRowKind.App) i = -1;
        bool bar = !Thumb().IsEmpty && p.X >= Width - UI.Px(14);
        if (i != hot || bar != barHot)
        {
            hot = i; barHot = bar;
            Cursor = i >= 0 && !bar ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (dragging)
        {
            int track = Height - UI.Px(8), th = Thumb().Height;
            float t = (e.Y - dragGrab - UI.Px(4)) / (float)Math.Max(1, track - th);
            scroll = (int)(UI.Clamp(t, 0f, 1f) * MaxScroll);
            Invalidate();
            return;
        }
        UpdateHot(e.Location);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (!Focused) Focus();
        var thumb = Thumb();
        if (e.Button == MouseButtons.Left && !thumb.IsEmpty && e.X >= Width - UI.Px(14) && e.Y >= thumb.Y && e.Y <= thumb.Bottom)
        {
            dragging = true;
            dragGrab = e.Y - thumb.Y;
        }
    }

    protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); dragging = false; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hot = -1; barHot = false; Invalidate(); }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        scroll = UI.Clamp(scroll - e.Delta * UI.Px(56) / 120, 0, MaxScroll);
        UpdateHot(PointToClient(Cursor.Position));
        Invalidate();
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        if (e.Button != MouseButtons.Left || hot < 0 || (e.X >= Width - UI.Px(14) && MaxScroll > 0)) return;
        cursor = hot;
        var row = rows[hot];
        var bounds = new RectangleF(UI.Px(4), tops[hot] - scroll + 1,
            Width - UI.Px(4) - Gutter, heights[hot] - 2);
        var activation = ActivationBounds(bounds);
        if (row.Checked && activation.Contains(e.Location))
        {
            var condition = e.X < activation.Left + activation.Width / 2f
                ? AppProfileActivationCondition.Focused
                : AppProfileActivationCondition.WhileRunning;
            if (condition != row.ActivationCondition)
            {
                row.ActivationCondition = condition;
                ActivationChanged?.Invoke(row);
            }
            Invalidate();
            return;
        }
        Toggle(hot);
    }

    void Toggle(int index)
    {
        if (index < 0 || index >= rows.Count || rows[index].Kind != AppRowKind.App) return;
        rows[index].Checked = !rows[index].Checked;
        Toggled?.Invoke(rows[index]);
        Invalidate();
    }

    // ── keyboard ──

    protected override bool IsInputKey(Keys keyData) =>
        keyData is Keys.Up or Keys.Down or Keys.Left or Keys.Right or Keys.PageUp or Keys.PageDown or Keys.Home or Keys.End || base.IsInputKey(keyData);

    protected override void OnGotFocus(EventArgs e)
    {
        base.OnGotFocus(e);
        if (cursor < 0) Move(1);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        switch (e.KeyCode)
        {
            case Keys.Left:
            case Keys.Right:
                if (cursor >= 0 && rows[cursor].Checked)
                {
                    rows[cursor].ActivationCondition = e.KeyCode == Keys.Right
                        ? AppProfileActivationCondition.WhileRunning
                        : AppProfileActivationCondition.Focused;
                    ActivationChanged?.Invoke(rows[cursor]);
                    Invalidate();
                    e.Handled = true;
                }
                break;
            case Keys.Up: Move(-1); e.Handled = true; break;
            case Keys.Down: Move(1); e.Handled = true; break;
            case Keys.PageUp: Move(-8); e.Handled = true; break;
            case Keys.PageDown: Move(8); e.Handled = true; break;
            case Keys.Home: cursor = -1; Move(1); e.Handled = true; break;
            case Keys.End: cursor = rows.Count; Move(-1); e.Handled = true; break;
            case Keys.Space:
            case Keys.Enter:
                Toggle(cursor); e.Handled = true; break;
        }
    }

    /// <summary>Moves the keyboard cursor by <paramref name="delta"/> app rows, skipping category headers.</summary>
    void Move(int delta)
    {
        if (rows.Count == 0) return;
        int step = Math.Sign(delta), remaining = Math.Abs(delta), i = cursor, landed = -1;
        while (remaining > 0)
        {
            int n = i + step;
            while (n >= 0 && n < rows.Count && rows[n].Kind != AppRowKind.App) n += step;
            if (n < 0 || n >= rows.Count) break;
            i = n; landed = n; remaining--;
        }
        if (landed < 0) return;
        cursor = landed;
        EnsureVisible(landed);
        Invalidate();
    }

    void EnsureVisible(int index)
    {
        int want = index > 0 && rows[index - 1].Kind == AppRowKind.Header ? tops[index - 1] : tops[index];
        int bottom = tops[index] + heights[index];
        if (want < scroll) scroll = Math.Max(0, want);
        else if (bottom > scroll + Height) scroll = Math.Min(MaxScroll, bottom - Height + UI.Px(6));
    }
}

/// <summary>
/// WinForms only sends the wheel to the focused control. This forwards it to whichever list is under the
/// cursor, so scrolling works without stealing focus from the search box.
/// </summary>
internal sealed class WheelRedirector : IMessageFilter
{
    const int WM_MOUSEWHEEL = 0x020A;
    [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(Point p);
    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    public bool PreFilterMessage(ref Message m)
    {
        if (m.Msg != WM_MOUSEWHEEL) return false;
        IntPtr target = WindowFromPoint(Cursor.Position);
        if (target == IntPtr.Zero || target == m.HWnd) return false;
        if (Control.FromHandle(target) is not (ItemList or AppList)) return false;
        SendMessage(target, m.Msg, m.WParam, m.LParam);
        return true;
    }
}

// ───────────────────────────── mouse diagram ─────────────────────────────

/// <summary>The MX Ergo with its controls arranged around the mouse in functional groups.</summary>
internal sealed class MouseView : Surface
{
    const float ImgW = 742f, ImgH = 960f;
    const float MouseWidthMm = 99.8f, MouseHeightMm = 132.5f;
    static readonly Color TiltAccent = Color.FromArgb(76, 190, 238);

    sealed record Spot(string Name, float X, float Y, string Group, PointF[]? Outline = null);

    // Button positions are in front.png's 742 x 960 pixel space.
    static readonly Spot[] Spots =
    {
        new("Forward",          200, 110, "Nav buttons", new[]
        {
            new PointF(212.12f, 155.75f), new PointF(206.62f, 155.75f), new PointF(202.38f, 155),
            new PointF(197.38f, 153), new PointF(194.38f, 151), new PointF(192, 148.62f),
            new PointF(189.75f, 145.88f), new PointF(187.5f, 141.62f), new PointF(186, 135.88f),
            new PointF(185.75f, 130.38f), new PointF(185.75f, 89.88f), new PointF(187, 83.12f),
            new PointF(189, 79.12f), new PointF(191, 76.12f), new PointF(195.12f, 72.25f),
            new PointF(198.88f, 70), new PointF(202.88f, 68.5f), new PointF(207.38f, 67.5f),
            new PointF(213.38f, 67.25f), new PointF(214, 68.88f), new PointF(213.5f, 104.62f),
            new PointF(214.5f, 154.12f), new PointF(213.88f, 155.5f)
        }),
        new("Back",             200, 229, "Nav buttons", new[]
        {
            new PointF(214.88f, 277), new PointF(209.88f, 276.75f), new PointF(207.12f, 276),
            new PointF(202.12f, 273.5f), new PointF(198.88f, 270.75f), new PointF(196, 267.38f),
            new PointF(194.25f, 264.62f), new PointF(192.5f, 260.38f), new PointF(191.5f, 255.62f),
            new PointF(190.75f, 243.12f), new PointF(189.5f, 209.12f), new PointF(189.75f, 199.88f),
            new PointF(190.5f, 196.38f), new PointF(193, 190.88f), new PointF(195, 188.12f),
            new PointF(198.88f, 184.25f), new PointF(202.12f, 182.25f), new PointF(206.88f, 180.75f),
            new PointF(213.12f, 180.25f), new PointF(214.38f, 179.75f), new PointF(215.5f, 179.88f),
            new PointF(216.25f, 182.38f), new PointF(217.5f, 226.62f), new PointF(219.75f, 269.38f),
            new PointF(219.75f, 274.38f), new PointF(219, 276.12f), new PointF(218.62f, 276.5f),
            new PointF(215.62f, 276.5f)
        }),
        new("Precision Mode",   179, 535, "Precision mode"),
        new("Left click",       292, 190, "Click buttons", new[]
        {
            new PointF(365.62f, 414.25f), new PointF(358.88f, 412.5f), new PointF(346.12f, 408.25f),
            new PointF(309.88f, 395.5f), new PointF(278.88f, 385.25f), new PointF(250.62f, 374.5f),
            new PointF(242.12f, 369.75f), new PointF(239.12f, 367.5f), new PointF(234, 362.38f),
            new PointF(230, 357.12f), new PointF(226, 349.12f), new PointF(223.5f, 340.38f),
            new PointF(222.25f, 330.38f), new PointF(220.5f, 299.38f), new PointF(220, 281.62f),
            new PointF(219.75f, 278.88f), new PointF(218.75f, 276.38f), new PointF(219.75f, 274.38f),
            new PointF(219.75f, 269.38f), new PointF(217.5f, 226.62f), new PointF(216.25f, 182.38f),
            new PointF(215.5f, 180.38f), new PointF(215.75f, 177.88f), new PointF(215, 161.88f),
            new PointF(214.75f, 158.12f), new PointF(214, 155.88f), new PointF(214.5f, 154.12f),
            new PointF(214.5f, 149.12f), new PointF(213.5f, 104.62f), new PointF(214, 68.88f),
            new PointF(213.5f, 67.12f), new PointF(214, 63.38f), new PointF(214.5f, 36.12f),
            new PointF(215.5f, 34.88f), new PointF(215.5f, 31.62f), new PointF(216.12f, 31),
            new PointF(229.12f, 25.75f), new PointF(243.62f, 21.25f), new PointF(252.12f, 19.25f),
            new PointF(253.38f, 18.5f), new PointF(285.88f, 11), new PointF(309.38f, 7),
            new PointF(322.62f, 5.25f), new PointF(330.12f, 4.75f), new PointF(333.62f, 4),
            new PointF(336.88f, 4), new PointF(342.62f, 3), new PointF(371.88f, 1),
            new PointF(392.38f, 1), new PointF(393.25f, 1.88f), new PointF(393, 9.62f),
            new PointF(393.88f, 10.5f), new PointF(395.5f, 11.12f), new PointF(395.5f, 113.88f),
            new PointF(391.12f, 114), new PointF(385.62f, 115.25f), new PointF(379.62f, 118),
            new PointF(377.38f, 119.5f), new PointF(373.25f, 123.12f), new PointF(370.25f, 126.88f),
            new PointF(367.5f, 131.88f), new PointF(366.25f, 135.38f), new PointF(365.25f, 140.62f),
            new PointF(365.25f, 225.88f), new PointF(366.25f, 231.12f), new PointF(367.5f, 234.62f),
            new PointF(370.75f, 240.38f), new PointF(374.62f, 244.75f), new PointF(379.62f, 248.5f),
            new PointF(384.88f, 251), new PointF(389.62f, 252.25f), new PointF(395.5f, 252.88f),
            new PointF(395.5f, 285.62f), new PointF(396, 287.12f), new PointF(395.38f, 287.75f),
            new PointF(391.88f, 287.75f), new PointF(385.62f, 289.5f), new PointF(381.12f, 291.75f),
            new PointF(378.12f, 294), new PointF(374.5f, 297.62f), new PointF(372.25f, 300.62f),
            new PointF(370.5f, 303.62f), new PointF(368, 309.88f), new PointF(367, 316.38f),
            new PointF(367.25f, 409.62f), new PointF(366.5f, 413.12f)
        }),
        new("Middle button",    395, 183, "Click buttons"),
        new("Right click",      494, 190, "Click buttons", new[]
        {
            new PointF(429.12f, 421.5f), new PointF(425.38f, 421), new PointF(424.5f, 417.38f),
            new PointF(425, 397.12f), new PointF(425.25f, 317.62f), new PointF(424.25f, 308.88f),
            new PointF(421.5f, 301.62f), new PointF(419.25f, 298.38f), new PointF(415.38f, 294.5f),
            new PointF(411.62f, 291.75f), new PointF(406.88f, 289.5f), new PointF(401.88f, 288),
            new PointF(396.12f, 287.25f), new PointF(395.5f, 285.62f), new PointF(395.5f, 252.62f),
            new PointF(400.12f, 252.25f), new PointF(404.88f, 251), new PointF(408.88f, 249.25f),
            new PointF(414.88f, 245), new PointF(418.25f, 241.38f), new PointF(420.5f, 238.12f),
            new PointF(423, 232.62f), new PointF(424.5f, 226.12f), new PointF(424.5f, 140.38f),
            new PointF(423.75f, 136.12f), new PointF(420.5f, 128.38f), new PointF(417, 123.62f),
            new PointF(413.38f, 120.25f), new PointF(408.38f, 117), new PointF(404.88f, 115.5f),
            new PointF(400.12f, 114.25f), new PointF(395.5f, 113.88f), new PointF(395.5f, 11.12f),
            new PointF(396.75f, 10.38f), new PointF(396.75f, 3.12f), new PointF(397.88f, 2.25f),
            new PointF(399.12f, 2), new PointF(401.38f, 2.25f), new PointF(402.38f, 3),
            new PointF(408.12f, 4.25f), new PointF(425.88f, 11), new PointF(457.62f, 25.25f),
            new PointF(475.38f, 34.25f), new PointF(486.88f, 40.5f), new PointF(499.88f, 48.5f),
            new PointF(504.12f, 50.5f), new PointF(507.62f, 53), new PointF(512.88f, 55.5f),
            new PointF(517.88f, 59.5f), new PointF(533.88f, 69.75f), new PointF(537.62f, 72.75f),
            new PointF(539.38f, 73.5f), new PointF(541.62f, 75.5f), new PointF(556.88f, 85.75f),
            new PointF(558.75f, 88.62f), new PointF(559, 93.38f), new PointF(559.88f, 94.25f),
            new PointF(560.62f, 94), new PointF(561, 94.62f), new PointF(564, 117.88f),
            new PointF(564.5f, 126.88f), new PointF(565, 128.88f), new PointF(565.5f, 137.12f),
            new PointF(566, 138.38f), new PointF(566, 142.12f), new PointF(568.5f, 166.88f),
            new PointF(570.25f, 193.88f), new PointF(571.75f, 227.88f), new PointF(571.75f, 298.12f),
            new PointF(570.25f, 329.88f), new PointF(569.75f, 332.38f), new PointF(569.75f, 337.88f),
            new PointF(567.5f, 366.12f), new PointF(565, 381.38f), new PointF(563.5f, 386.88f),
            new PointF(561.75f, 390.88f), new PointF(557.75f, 396.62f), new PointF(552.12f, 402),
            new PointF(546.12f, 405.75f), new PointF(536.88f, 409), new PointF(501.88f, 413.75f)
        }),
        new("Scroll up",        395, 145, "Vertical scroll"),
        new("Scroll down",      395, 220, "Vertical scroll"),
        new("Wheel tilt left",  338, 173, "Scroll tilt", new[]
        {
            new PointF(324, 162), new PointF(324.26f, 159.05f), new PointF(325.03f, 156.19f),
            new PointF(326.28f, 153.5f), new PointF(327.98f, 151.07f), new PointF(330.07f, 148.98f),
            new PointF(332.5f, 147.28f), new PointF(335.19f, 146.03f), new PointF(338.05f, 145.26f),
            new PointF(341, 145), new PointF(343.95f, 145.26f), new PointF(346.81f, 146.03f),
            new PointF(349.5f, 147.28f), new PointF(351.93f, 148.98f), new PointF(354.02f, 151.07f),
            new PointF(355.72f, 153.5f), new PointF(356.97f, 156.19f), new PointF(357.74f, 159.05f),
            new PointF(358, 162), new PointF(358, 190), new PointF(357.74f, 192.95f),
            new PointF(356.97f, 195.81f), new PointF(355.72f, 198.5f), new PointF(354.02f, 200.93f),
            new PointF(351.93f, 203.02f), new PointF(349.5f, 204.72f), new PointF(346.81f, 205.97f),
            new PointF(343.95f, 206.74f), new PointF(341, 207), new PointF(338.05f, 206.74f),
            new PointF(335.19f, 205.97f), new PointF(332.5f, 204.72f), new PointF(330.07f, 203.02f),
            new PointF(327.98f, 200.93f), new PointF(326.28f, 198.5f), new PointF(325.03f, 195.81f),
            new PointF(324.26f, 192.95f), new PointF(324, 190)
        }),
        new("Wheel tilt right", 442, 173, "Scroll tilt", new[]
        {
            new PointF(432.5f, 166.5f), new PointF(432.76f, 163.55f), new PointF(433.53f, 160.69f),
            new PointF(434.78f, 158), new PointF(436.48f, 155.57f), new PointF(438.57f, 153.48f),
            new PointF(441, 151.78f), new PointF(443.69f, 150.53f), new PointF(446.55f, 149.76f),
            new PointF(449.5f, 149.5f), new PointF(452.45f, 149.76f), new PointF(455.31f, 150.53f),
            new PointF(458, 151.78f), new PointF(460.43f, 153.48f), new PointF(462.52f, 155.57f),
            new PointF(464.22f, 158), new PointF(465.47f, 160.69f), new PointF(466.24f, 163.55f),
            new PointF(466.5f, 166.5f), new PointF(466.5f, 194.5f), new PointF(466.24f, 197.45f),
            new PointF(465.47f, 200.31f), new PointF(464.22f, 203), new PointF(462.52f, 205.43f),
            new PointF(460.43f, 207.52f), new PointF(458, 209.22f), new PointF(455.31f, 210.47f),
            new PointF(452.45f, 211.24f), new PointF(449.5f, 211.5f), new PointF(446.55f, 211.24f),
            new PointF(443.69f, 210.47f), new PointF(441, 209.22f), new PointF(438.57f, 207.52f),
            new PointF(436.48f, 205.43f), new PointF(434.78f, 203), new PointF(433.53f, 200.31f),
            new PointF(432.76f, 197.45f), new PointF(432.5f, 194.5f)
        }),
    };
    static readonly Spot[] RegionSpots = Spots
        .Where(s => s.Outline != null)
        .OrderBy(s => OutlineArea(s.Outline!))
        .ToArray();

    Image? image;
    string? hot, selected;
    PointF cursorPosition;
    bool hasCursorPosition;
    RectangleF imageRect;
    readonly Dictionary<string, RectangleF> cards = new();
    readonly Dictionary<string, PointF> dots = new();
    readonly Dictionary<string, GraphicsPath> targetRegionPaths = new();
    readonly List<(string Title, RectangleF Bounds, TextFormatFlags Align)> groupHeaders = new();

    public Func<string, string>? MappingText { get; set; }
    /// <summary>True when a card's mapping is inherited rather than set on this layer; it is drawn dimmed.</summary>
    public Func<string, bool>? MappingInherited { get; set; }
    public event Action<string>? Clicked;

    public string? Selected { get => selected; set { selected = value; Invalidate(); } }

    public MouseView()
    {
        image = LoadImage("front.png");
    }

    static Image? LoadImage(string fileName)
    {
        foreach (var path in new[] { Path.Combine(AppContext.BaseDirectory, fileName), Path.Combine(Environment.CurrentDirectory, fileName) })
        {
            try
            {
                if (!File.Exists(path)) continue;
                using var ms = new MemoryStream(File.ReadAllBytes(path));
                using var src = Image.FromStream(ms);
                return new Bitmap(src);   // copy, so the file isn't locked and the stream can close
            }
            catch { }
        }
        return null;
    }

    protected override void OnResize(EventArgs e) { base.OnResize(e); RecomputeLayout(); }
    protected override void OnDpiChangedAfterParent(EventArgs e) { base.OnDpiChangedAfterParent(e); RecomputeLayout(); }

    void RecomputeLayout()
    {
        cards.Clear(); dots.Clear(); groupHeaders.Clear();
        foreach (var path in targetRegionPaths.Values) path.Dispose();
        targetRegionPaths.Clear();
        if (Width < 80 || Height < 80) return;

        float margin = UI.F(12), gap = UI.F(12), cardH = UI.F(44);
        float headerH = UI.F(16), itemGap = UI.F(3);
        float cardW = UI.Clamp(Width * 0.16f, UI.F(136), UI.F(188));
        float topBand = headerH + itemGap + cardH + UI.F(10);
        float availW = Width - 2 * (margin + cardW + gap);
        float availH = Height - 2 * margin - topBand;
        if (availW <= 0 || availH <= 0) return;

        float maxW = MouseWidthMm / 25.4f * DeviceDpi;
        float maxH = MouseHeightMm / 25.4f * DeviceDpi;
        float scale = Math.Min(Math.Min(availW / ImgW, availH / ImgH), Math.Min(maxW / ImgW, maxH / ImgH));
        float w = ImgW * scale, h = ImgH * scale;
        imageRect = new RectangleF((Width - w) / 2f, margin + topBand + (availH - h) / 2f, w, h);

        foreach (var s in Spots)
        {
            dots[s.Name] = new PointF(imageRect.X + s.X / ImgW * w, imageRect.Y + s.Y / ImgH * h);
            if (s.Outline is PointF[] outline)
            {
                var mapped = outline.Select(p => new PointF(
                    imageRect.X + p.X / ImgW * w,
                    imageRect.Y + p.Y / ImgH * h)).ToArray();
                targetRegionPaths[s.Name] = CreateRegionPath(mapped);
            }
        }

        float leftX = imageRect.Left - gap - cardW;
        float rightX = imageRect.Right + gap;
        float clickGap = UI.F(8);
        float clickGroupW = cardW * 3 + clickGap * 2;
        float clickX = (Width - clickGroupW) / 2f;
        float clickY = imageRect.Top - topBand;
        AddHeader("Click buttons", new RectangleF(clickX, clickY, clickGroupW, headerH), TextFormatFlags.HorizontalCenter);
        PlaceRow(Spots.Where(s => s.Group == "Click buttons"), clickX, clickY + headerH + itemGap, cardW, cardH, clickGap);

        float navY = imageRect.Top + UI.F(8);
        PlaceColumn("Nav buttons", Spots.Where(s => s.Group == "Nav buttons"), leftX, navY, cardW, cardH, headerH, itemGap);

        float scrollY = imageRect.Top + UI.F(8);
        AddHeader("Vertical scroll", new RectangleF(rightX, scrollY, cardW, headerH));
        scrollY += headerH + itemGap;
        scrollY = PlaceCards(Spots.Where(s => s.Group == "Vertical scroll"), rightX, scrollY, cardW, cardH, itemGap);
        scrollY += UI.F(4);
        float nestedX = rightX + UI.F(6), nestedW = cardW - UI.F(6);
        AddHeader("Scroll tilt", new RectangleF(nestedX, scrollY, nestedW, headerH));
        scrollY += headerH + itemGap;
        PlaceCards(Spots.Where(s => s.Group == "Scroll tilt"), nestedX, scrollY, nestedW, cardH, itemGap);

        var precision = Spots.Single(s => s.Group == "Precision mode");
        cards[precision.Name] = new RectangleF(leftX, imageRect.Bottom - cardH, cardW, cardH);
    }

    void AddHeader(string title, RectangleF bounds, TextFormatFlags align = TextFormatFlags.Left)
    {
        groupHeaders.Add((title, bounds, align));
    }

    void PlaceColumn(string title, IEnumerable<Spot> spots, float x, float y, float cardW, float cardH, float headerH, float itemGap)
    {
        AddHeader(title, new RectangleF(x, y, cardW, headerH));
        PlaceCards(spots, x, y + headerH + itemGap, cardW, cardH, itemGap);
    }

    float PlaceCards(IEnumerable<Spot> spots, float x, float y, float cardW, float cardH, float itemGap)
    {
        foreach (var spot in spots)
        {
            cards[spot.Name] = new RectangleF(x, y, cardW, cardH);
            y += cardH + itemGap;
        }
        return y;
    }

    void PlaceRow(IEnumerable<Spot> spots, float x, float y, float cardW, float cardH, float gap)
    {
        foreach (var spot in spots)
        {
            cards[spot.Name] = new RectangleF(x, y, cardW, cardH);
            x += cardW + gap;
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; Smooth(g);
        g.Clear(Backdrop);
        if (cards.Count == 0) RecomputeLayout();
        if (cards.Count == 0) return;

        DrawGlow(g);
        if (image != null)
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.DrawImage(image, imageRect);
        }
        else DrawMissing(g);

        foreach (var s in Spots) DrawTargetRegion(g, s);
        foreach (var s in Spots) DrawLeader(g, s);
        foreach (var group in groupHeaders)
            UI.DrawText(g, group.Title, UI.Fnt(8.5f, true), UI.TextFaint,
                Rectangle.Round(group.Bounds), group.Align);
        foreach (var s in Spots) DrawDot(g, s);
        foreach (var s in Spots) DrawCard(g, s);
    }

    void DrawGlow(Graphics g)
    {
        using var path = new GraphicsPath();
        path.AddEllipse(RectangleF.Inflate(imageRect, imageRect.Width * .14f, imageRect.Height * .02f));
        using var brush = new PathGradientBrush(path)
        {
            CenterColor = Color.FromArgb(30, UI.Accent),
            SurroundColors = new[] { Color.FromArgb(0, UI.Accent) }
        };
        g.FillPath(brush, path);
    }

    void DrawMissing(Graphics g)
    {
        var r = new RectangleF(imageRect.X + .5f, imageRect.Y + .5f, imageRect.Width - 1, imageRect.Height - 1);
        using (var path = UI.RoundRect(r, UI.F(24)))
        using (var pen = new Pen(UI.Border) { DashStyle = DashStyle.Dash })
            g.DrawPath(pen, path);
        UI.DrawText(g, "front.png not found next to the app", UI.Fnt(9.5f), UI.TextFaint, Rectangle.Round(r), TextFormatFlags.HorizontalCenter);
    }

    bool IsActive(string name) => name == hot || name == selected;

    void DrawLeader(Graphics g, Spot s)
    {
        if (!IsActive(s.Name)) return;
        var card = cards[s.Name];
        var dot = dots[s.Name];
        var from = new PointF(UI.Clamp(dot.X, card.Left, card.Right), UI.Clamp(dot.Y, card.Top, card.Bottom));
        using var pen = new Pen(Color.FromArgb(235, UI.Accent), UI.F(1.6f));
        g.DrawLine(pen, from, dot);
    }

    void DrawDot(Graphics g, Spot s)
    {
        if (s.Outline != null && s.Name != "Forward" && s.Name != "Back") return;
        var c = dots[s.Name];
        float halo = UI.F(12), ring = UI.F(6.5f), dot = UI.F(4.5f);
        using (var b = new SolidBrush(Color.FromArgb(70, UI.Accent))) g.FillEllipse(b, c.X - halo, c.Y - halo, halo * 2, halo * 2);
        using (var b = new SolidBrush(Color.FromArgb(210, 14, 15, 17))) g.FillEllipse(b, c.X - ring, c.Y - ring, ring * 2, ring * 2);
        using (var b = new SolidBrush(UI.Accent)) g.FillEllipse(b, c.X - dot, c.Y - dot, dot * 2, dot * 2);
    }

    void DrawTargetRegion(Graphics g, Spot s)
    {
        if (s.Outline == null) return;
        var path = targetRegionPaths[s.Name];
        if (!hasCursorPosition || !path.IsVisible(cursorPosition)) return;

        bool tilt = s.Group == "Scroll tilt";
        Color color = tilt ? TiltAccent : UI.Accent;
        using (var brush = new SolidBrush(Color.FromArgb(tilt ? 72 : 58, color)))
            g.FillPath(brush, path);
        using (var pen = new Pen(Color.FromArgb(245, UI.Mix(color, Color.White, .52f)), UI.F(3f))
        {
            LineJoin = LineJoin.Round
        })
            g.DrawPath(pen, path);
    }

    static GraphicsPath CreateRegionPath(PointF[] outline)
    {
        var path = new GraphicsPath();
        path.AddClosedCurve(outline, .22f);
        return path;
    }

    static float OutlineArea(PointF[] outline)
    {
        float area = 0;
        for (int i = 0, j = outline.Length - 1; i < outline.Length; j = i++)
            area += outline[j].X * outline[i].Y - outline[i].X * outline[j].Y;
        return Math.Abs(area) * .5f;
    }

    void DrawCard(Graphics g, Spot s)
    {
        var r = cards[s.Name];
        bool over = s.Name == hot, sel = s.Name == selected;
        string mapped = MappingText?.Invoke(s.Name) ?? "Unassigned";

        var ir = Rectangle.Round(r);
        if (sel || over)
        {
            var rr = new RectangleF(r.X + .5f, r.Y + .5f, r.Width - 1, r.Height - 1);
            UI.FillRound(g, sel ? UI.Mix(UI.Surface, UI.Accent, .12f) : UI.SurfaceHover, rr, UI.F(8));
            if (sel) UI.StrokeRound(g, UI.Accent, rr, UI.F(8));
        }
        int padX = UI.Px(12), w = ir.Width - padX * 2;
        UI.DrawText(g, s.Name, UI.Fnt(8.5f), sel ? UI.Accent : UI.TextDim, new Rectangle(ir.X + padX, ir.Y + UI.Px(5), w, UI.Px(16)));
        bool dim = mapped == "Unassigned" || (MappingInherited?.Invoke(s.Name) ?? false);
        UI.DrawText(g, mapped, UI.Fnt(10f, true), dim ? UI.TextFaint : UI.Text,
            new Rectangle(ir.X + padX, ir.Y + UI.Px(22), w, UI.Px(20)));
    }

    string? HitTest(Point p)
    {
        var regionHit = RegionSpots.FirstOrDefault(s => targetRegionPaths[s.Name].IsVisible(p));

        float reach = UI.F(14);
        foreach (var s in Spots)
        {
            if (s.Outline != null) continue;
            var c = dots[s.Name];
            float dx = p.X - c.X, dy = p.Y - c.Y;
            if (dx * dx + dy * dy <= reach * reach) return s.Name;
        }
        if (regionHit != null) return regionHit.Name;
        foreach (var s in Spots)
            if (cards[s.Name].Contains(p)) return s.Name;
        return null;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (cards.Count == 0) return;
        cursorPosition = e.Location;
        hasCursorPosition = true;
        var n = HitTest(e.Location);
        if (n != hot)
        {
            hot = n;
            Cursor = n != null ? Cursors.Hand : Cursors.Default;
        }
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hot = null; hasCursorPosition = false; Invalidate(); }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        if (e.Button != MouseButtons.Left || cards.Count == 0) return;
        var n = HitTest(e.Location);
        if (n != null) Clicked?.Invoke(n);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            image?.Dispose();
            foreach (var path in targetRegionPaths.Values) path.Dispose();
            targetRegionPaths.Clear();
        }
        base.Dispose(disposing);
    }
}

// ───────────────────────────── custom action editor controls ─────────────────────────────

/// <summary>Row of large selectable tiles (icon, title, one-line description). Used where a segmented bar is too terse.</summary>
internal sealed class ChoiceCards : Surface
{
    internal sealed record Choice(string Title, string Detail, Glyph Icon);

    Choice[] items = Array.Empty<Choice>();
    int selected, hot = -1;

    public event EventHandler? SelectedIndexChanged;

    public Choice[] Items { get => items; set { items = value; Invalidate(); } }

    public int SelectedIndex
    {
        get => selected;
        set { if (value == selected) return; selected = value; Invalidate(); SelectedIndexChanged?.Invoke(this, EventArgs.Empty); }
    }

    public ChoiceCards() { Height = UI.Px(80); Cursor = Cursors.Hand; TabStop = true; }

    protected override bool IsInputKey(Keys keyData) => keyData == Keys.Left || keyData == Keys.Right || base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode == Keys.Left && selected > 0) { SelectedIndex = selected - 1; e.Handled = true; }
        else if (e.KeyCode == Keys.Right && selected < items.Length - 1) { SelectedIndex = selected + 1; e.Handled = true; }
    }

    RectangleF Tile(int i)
    {
        float gap = UI.F(8), w = (Width - gap * (items.Length - 1)) / Math.Max(1, items.Length);
        return new RectangleF(i * (w + gap), 0, w, Height);
    }

    int IndexAt(int x, int y)
    {
        for (int i = 0; i < items.Length; i++) if (Tile(i).Contains(x, y)) return i;
        return -1;
    }

    protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); int i = IndexAt(e.X, e.Y); if (i != hot) { hot = i; Invalidate(); } }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hot = -1; Invalidate(); }
    protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); int i = IndexAt(e.X, e.Y); if (i >= 0) { SelectedIndex = i; Focus(); } }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; Smooth(g);
        g.Clear(Backdrop);
        var titleFont = UI.Fnt(9.5f, true);
        var detailFont = UI.Fnt(8.5f);
        for (int i = 0; i < items.Length; i++)
        {
            var t = Tile(i);
            var r = new RectangleF(t.X + .5f, t.Y + .5f, t.Width - 1, t.Height - 1);
            bool sel = i == selected, over = i == hot;
            UI.FillRound(g, sel ? UI.Mix(UI.Field, UI.Accent, .12f) : over ? UI.SurfaceHover : UI.Field, r, UI.F(10));
            UI.StrokeRound(g, sel ? Color.FromArgb(150, UI.Accent) : over ? UI.BorderStrong : UI.Border, r, UI.F(10), sel ? UI.F(1.5f) : 1f);

            int pad = UI.Px(14), icon = UI.Px(18);
            Icons.Draw(g, items[i].Icon, new RectangleF(t.X + pad, t.Y + UI.Px(14), icon, icon), sel ? UI.Accent : UI.TextDim, UI.F(1.5f));
            UI.DrawText(g, items[i].Title, titleFont, sel ? UI.Text : UI.TextDim,
                new Rectangle((int)t.X + pad + icon + UI.Px(8), (int)t.Y + UI.Px(12), (int)t.Width - pad * 2 - icon - UI.Px(8), UI.Px(22)));
            UI.DrawText(g, items[i].Detail, detailFont, UI.TextFaint,
                new Rectangle((int)t.X + pad, (int)t.Y + UI.Px(44), (int)t.Width - pad * 2, UI.Px(20)));
        }
        DrawFocus(g, new RectangleF(0, 0, Width - 1, Height - 1), UI.F(10));
    }
}

/// <summary>Borderless preview of a shortcut as key caps ("Ctrl" "Shift" "S"). Caps turn red when the text can't be parsed.</summary>
internal sealed class KeyCaps : Surface
{
    string value = "";
    bool invalid;

    public string Value { get => value; set { this.value = value ?? ""; Invalidate(); } }
    public bool Invalid { get => invalid; set { invalid = value; Invalidate(); } }

    public KeyCaps() { Height = UI.Px(36); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; Smooth(g);
        g.Clear(Backdrop);

        var parts = value.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            UI.DrawText(g, "Preview shows here", UI.Fnt(9f), UI.TextFaint, new Rectangle(0, 0, Width, Height));
            return;
        }

        var font = UI.Fnt(9f, true);
        int x = 0, capH = UI.Px(28), y = (Height - capH) / 2, plus = UI.Px(16);
        for (int i = 0; i < parts.Length; i++)
        {
            int w = Math.Max(UI.Px(30), UI.TextWidth(parts[i], font) + UI.Px(20));
            if (x + w > Width) break;
            var cap = new RectangleF(x, y, w, capH);
            UI.FillRound(g, UI.SurfaceHover, cap, UI.F(6));
            UI.StrokeRound(g, invalid ? UI.Danger : UI.BorderStrong, new RectangleF(cap.X + .5f, cap.Y + .5f, cap.Width - 1, cap.Height - 1), UI.F(6));
            UI.DrawText(g, parts[i], font, invalid ? UI.Danger : UI.Text, Rectangle.Round(cap), TextFormatFlags.HorizontalCenter);
            x += w;
            if (i < parts.Length - 1)
            {
                UI.DrawText(g, "+", UI.Fnt(9f), UI.TextFaint, new Rectangle(x, 0, plus, Height), TextFormatFlags.HorizontalCenter);
                x += plus;
            }
        }
    }
}
