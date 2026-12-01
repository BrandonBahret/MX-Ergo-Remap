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
    public string Message { get => message; set { message = value; Invalidate(); } }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(UI.Bg);
        using (var pen = new Pen(UI.Border)) g.DrawLine(pen, 0, 0, Width, 0);
        UI.DrawText(g, message, UI.Fnt(9f), UI.TextFaint, new Rectangle(UI.Px(32), 1, Width - UI.Px(64), Height - 1));
    }
}

// ───────────────────────────── containers ─────────────────────────────

internal sealed class Card : Surface
{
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
        int x = (Width - total) / 2;
        if (Icon.HasValue)
        {
            Icons.Draw(g, Icon.Value, new RectangleF(x, (Height - iconSize) / 2f, iconSize, iconSize), fg, UI.F(1.6f));
            x += iconSize + (tw > 0 ? gap : 0);
        }
        if (tw > 0) UI.DrawText(g, Text, Font, fg, new Rectangle(x, 0, tw + UI.Px(2), Height));
        DrawFocus(g, r, radius);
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
        if (Control.FromHandle(target) is not ItemList) return false;
        SendMessage(target, m.Msg, m.WParam, m.LParam);
        return true;
    }
}

// ───────────────────────────── mouse diagram ─────────────────────────────

/// <summary>
/// The MX Ergo photo with a card per control. Each card is joined to a dot on the actual button by a
/// leader line, so nothing floats. Dot positions are in the photo's 742 x 960 pixel space (see Spots).
/// </summary>
internal sealed class MouseView : Surface
{
    const float ImgW = 742f, ImgH = 960f;

    sealed record Spot(string Name, float X, float Y, bool CardOnLeft);

    // Where each control sits on front.png. If a dot looks off on your copy of the image, nudge it here.
    static readonly Spot[] Spots =
    {
        new("Forward",          192,  95, true),
        new("Left click",       295, 152, true),
        new("Wheel tilt left",  338, 173, true),
        new("Scroll down",      390, 164, true),
        new("Back",             194, 207, true),
        new("Scroll up",        390, 108, false),
        new("Middle button",    390, 136, false),
        new("Right click",      486, 152, false),
        new("Wheel tilt right", 442, 173, false),
        new("Precision Mode",   390, 323, false),
    };

    Image? image;
    string? hot, selected;
    RectangleF imageRect;
    readonly Dictionary<string, RectangleF> cards = new();
    readonly Dictionary<string, PointF> dots = new();

    public Func<string, string>? MappingText { get; set; }
    /// <summary>True when a card's mapping is inherited rather than set on this layer; it is drawn dimmed.</summary>
    public Func<string, bool>? MappingInherited { get; set; }
    public event Action<string>? Clicked;

    public string? Selected { get => selected; set { selected = value; Invalidate(); } }

    public MouseView()
    {
        LoadImage();
    }

    void LoadImage()
    {
        foreach (var path in new[] { Path.Combine(AppContext.BaseDirectory, "front.png"), Path.Combine(Environment.CurrentDirectory, "front.png") })
        {
            try
            {
                if (!File.Exists(path)) continue;
                using var ms = new MemoryStream(File.ReadAllBytes(path));
                using var src = Image.FromStream(ms);
                image = new Bitmap(src);   // copy, so the file isn't locked and the stream can close
                return;
            }
            catch { }
        }
    }

    protected override void OnResize(EventArgs e) { base.OnResize(e); RecomputeLayout(); }

    void RecomputeLayout()
    {
        cards.Clear(); dots.Clear();
        if (Width < 80 || Height < 80) return;

        float margin = UI.F(24), gap = UI.F(28), cardH = UI.F(54);
        float cardW = UI.Clamp(Width * 0.2f, UI.F(136), UI.F(188));
        float availW = Width - 2 * (cardW + gap) - 2 * margin;
        float availH = Height - 2 * margin;

        float scale = Math.Min(availW / ImgW, availH / ImgH);
        // In a very narrow view let the photo slip under the cards rather than shrink to nothing.
        scale = Math.Max(scale, Math.Min(availH / ImgH, Width * 0.38f / ImgW));
        float w = ImgW * scale, h = ImgH * scale;
        imageRect = new RectangleF((Width - w) / 2f, (Height - h) / 2f, w, h);

        foreach (var s in Spots)
            dots[s.Name] = new PointF(imageRect.X + s.X / ImgW * w, imageRect.Y + s.Y / ImgH * h);

        PlaceColumn(true, cardW, cardH, gap, margin);
        PlaceColumn(false, cardW, cardH, gap, margin);
    }

    /// <summary>
    /// Stacks one side's cards evenly beside the mouse, then tries every ordering and keeps the one whose leader
    /// lines don't cross each other or run through another control's dot. (With 4 cards per side that is 24 tries.)
    /// </summary>
    void PlaceColumn(bool left, float cardW, float cardH, float gap, float margin)
    {
        var side = Spots.Where(s => s.CardOnLeft == left).ToList();
        int n = side.Count;
        if (n == 0) return;

        float step = cardH + UI.F(12);
        float lo = margin + cardH / 2f, hi = Height - margin - cardH / 2f;
        float first = side.Average(s => dots[s.Name].Y) - step * (n - 1) / 2f;
        first = Math.Max(first, lo);
        if (first + step * (n - 1) > hi) first = Math.Max(lo, hi - step * (n - 1));
        var slots = Enumerable.Range(0, n).Select(i => first + i * step).ToArray();

        float x = left ? imageRect.Left - gap - cardW : imageRect.Right + gap;
        x = UI.Clamp(x, UI.F(8), Math.Max(UI.F(8), Width - cardW - UI.F(8)));
        float edge = left ? x + cardW : x;

        int[] best = Enumerable.Range(0, n).ToArray();
        float bestCost = float.MaxValue;
        foreach (var perm in Permutations(Enumerable.Range(0, n).ToArray(), 0))
        {
            float cost = LeaderCost(perm.Select(i => side[i]).ToArray(), slots, edge);
            if (cost < bestCost) { bestCost = cost; best = (int[])perm.Clone(); }
        }

        for (int i = 0; i < n; i++)
            cards[side[best[i]].Name] = new RectangleF(x, slots[i] - cardH / 2f, cardW, cardH);
    }

    static IEnumerable<int[]> Permutations(int[] a, int k)
    {
        if (k == a.Length) { yield return a; yield break; }
        for (int i = k; i < a.Length; i++)
        {
            (a[k], a[i]) = (a[i], a[k]);
            foreach (var p in Permutations(a, k + 1)) yield return p;
            (a[k], a[i]) = (a[i], a[k]);
        }
    }

    float LeaderCost(Spot[] order, float[] slotY, float edgeX)
    {
        int n = order.Length;
        var from = new PointF[n];
        var to = new PointF[n];
        for (int i = 0; i < n; i++) { from[i] = new PointF(edgeX, slotY[i]); to[i] = dots[order[i].Name]; }

        float clearance = UI.F(18), cost = 0;
        for (int i = 0; i < n; i++)
        {
            for (int j = i + 1; j < n; j++)
                if (SegmentsCross(from[i], to[i], from[j], to[j])) cost += 1000;
            for (int j = 0; j < n; j++)
            {
                if (j == i) continue;
                float d = DistanceToSegment(to[j], from[i], to[i]);
                if (d < clearance) cost += (clearance - d) * 20f;
            }
            float dx = to[i].X - from[i].X, dy = to[i].Y - from[i].Y;
            cost += (float)Math.Sqrt(dx * dx + dy * dy) * 0.02f;
        }
        return cost;
    }

    static bool SegmentsCross(PointF a, PointF b, PointF c, PointF d)
    {
        static float Orient(PointF p, PointF q, PointF r) => (q.X - p.X) * (r.Y - p.Y) - (q.Y - p.Y) * (r.X - p.X);
        return Orient(a, b, c) * Orient(a, b, d) < 0 && Orient(c, d, a) * Orient(c, d, b) < 0;
    }

    static float DistanceToSegment(PointF p, PointF a, PointF b)
    {
        float dx = b.X - a.X, dy = b.Y - a.Y, len2 = dx * dx + dy * dy;
        float t = len2 < 0.001f ? 0 : UI.Clamp(((p.X - a.X) * dx + (p.Y - a.Y) * dy) / len2, 0f, 1f);
        float ex = a.X + t * dx - p.X, ey = a.Y + t * dy - p.Y;
        return (float)Math.Sqrt(ex * ex + ey * ey);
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

        foreach (var s in Spots) DrawLeader(g, s);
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
        var card = cards[s.Name];
        var from = new PointF(s.CardOnLeft ? card.Right : card.Left, card.Top + card.Height / 2f);
        bool active = IsActive(s.Name);
        using var pen = new Pen(active ? Color.FromArgb(235, UI.Accent) : Color.FromArgb(95, 255, 255, 255), UI.F(active ? 1.6f : 1f));
        g.DrawLine(pen, from, dots[s.Name]);
    }

    void DrawDot(Graphics g, Spot s)
    {
        var c = dots[s.Name];
        bool active = IsActive(s.Name);
        Color core = active ? UI.Accent : Color.White;
        float halo = UI.F(active ? 12 : 9), ring = UI.F(6.5f), dot = UI.F(active ? 4.5f : 3.5f);
        using (var b = new SolidBrush(Color.FromArgb(active ? 70 : 34, core))) g.FillEllipse(b, c.X - halo, c.Y - halo, halo * 2, halo * 2);
        using (var b = new SolidBrush(Color.FromArgb(210, 14, 15, 17))) g.FillEllipse(b, c.X - ring, c.Y - ring, ring * 2, ring * 2);
        using (var b = new SolidBrush(core)) g.FillEllipse(b, c.X - dot, c.Y - dot, dot * 2, dot * 2);
    }

    void DrawCard(Graphics g, Spot s)
    {
        var r = cards[s.Name];
        bool over = s.Name == hot, sel = s.Name == selected;
        string mapped = MappingText?.Invoke(s.Name) ?? "Unassigned";

        var rr = new RectangleF(r.X + .5f, r.Y + .5f, r.Width - 1, r.Height - 1);
        UI.FillRound(g, sel ? UI.Mix(UI.Surface, UI.Accent, .12f) : over ? UI.SurfaceHover : UI.Surface, rr, UI.F(10));
        UI.StrokeRound(g, sel ? UI.Accent : over ? UI.BorderStrong : UI.Border, rr, UI.F(10));

        var ir = Rectangle.Round(r);
        int padX = UI.Px(14), w = ir.Width - padX * 2;
        UI.DrawText(g, s.Name, UI.Fnt(8.5f), sel ? UI.Accent : UI.TextDim, new Rectangle(ir.X + padX, ir.Y + UI.Px(8), w, UI.Px(16)));
        bool dim = mapped == "Unassigned" || (MappingInherited?.Invoke(s.Name) ?? false);
        UI.DrawText(g, mapped, UI.Fnt(10f, true), dim ? UI.TextFaint : UI.Text,
            new Rectangle(ir.X + padX, ir.Y + UI.Px(27), w, UI.Px(20)));
    }

    string? HitTest(Point p)
    {
        float reach = UI.F(14);
        foreach (var s in Spots)
        {
            var c = dots[s.Name];
            float dx = p.X - c.X, dy = p.Y - c.Y;
            if (dx * dx + dy * dy <= reach * reach) return s.Name;
        }
        foreach (var s in Spots)
            if (cards[s.Name].Contains(p)) return s.Name;
        return null;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (cards.Count == 0) return;
        var n = HitTest(e.Location);
        if (n == hot) return;
        hot = n;
        Cursor = n != null ? Cursors.Hand : Cursors.Default;
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hot = null; Invalidate(); }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        if (e.Button != MouseButtons.Left || cards.Count == 0) return;
        var n = HitTest(e.Location);
        if (n != null) Clicked?.Invoke(n);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) image?.Dispose();
        base.Dispose(disposing);
    }
}
