using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Forms;

namespace ErgoControl;

internal static class Program
{
    [STAThread]
    static void Main()
    {
        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm());
    }
}

public sealed class MainForm : Form
{
    // ── behaviour state ──────────────────────────────────────────────────────────────────────
    readonly string configPath = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ErgoControl", "config.json");
    // Two layers. `bindings` is the base layer; `shiftBindings` only holds overrides, anything missing inherits the base.
    readonly Dictionary<string, string> bindings = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, string> shiftBindings = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, string> doubleTapBindings = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, string> shiftDoubleTapBindings = new(StringComparer.OrdinalIgnoreCase);
    // Sources currently holding "Shift layer (hold)". The shift layer is active while this is non-empty.
    readonly HashSet<string> shiftHolders = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, ButtonPress> buttonPresses = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, PendingTap> pendingTaps = new(StringComparer.OrdinalIgnoreCase);
    readonly List<CustomAction> customActions = new();
    readonly Dictionary<string, ActionDef> actions = new();
    // Synthetic mouse targets held on behalf of each physical source, plus how many sources hold each target.
    readonly Dictionary<string, string> activeMouseTargets = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, int> heldTargetCounts = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, System.Windows.Forms.Timer> pendingLeftClicks = new(StringComparer.OrdinalIgnoreCase);
    bool running = true, toggling, allowExit;
    bool editingShift;                       // which layer the Buttons screen is editing
    int wheelAccum, wheelInject;             // partial-notch accumulators (see HandleWheel)
    bool wheelSyncRunning, wheelSyncAgain;
    int pointerSpeedPercent = 50;
    int? configuredPointerSpeed;
    bool invertScroll, smoothScrolling;
    bool suppressPointerSpeedChange;
    bool pointerSpeedApplying, pointerSpeedApplyAgain;
    HidppDevice? hidpp;
    readonly NotifyIcon trayIcon = new();
    readonly WheelRedirector wheelRedirector = new();
    readonly Queue<int> smoothScrollSteps = new();
    readonly System.Windows.Forms.Timer smoothScrollTimer = new() { Interval = 8 };
    readonly System.Windows.Forms.Timer pointerSpeedTimer = new() { Interval = 160 };

    static readonly Dictionary<string, string> DefaultMappings = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Forward"] = "Forward",
        ["Back"] = "Back",
        ["Middle button"] = "Middle button",
        ["Left click"] = "Left click",
        ["Right click"] = "Right click",
        ["Precision Mode"] = "Unassigned",
        ["Wheel tilt left"] = ScrollLeft,
        ["Wheel tilt right"] = ScrollRight,
        [ScrollUp] = ScrollUp,
        [ScrollDown] = ScrollDown,
    };

    const string ScrollUp = "Scroll up", ScrollDown = "Scroll down", ScrollLeft = "Scroll left", ScrollRight = "Scroll right";
    const string ShiftHold = "Shift layer (hold)";
    const string Inherit = "Same as base layer";       // pseudo-action: removes a shift-layer override
    const int DoubleTapWindowMs = 300;
    const int LeftClickHoldThresholdMs = 150;
    static readonly string[] DivertedButtons = { "Middle button", "Back", "Forward", "Precision Mode", "Wheel tilt left", "Wheel tilt right" };

    static readonly string[] CategoryOrder = { "Layers", "Recommended", "Media", "Mouse", "Keyboard", "Windows", "Utility", "Custom actions" };
    static readonly string[] TargetNames = { "Left mouse button", "Right mouse button", "Middle mouse button" };

    // ── UI ───────────────────────────────────────────────────────────────────────────────────
    string currentScreen = "Buttons";
    string? selectedSource;

    ConnectionBadge badge = null!;
    ToggleSwitch remapSwitch = null!;
    BatteryIndicator batteryIndicator = null!;
    FooterBar footer = null!;
    NavItem navButtons = null!, navPointScroll = null!, navActions = null!, navSettings = null!;
    Control buttonsScreen = null!, pointScrollScreen = null!, actionsScreen = null!, settingsScreen = null!;
    MouseView mouseView = null!;
    BufferedTable buttonsGrid = null!;
    Sheet sheet = null!;
    Heading sheetHeading = null!;
    TextField sheetSearch = null!;
    ItemList sheetList = null!;
    Segmented gestureSeg = null!;

    ItemList libraryList = null!;
    TextField librarySearch = null!;
    TextField nameField = null!, shortcutField = null!, commandField = null!;
    BufferedTable shortcutEntry = null!;
    Segmented typeSeg = null!, targetSeg = null!, layerSeg = null!;
    Segmented libraryScope = null!;
    Segmented scrollDirection = null!;
    RangeSlider pointerSpeedSlider = null!;
    TextLabel pointerSpeedValue = null!;
    ToggleSwitch smoothScrollToggle = null!;
    TextLabel layerHint = null!;
    TextLabel targetLabel = null!, note = null!;
    TextLabel libraryCount = null!;
    Btn saveActionButton = null!, cancelActionButton = null!, recordShortcutButton = null!;
    string? editingActionName;
    bool recordingShortcut;

    public MainForm()
    {
        UI.Scale = DeviceDpi / 96f;
        AutoScaleMode = AutoScaleMode.None;
        Text = "MX Ergo Control";
        MinimumSize = new Size(UI.Px(1100), UI.Px(720));
        MaximumSize = new Size(UI.Px(1600), UI.Px(1000));
        Size = new Size(UI.Px(1360), UI.Px(840));
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = UI.Bg; ForeColor = UI.Text; Font = UI.Fnt(9.5f);
        Icon = AppIcon.Create();

        BuildActionCatalog(); LoadConfig(); PruneBindings();
        if (configuredPointerSpeed.HasValue) pointerSpeedPercent = configuredPointerSpeed.Value;
        BuildShell();
        smoothScrollTimer.Tick += (_, _) =>
        {
            if (smoothScrollSteps.Count == 0) { smoothScrollTimer.Stop(); return; }
            SendMouseWheel(smoothScrollSteps.Dequeue());
            if (smoothScrollSteps.Count == 0) smoothScrollTimer.Stop();
        };
        pointerSpeedTimer.Tick += (_, _) => ApplyPointerSpeed();
        ShowScreen("Buttons");
        SetStatus("Looking for your MX Ergo…");
        Application.AddMessageFilter(wheelRedirector);

        hidpp = new HidppDevice();
        hidpp.ButtonChanged += (source, pressed) =>
        {
            if (!IsHandleCreated || IsDisposed) return;
            BeginInvoke(new Action(() => HandleButton(source, pressed)));
        };
        hidpp.ConnectionChanged += connected =>
        {
            if (!IsHandleCreated || IsDisposed) return;
            BeginInvoke(new Action(() =>
            {
                badge.State = connected ? BadgeState.Connected : BadgeState.Disconnected;
                badge.Text = connected ? "Connected" : "Not connected";
                batteryIndicator.SetConnected(connected);
                if (!connected) ReleaseAllHeldTargets();
                else
                {
                    SetStatus(running ? "Connected. Custom button actions are on." : "Connected. Custom buttons are off, so the mouse behaves natively.");
                    if (configuredPointerSpeed.HasValue) ApplyPointerSpeed();
                    else UpdatePointerSpeedDisplay(PointerSpeedPercentFromRaw(hidpp?.PointerSpeedRaw ?? 256));
                    SyncWheelDiversion(false);
                }
            }));
        };
        hidpp.PointerSpeedChanged += raw =>
        {
            if (!IsHandleCreated || IsDisposed) return;
            BeginInvoke(new Action(() =>
            {
                if (!configuredPointerSpeed.HasValue)
                    UpdatePointerSpeedDisplay(PointerSpeedPercentFromRaw(raw));
            }));
        };
        hidpp.BatteryStatusChanged += (percentage, charging) =>
        {
            if (!IsHandleCreated || IsDisposed) return;
            BeginInvoke(new Action(() => batteryIndicator.SetBatteryStatus(percentage, charging)));
        };
        hidpp.DiagnosticChanged += message =>
        {
            if (!IsHandleCreated || IsDisposed) return;
            BeginInvoke(new Action(() => SetStatus(message)));
        };
        hidpp.HostChanged += (count, current) =>
        {
            if (!IsHandleCreated || IsDisposed) return;
            BeginInvoke(new Action(() =>
            {
                badge.State = BadgeState.Connected;
                badge.Text = $"Connected · Host {current + 1} of {count}";
            }));
        };
        hidpp.WheelMoved += delta =>
        {
            if (!IsHandleCreated || IsDisposed) return;
            BeginInvoke(new Action(() => HandleWheel(delta)));
        };
        Shown += (_, _) =>
        {
            SyncWheelDiversion(false);   // records the desired state so the first connect applies it
            hidpp?.Start();
        };

        var trayMenu = new ContextMenuStrip { Renderer = new ToolStripProfessionalRenderer(new DarkColors()), ForeColor = UI.Text, ShowImageMargin = false, Font = UI.Fnt(9.5f) };
        trayMenu.Items.Add("Open ErgoControl", null, (_, _) => RestoreFromTray());
        trayMenu.Items.Add("Exit", null, (_, _) => ExitApplication());
        trayIcon.Icon = Icon;
        trayIcon.Text = "ErgoControl — MX Ergo";
        trayIcon.ContextMenuStrip = trayMenu;
        trayIcon.DoubleClick += (_, _) => RestoreFromTray();

        FormClosing += (_, e) =>
        {
            if (!allowExit)
            {
                e.Cancel = true;
                Hide();
                ShowInTaskbar = false;
                trayIcon.Visible = true;
            }
            else
            {
                Application.RemoveMessageFilter(wheelRedirector);
                trayIcon.Visible = false;
                ReleaseAllHeldTargets();
                FlushSmoothScroll();
                smoothScrollTimer.Dispose();
                pointerSpeedTimer.Stop();
                pointerSpeedTimer.Dispose();
                hidpp?.Dispose();
                SaveConfig();
            }
        };
    }

    // ── window chrome ────────────────────────────────────────────────────────────────────────
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        // Dark title bar (19 = pre-20H1 builds, 20 = current) and, on Windows 11, a caption that matches the page.
        int on = 1, caption = (UI.Bg.B << 16) | (UI.Bg.G << 8) | UI.Bg.R;
        try
        {
            DwmSetWindowAttribute(Handle, 19, ref on, sizeof(int));
            DwmSetWindowAttribute(Handle, 20, ref on, sizeof(int));
            DwmSetWindowAttribute(Handle, 35, ref caption, sizeof(int));
        }
        catch { }
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == Keys.Escape && currentScreen == "Buttons" && selectedSource != null)
        {
            CloseSheet();
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    sealed class DarkColors : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => UI.Surface;
        public override Color ImageMarginGradientBegin => UI.Surface;
        public override Color ImageMarginGradientMiddle => UI.Surface;
        public override Color ImageMarginGradientEnd => UI.Surface;
        public override Color MenuBorder => UI.Border;
        public override Color MenuItemBorder => UI.SurfaceHover;
        public override Color MenuItemSelected => UI.SurfaceHover;
        public override Color MenuItemSelectedGradientBegin => UI.SurfaceHover;
        public override Color MenuItemSelectedGradientEnd => UI.SurfaceHover;
    }

    void RestoreFromTray()
    {
        Show();
        ShowInTaskbar = true;
        WindowState = FormWindowState.Normal;
        Activate();
    }

    void ExitApplication()
    {
        allowExit = true;
        trayIcon.Visible = false;
        Close();
    }

    void SetStatus(string text) { if (footer != null) footer.Message = text; }

    // ── layout ───────────────────────────────────────────────────────────────────────────────
    // Everything is laid out with TableLayoutPanels. (The old version relied on dock order, which is why the
    // sidebar sat on top of the content and the header overlapped the page.)
    static void AddRow(TableLayoutPanel t, Control c, float height, Padding? margin = null, bool stretch = true)
    {
        int row = t.RowCount;
        t.RowCount = row + 1;
        t.RowStyles.Add(height > 0 ? new RowStyle(SizeType.Absolute, UI.F(height)) : new RowStyle(SizeType.Percent, 100));
        c.Margin = margin ?? Padding.Empty;
        if (stretch) c.Dock = DockStyle.Fill; else c.Anchor = AnchorStyles.Left;
        t.Controls.Add(c, 0, row);
    }

    static BufferedTable Column(Color back)
    {
        var t = new BufferedTable { Dock = DockStyle.Fill, ColumnCount = 1, BackColor = back };
        t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        return t;
    }

    void BuildShell()
    {
        SuspendLayout();
        var root = Column(UI.Bg);
        AddRow(root, BuildTopBar(), 64);
        AddRow(root, BuildBody(), 0);
        footer = new FooterBar();
        AddRow(root, footer, 34);
        Controls.Add(root);
        ResumeLayout(true);
    }

    Control BuildTopBar()
    {
        var bar = new BufferedTable { Dock = DockStyle.Fill, RowCount = 1, ColumnCount = 5, BottomBorder = true };
        bar.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, UI.F(32)));
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        var title = new TextLabel("MX Ergo", 15f, true) { Margin = new Padding(0, 0, UI.Px(16), 0), Anchor = AnchorStyles.Left };
        badge = new ConnectionBadge("Looking for your mouse…") { Anchor = AnchorStyles.Left };

        remapSwitch = new ToggleSwitch("Custom buttons") { Checked = true };
        remapSwitch.UserToggled += OnRemapToggled;

        var tips = new ToolTip();
        tips.SetToolTip(remapSwitch, "When off, every MX Ergo button does what it normally does");

        var right = new FlowLayoutPanel
        {
            AutoSize = true, WrapContents = false, FlowDirection = FlowDirection.LeftToRight,
            Anchor = AnchorStyles.Right, Margin = new Padding(0, 0, UI.Px(32), 0), BackColor = UI.Bg
        };
        right.Controls.Add(remapSwitch);
        var quit = new Btn("Quit", BtnKind.Ghost, Glyph.Close) { Margin = new Padding(UI.Px(8), 0, 0, 0) };
        quit.Click += (_, _) => ExitApplication();
        right.Controls.Add(quit);

        bar.Controls.Add(title, 1, 0);
        bar.Controls.Add(badge, 2, 0);
        bar.Controls.Add(right, 4, 0);
        return bar;
    }

    Control BuildBody()
    {
        var body = new BufferedTable { Dock = DockStyle.Fill, RowCount = 1, ColumnCount = 2 };
        body.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, UI.F(212)));
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        var side = new BufferedTable
        {
            Dock = DockStyle.Fill, RowCount = 2, ColumnCount = 1,
            Padding = new Padding(UI.Px(16), UI.Px(20), UI.Px(12), UI.Px(8)),
            Margin = Padding.Empty, BackColor = UI.Bg
        };
        side.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        side.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        side.RowStyles.Add(new RowStyle(SizeType.Absolute, UI.F(64)));

        var nav = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false,
            Padding = Padding.Empty, Margin = Padding.Empty, BackColor = UI.Bg
        };
        navButtons = new NavItem("Buttons", Glyph.Mouse) { Width = UI.Px(184), Margin = new Padding(0, 0, 0, UI.Px(4)) };
        navPointScroll = new NavItem("Point and scroll", Glyph.Mouse) { Width = UI.Px(184), Margin = new Padding(0, 0, 0, UI.Px(4)) };
        navActions = new NavItem("Actions", Glyph.Bolt) { Width = UI.Px(184), Margin = new Padding(0, 0, 0, UI.Px(4)) };
        navSettings = new NavItem("Settings", Glyph.Settings) { Width = UI.Px(184), Margin = Padding.Empty };
        navButtons.Click += (_, _) => ShowScreen("Buttons");
        navPointScroll.Click += (_, _) => ShowScreen("Point and scroll");
        navActions.Click += (_, _) => ShowScreen("Actions");
        navSettings.Click += (_, _) => ShowScreen("Settings");
        nav.Controls.Add(navButtons);
        nav.Controls.Add(navPointScroll);
        nav.Controls.Add(navActions);
        nav.Controls.Add(navSettings);

        batteryIndicator = new BatteryIndicator { Dock = DockStyle.Fill, Margin = Padding.Empty };
        side.Controls.Add(nav, 0, 0);
        side.Controls.Add(batteryIndicator, 0, 1);

        buttonsScreen = BuildButtonsScreen();
        pointScrollScreen = BuildPointScrollScreen();
        actionsScreen = BuildActionsScreen();
        settingsScreen = BuildSettingsScreen();

        var host = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty, BackColor = UI.Bg };
        host.Controls.Add(buttonsScreen);
        host.Controls.Add(pointScrollScreen);
        host.Controls.Add(actionsScreen);
        host.Controls.Add(settingsScreen);
        body.Controls.Add(side, 0, 0);
        body.Controls.Add(host, 1, 0);
        return body;
    }

    void ShowScreen(string screen)
    {
        currentScreen = screen;
        navButtons.Selected = screen == "Buttons";
        navPointScroll.Selected = screen == "Point and scroll";
        navActions.Selected = screen == "Actions";
        navSettings.Selected = screen == "Settings";
        buttonsScreen.Visible = screen == "Buttons";
        pointScrollScreen.Visible = screen == "Point and scroll";
        actionsScreen.Visible = screen == "Actions";
        settingsScreen.Visible = screen == "Settings";
        if (screen == "Actions") RefreshLibrary();
        else if (screen == "Buttons") mouseView.Invalidate();
    }

    // ── Buttons screen ───────────────────────────────────────────────────────────────────────
    Control BuildButtonsScreen()
    {
        buttonsGrid = new BufferedTable { Dock = DockStyle.Fill, RowCount = 3, ColumnCount = 2 };
        buttonsGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        buttonsGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 0));
        buttonsGrid.RowStyles.Add(new RowStyle(SizeType.Absolute, UI.F(80)));
        buttonsGrid.RowStyles.Add(new RowStyle(SizeType.Absolute, UI.F(44)));
        buttonsGrid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var heading = new Heading { Title = "Buttons", Subtitle = "Select a button on the mouse to change what it does.", Dock = DockStyle.Fill, Margin = Padding.Empty };

        mouseView = new MouseView { Dock = DockStyle.Fill, Margin = Padding.Empty, MappingText = GetDisplayedMapping, MappingInherited = IsInheritedInShift };
        mouseView.Clicked += OpenSheet;

        sheet = BuildSheet();
        sheet.Visible = false;
        sheet.Dock = DockStyle.Fill;
        sheet.Margin = Padding.Empty;

        buttonsGrid.Controls.Add(heading, 0, 0);
        buttonsGrid.Controls.Add(BuildLayerBar(), 0, 1);
        buttonsGrid.Controls.Add(mouseView, 0, 2);
        buttonsGrid.Controls.Add(sheet, 1, 0);
        buttonsGrid.SetRowSpan(sheet, 3);
        return buttonsGrid;
    }

    // Picks which layer the cards and the action sheet edit. The mouse itself switches layers with a button
    // bound to "Shift layer (hold)".
    Control BuildLayerBar()
    {
        var bar = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty, BackColor = UI.Bg };
        layerSeg = new Segmented
        {
            Items = new[] { "Base layer", "Shift layer" },
            Location = new Point(UI.Px(32), UI.Px(6)),
            Size = new Size(UI.Px(280), UI.Px(40))
        };
        layerHint = new TextLabel("", 9f, false, UI.TextDim) { Left = UI.Px(32 + 280 + 16) };
        layerSeg.SelectedIndexChanged += (_, _) =>
        {
            editingShift = layerSeg.SelectedIndex == 1;
            UpdateLayerHint();
            mouseView.Invalidate();
            if (selectedSource != null)
            {
                sheetHeading.Title = SheetTitle(selectedSource);
                RebuildSheet(false);
                sheetList.ScrollToSelected();
            }
        };
        UpdateLayerHint();

        bar.Controls.Add(layerSeg);
        bar.Controls.Add(layerHint);
        return bar;
    }

    void UpdateLayerHint()
    {
        layerHint.Text = editingShift
            ? "Dimmed buttons are not overridden here and keep their base action."
            : "Give any button “Shift layer (hold)”, then hold it to use the Shift layer.";
        layerHint.Top = (UI.Px(52) - layerHint.Height) / 2;
    }

    // Puts every button, scroll, and double-tap binding on both layers back to its default. Custom actions are kept.
    void ResetBindings()
    {
        if (bindings.Count == 0 && shiftBindings.Count == 0 && doubleTapBindings.Count == 0 && shiftDoubleTapBindings.Count == 0)
        { SetStatus("Everything is already at its defaults."); return; }

        var answer = MessageBox.Show(this,
            "Reset every button, scroll, and double-tap binding, on both layers, to its default?\n\nYour custom actions are kept.",
            "Reset to defaults", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
        if (answer != DialogResult.Yes) return;

        ReleaseAllHeldTargets();   // drop any held button or active shift layer before the mappings change under them
        bindings.Clear();
        shiftBindings.Clear();
        doubleTapBindings.Clear();
        shiftDoubleTapBindings.Clear();
        SaveConfig();
        SyncWheelDiversion(false); // defaults need no wheel diversion, so the wheel goes back to native scrolling
        if (selectedSource != null) RebuildSheet(false);
        mouseView.Invalidate();
        SetStatus("All bindings reset to their defaults.");
    }

    Control BuildSettingsScreen()
    {
        var grid = new BufferedTable { Dock = DockStyle.Fill, RowCount = 2, ColumnCount = 1 };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        grid.RowStyles.Add(new RowStyle(SizeType.Absolute, UI.F(92)));
        grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var heading = new Heading
        {
            Title = "Settings",
            Subtitle = "Choose how the mouse diagram behaves.",
            Dock = DockStyle.Fill,
            Margin = Padding.Empty
        };
        var card = new Card
        {
            Dock = DockStyle.Fill,
            Margin = new Padding(UI.Px(32), 0, UI.Px(32), UI.Px(32)),
            Padding = new Padding(UI.Px(24))
        };
        var content = Column(UI.Surface);
        AddRow(content, new TextLabel("Mouse diagram", 12f, true), 36);
        AddRow(content, new TextLabel("Dots stay visible. Click and tilt regions highlight when hovered.", 9.5f, false, UI.TextDim), 40);

        var reset = new Btn("Reset bindings to defaults", BtnKind.Secondary);
        reset.Click += (_, _) => ResetBindings();
        AddRow(content, new Panel { BackColor = UI.Surface }, 0);
        AddRow(content, reset, 40, null, false);

        card.Controls.Add(content);
        grid.Controls.Add(heading, 0, 0);
        grid.Controls.Add(card, 0, 1);
        return grid;
    }

    Control BuildPointScrollScreen()
    {
        var grid = new BufferedTable { Dock = DockStyle.Fill, RowCount = 2, ColumnCount = 1 };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        grid.RowStyles.Add(new RowStyle(SizeType.Absolute, UI.F(92)));
        grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var heading = new Heading
        {
            Title = "Point and scroll",
            Subtitle = "Adjust pointer speed and scrolling behavior.",
            Dock = DockStyle.Fill,
            Margin = Padding.Empty
        };

        var cards = new BufferedTable { Dock = DockStyle.Fill, RowCount = 1, ColumnCount = 2 };
        cards.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        cards.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));

        var pointerCard = new Card
        {
            Dock = DockStyle.Fill,
            Margin = new Padding(UI.Px(32), 0, UI.Px(12), UI.Px(32)),
            Padding = new Padding(UI.Px(24))
        };
        var pointerContent = Column(UI.Surface);
        AddRow(pointerContent, new TextLabel("Pointer speed", 12f, true), 36);
        pointerSpeedValue = new TextLabel($"{pointerSpeedPercent}%", 10f, true, UI.Accent);
        AddRow(pointerContent, pointerSpeedValue, 24, null, false);
        pointerSpeedSlider = new RangeSlider { Value = pointerSpeedPercent };
        pointerSpeedSlider.ValueChanged += (_, _) =>
        {
            if (!suppressPointerSpeedChange) ChangePointerSpeed(pointerSpeedSlider.Value);
        };
        AddRow(pointerContent, pointerSpeedSlider, 36);
        var pointerNote = new TextLabel("Adjusted on the MX Ergo itself; the Windows pointer-speed setting is unchanged.", 9.5f, false, UI.TextDim)
        {
            AutoFit = false,
            Wrap = true,
            Dock = DockStyle.Fill
        };
        AddRow(pointerContent, pointerNote, 54);
        pointerCard.Controls.Add(pointerContent);

        var scrollCard = new Card
        {
            Dock = DockStyle.Fill,
            Margin = new Padding(UI.Px(12), 0, UI.Px(32), UI.Px(32)),
            Padding = new Padding(UI.Px(24))
        };
        var scrollContent = Column(UI.Surface);
        AddRow(scrollContent, new TextLabel("Scroll wheel", 12f, true), 36);
        AddRow(scrollContent, new TextLabel("Scroll direction", 9.5f, true, UI.TextDim), 30);
        scrollDirection = new Segmented { Items = new[] { "Standard", "Inverted" }, SelectedIndex = invertScroll ? 1 : 0, Dock = DockStyle.Fill };
        scrollDirection.SelectedIndexChanged += (_, _) =>
        {
            invertScroll = scrollDirection.SelectedIndex == 1;
            SaveConfig();
            SyncWheelDiversion(true);
        };
        AddRow(scrollContent, scrollDirection, 44, new Padding(0, 0, 0, UI.Px(14)));
        smoothScrollToggle = new ToggleSwitch("Smooth scrolling") { Checked = smoothScrolling };
        smoothScrollToggle.UserToggled += enabled =>
        {
            smoothScrolling = enabled;
            smoothScrollToggle.Checked = enabled;
            if (!enabled) FlushSmoothScroll();
            SaveConfig();
            SyncWheelDiversion(true);
        };
        AddRow(scrollContent, smoothScrollToggle, 38);
        var smoothNote = new TextLabel("Web pages glide across your screen smoothly as you scroll.", 9.5f, false, UI.TextDim)
        {
            AutoFit = false,
            Wrap = true,
            Dock = DockStyle.Fill
        };
        AddRow(scrollContent, smoothNote, 54);
        scrollCard.Controls.Add(scrollContent);

        cards.Controls.Add(pointerCard, 0, 0);
        cards.Controls.Add(scrollCard, 1, 0);
        grid.Controls.Add(heading, 0, 0);
        grid.Controls.Add(cards, 0, 1);
        return grid;
    }

    void ChangePointerSpeed(int percent)
    {
        pointerSpeedPercent = percent;
        configuredPointerSpeed = percent;
        pointerSpeedValue.Text = $"{percent}%";
        pointerSpeedTimer.Stop();
        pointerSpeedTimer.Start();
    }

    async void ApplyPointerSpeed()
    {
        pointerSpeedTimer.Stop();
        if (pointerSpeedApplying)
        {
            pointerSpeedApplyAgain = true;
            return;
        }

        pointerSpeedApplying = true;
        try
        {
            do
            {
                pointerSpeedApplyAgain = false;
                SaveConfig();
                var device = hidpp;
                if (device == null || !device.Connected) return;
                if (!device.PointerSpeedSupported)
                {
                    if (configuredPointerSpeed == pointerSpeedPercent)
                        SetStatus("This device does not expose pointer-speed scaling.");
                    return;
                }

                int requestedPercent = pointerSpeedPercent;
                bool applied = await device.SetPointerSpeedAsync(PointerSpeedRawFromPercent(requestedPercent));
                if (!applied && requestedPercent == pointerSpeedPercent)
                    SetStatus("The MX Ergo did not acknowledge the pointer-speed change.");
            } while (pointerSpeedApplyAgain);
        }
        catch (Exception ex)
        {
            SetStatus($"Could not set MX Ergo pointer speed: {ex.Message}");
        }
        finally { pointerSpeedApplying = false; }
    }

    void UpdatePointerSpeedDisplay(int percent)
    {
        pointerSpeedPercent = UI.Clamp(percent, 0, 100);
        suppressPointerSpeedChange = true;
        pointerSpeedSlider.Value = pointerSpeedPercent;
        suppressPointerSpeedChange = false;
        pointerSpeedValue.Text = $"{pointerSpeedPercent}%";
    }

    static int PointerSpeedRawFromPercent(int percent)
    {
        double scale = percent <= 50
            ? 256 * Math.Pow(8, (percent - 50) / 50d)
            : 256 * Math.Pow(3, (percent - 50) / 50d);
        return UI.Clamp((int)Math.Round(scale), 32, 768);
    }

    static int PointerSpeedPercentFromRaw(int raw)
    {
        raw = UI.Clamp(raw, 32, 768);
        double percent = raw <= 256
            ? 50 + 50 * Math.Log(raw / 256d, 8)
            : 50 + 50 * Math.Log(raw / 256d, 3);
        return UI.Clamp((int)Math.Round(percent), 0, 100);
    }

    string SheetTitle(string source) => editingShift ? source + " · Shift layer" : source;

    Sheet BuildSheet()
    {
        var s = new Sheet();
        var t = Column(UI.Surface);

        sheetHeading = new Heading(15f) { PadX = UI.Px(20), Subtitle = "Choose what this button does" };
        var close = new Btn("", BtnKind.Ghost, Glyph.Close) { AutoFit = false, Size = new Size(UI.Px(34), UI.Px(34)) };
        close.Click += (_, _) => CloseSheet();
        sheetHeading.Trailing = close;
        AddRow(t, sheetHeading, 84);

        gestureSeg = new Segmented { Items = new[] { "Single press", "Double-tap" }, Dock = DockStyle.Fill };
        gestureSeg.SelectedIndexChanged += (_, _) =>
        {
            if (selectedSource == null) return;
            UpdateSheetSubtitle(selectedSource);
            RebuildSheet(false);
            sheetList.ScrollToSelected();
        };
        AddRow(t, gestureSeg, 44, new Padding(UI.Px(16), UI.Px(4), UI.Px(16), UI.Px(4)));

        sheetSearch = new TextField(Glyph.Search, "Search actions");
        sheetSearch.ValueChanged += (_, _) => RebuildSheet(false);
        sheetSearch.InputKeyDown += (_, e) => { if (e.KeyCode == Keys.Escape) { CloseSheet(); e.Handled = true; e.SuppressKeyPress = true; } };
        AddRow(t, sheetSearch, 56, new Padding(UI.Px(16), UI.Px(4), UI.Px(16), UI.Px(12)));

        sheetList = new ItemList { EmptyText = "No actions match your search." };
        sheetList.RowClicked += row =>
        {
            if (selectedSource == null || row.Tag is not string name) return;
            bool doubleTap = gestureSeg.SelectedIndex == 1;
            if (doubleTap)
            {
                if (editingShift)
                {
                    if (name == Inherit) shiftDoubleTapBindings.Remove(selectedSource);
                    else shiftDoubleTapBindings[selectedSource] = name;
                }
                else doubleTapBindings[selectedSource] = name;
            }
            else if (editingShift)
            {
                if (name == Inherit) shiftBindings.Remove(selectedSource);
                else shiftBindings[selectedSource] = name;
            }
            else bindings[selectedSource] = name;
            SaveConfig();
            SyncWheelDiversion(true);
            RebuildSheet(true);
            mouseView.Invalidate();
            string gesture = doubleTap ? "Double-tap" : "Single press";
            SetStatus(editingShift
                ? $"{selectedSource} ({gesture}, Shift layer) → {(name == Inherit ? "same as base" : name)}"
                : $"{selectedSource} ({gesture}) → {name}");
        };
        AddRow(t, sheetList, 0, new Padding(UI.Px(8), 0, UI.Px(4), UI.Px(8)));

        s.Controls.Add(t);
        return s;
    }

    void OpenSheet(string source)
    {
        selectedSource = source;
        mouseView.Selected = source;
        sheetHeading.Title = SheetTitle(source);
        gestureSeg.SelectedIndex = 0;
        gestureSeg.Visible = SupportsDoubleTap(source);
        UpdateSheetSubtitle(source);
        sheetSearch.Value = "";
        buttonsGrid.ColumnStyles[1].Width = UI.F(380);
        sheet.Visible = true;
        RebuildSheet(false);
        sheetList.ScrollToSelected();
    }

    static bool SupportsDoubleTap(string source) =>
        source is not (ScrollUp or ScrollDown or "Left click" or "Right click");

    void UpdateSheetSubtitle(string source)
    {
        bool wheelSource = source == ScrollUp || source == ScrollDown;
        string singleAction = GetDisplayedMapping(source);
        bool singleActionIsHold = singleAction == ShiftHold || IsHoldAction(singleAction);
        sheetHeading.Subtitle = wheelSource && badge.State == BadgeState.Connected && hidpp?.WheelSupported != true
            ? "This mouse doesn't allow wheel rebinding, so this has no effect"
            : gestureSeg.SelectedIndex == 1
                ? "Choose the action for two quick taps"
                : SupportsDoubleTap(source) && GetDisplayedDoubleTapMapping(source) != "Unassigned"
                    ? singleActionIsHold
                        ? "Hold actions stay immediate when double-tap is assigned"
                        : $"Single presses wait up to {DoubleTapWindowMs} ms for a double-tap"
                    : "Choose what this button does";
    }

    void CloseSheet()
    {
        selectedSource = null;
        mouseView.Selected = null;
        sheet.Visible = false;
        buttonsGrid.ColumnStyles[1].Width = 0;
    }

    void RebuildSheet(bool keepScroll)
    {
        if (selectedSource == null) return;
        bool doubleTap = gestureSeg.SelectedIndex == 1;
        string current = doubleTap
            ? editingShift ? shiftDoubleTapBindings.GetValueOrDefault(selectedSource) ?? Inherit : BaseDoubleTapBinding(selectedSource)
            : editingShift ? shiftBindings.GetValueOrDefault(selectedSource) ?? Inherit : BaseBinding(selectedSource);
        sheetList.SetRows(BuildRows(current, sheetSearch.Value.Trim(), false, selectedSource, 0, doubleTap), keepScroll);
    }

    // ── Actions screen ───────────────────────────────────────────────────────────────────────
    Control BuildActionsScreen()
    {
        var grid = new BufferedTable { Dock = DockStyle.Fill, RowCount = 2, ColumnCount = 2 };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, UI.F(456)));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        grid.RowStyles.Add(new RowStyle(SizeType.Absolute, UI.F(92)));
        grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var heading = new Heading { Title = "Actions", Subtitle = "Browse built-in shortcuts or create reusable actions for your buttons.", Dock = DockStyle.Fill, Margin = Padding.Empty };
        grid.Controls.Add(heading, 0, 0);
        grid.SetColumnSpan(heading, 2);
        grid.Controls.Add(BuildNewActionCard(), 0, 1);
        grid.Controls.Add(BuildLibraryCard(), 1, 1);
        return grid;
    }

    Control BuildNewActionCard()
    {
        var card = new Card { Dock = DockStyle.Fill, Margin = new Padding(UI.Px(32), 0, UI.Px(12), UI.Px(32)), Padding = new Padding(UI.Px(24)) };
        var t = Column(UI.Surface);
        var label = UI.TextDim;

        AddRow(t, new TextLabel("Create a custom action", 12f, true), 38);

        AddRow(t, new TextLabel("Name", 9f, true, label), 28);
        nameField = new TextField(null, "e.g. Drag click");
        nameField.ValueChanged += (_, _) => UpdateNewActionForm();
        AddRow(t, nameField, 46, new Padding(0, 0, 0, UI.Px(6)));

        AddRow(t, new TextLabel("Behavior", 9f, true, label), 32);
        typeSeg = new Segmented { Items = new[] { "Hold", "Click", "Shortcut", "PowerShell" } };
        typeSeg.SelectedIndexChanged += (_, _) => UpdateNewActionForm();
        AddRow(t, typeSeg, 46, new Padding(0, 0, 0, UI.Px(6)));

        targetLabel = new TextLabel("Mouse button", 9f, true, label);
        AddRow(t, targetLabel, 32);

        var swap = new Panel { BackColor = UI.Surface };
        targetSeg = new Segmented { Items = new[] { "Left", "Right", "Middle" }, Dock = DockStyle.Top };
        shortcutField = new TextField(null, "e.g. Ctrl + Shift + S") { Dock = DockStyle.Fill, Visible = false };
        shortcutField.ValueChanged += (_, _) => UpdateNewActionForm();
        shortcutField.InputKeyDown += (_, e) => CaptureShortcutKey(e);
        commandField = new TextField(null, "e.g. Add-Type ...") { Dock = DockStyle.Fill, Visible = false };
        commandField.ValueChanged += (_, _) => UpdateNewActionForm();
        recordShortcutButton = new Btn("Record", BtnKind.Secondary) { AutoFit = false, Width = UI.Px(82), Dock = DockStyle.Fill, Visible = false };
        recordShortcutButton.Click += (_, _) =>
        {
            recordingShortcut = true;
            recordShortcutButton.Text = "Listening";
            shortcutField.FocusInput();
            ShowNote("Press the key or key combination to record it. Press Escape to cancel.", UI.TextDim);
        };
        shortcutEntry = new BufferedTable { Dock = DockStyle.Fill, RowCount = 1, ColumnCount = 2, BackColor = UI.Surface };
        shortcutEntry.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        shortcutEntry.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, UI.F(88)));
        shortcutEntry.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        shortcutEntry.Controls.Add(shortcutField, 0, 0);
        shortcutEntry.Controls.Add(recordShortcutButton, 1, 0);
        swap.Controls.Add(targetSeg);
        swap.Controls.Add(shortcutEntry);
        swap.Controls.Add(commandField);
        AddRow(t, swap, 46, new Padding(0, 0, 0, UI.Px(6)));

        note = new TextLabel("", 9f, false, UI.TextDim) { Wrap = true, AutoFit = false };
        AddRow(t, note, 56, new Padding(0, UI.Px(8), 0, 0));

        AddRow(t, new Panel { BackColor = UI.Surface }, 0);   // flexible spacer

        var editorButtons = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, FlowDirection = FlowDirection.LeftToRight, WrapContents = false,
            Margin = Padding.Empty, BackColor = UI.Surface
        };
        saveActionButton = new Btn("Save action", BtnKind.Primary);
        saveActionButton.Click += (_, _) => SaveCustomAction();
        cancelActionButton = new Btn("Cancel edit", BtnKind.Secondary) { Visible = false };
        cancelActionButton.Click += (_, _) => ResetActionEditor();
        editorButtons.Controls.Add(saveActionButton);
        editorButtons.Controls.Add(cancelActionButton);
        AddRow(t, editorButtons, 40);

        card.Controls.Add(t);
        UpdateNewActionForm();
        return card;
    }

    Control BuildLibraryCard()
    {
        var card = new Card { Dock = DockStyle.Fill, Margin = new Padding(UI.Px(12), 0, UI.Px(32), UI.Px(32)), Padding = new Padding(UI.Px(10)) };
        var t = Column(UI.Surface);
        var titleRow = new BufferedTable { Dock = DockStyle.Fill, RowCount = 1, ColumnCount = 2, BackColor = UI.Surface };
        titleRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        titleRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        titleRow.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        titleRow.Controls.Add(new TextLabel("Action library", 12f, true) { PadLeft = UI.Px(12), AutoFit = false }, 0, 0);
        libraryCount = new TextLabel("", 8.5f, false, UI.TextFaint) { AutoFit = true, PadLeft = UI.Px(4) };
        titleRow.Controls.Add(libraryCount, 1, 0);
        AddRow(t, titleRow, 42);

        librarySearch = new TextField(Glyph.Search, "Search actions, categories, or shortcuts");
        librarySearch.ValueChanged += (_, _) => RefreshLibrary();
        AddRow(t, librarySearch, 40, new Padding(UI.Px(6), 0, UI.Px(6), UI.Px(8)));

        libraryScope = new Segmented { Items = new[] { "All", "Built-in", "My actions" } };
        libraryScope.SelectedIndexChanged += (_, _) => RefreshLibrary();
        AddRow(t, libraryScope, 40, new Padding(UI.Px(6), 0, UI.Px(6), UI.Px(8)));

        libraryList = new ItemList { EmptyText = "No actions match your search." };
        libraryList.RowClicked += row =>
        {
            if (row.Tag is string name && customActions.FirstOrDefault(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } action)
                EditCustomAction(action);
        };
        libraryList.DeleteClicked += row =>
        {
            if (row.Tag is not string name) return;
            customActions.RemoveAll(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            foreach (var key in bindings.Where(p => p.Value.Equals(name, StringComparison.OrdinalIgnoreCase)).Select(p => p.Key).ToList()) bindings.Remove(key);
            foreach (var key in shiftBindings.Where(p => p.Value.Equals(name, StringComparison.OrdinalIgnoreCase)).Select(p => p.Key).ToList()) shiftBindings.Remove(key);
            foreach (var key in doubleTapBindings.Where(p => p.Value.Equals(name, StringComparison.OrdinalIgnoreCase)).Select(p => p.Key).ToList()) doubleTapBindings.Remove(key);
            foreach (var key in shiftDoubleTapBindings.Where(p => p.Value.Equals(name, StringComparison.OrdinalIgnoreCase)).Select(p => p.Key).ToList()) shiftDoubleTapBindings.Remove(key);
            if (editingActionName?.Equals(name, StringComparison.OrdinalIgnoreCase) == true) ResetActionEditor();
            SaveConfig();
            SyncWheelDiversion(false);
            RefreshLibrary();
            mouseView.Invalidate();
            SetStatus($"Deleted “{name}”.");
        };
        AddRow(t, libraryList, 0);
        card.Controls.Add(t);
        return card;
    }

    void RefreshLibrary()
    {
        if (libraryList == null) return;
        var rows = BuildRows(editingActionName, librarySearch?.Value.Trim() ?? "", true, null, libraryScope?.SelectedIndex ?? 0);
        libraryList.EmptyText = (librarySearch?.Value.Trim().Length ?? 0) > 0
            ? "No actions match your search."
            : libraryScope?.SelectedIndex == 2 ? "No custom actions yet." : "No actions available.";
        int actionCount = rows.Count(row => row.Kind == RowKind.Item);
        libraryCount.Text = actionCount == 1 ? "1 action" : $"{actionCount} actions";
        libraryList.SetRows(rows, true);
    }

    void UpdateNewActionForm()
    {
        bool keyboard = typeSeg.SelectedIndex == 2;
        bool powershell = typeSeg.SelectedIndex == 3;
        targetSeg.Visible = !keyboard && !powershell;
        shortcutEntry.Visible = keyboard;
        shortcutField.Visible = keyboard;
        recordShortcutButton.Visible = keyboard;
        commandField.Visible = powershell;
        if (!keyboard && recordingShortcut) StopShortcutRecording();
        targetLabel.Text = keyboard ? "Shortcut" : powershell ? "PowerShell command" : "Mouse button";
        if (!recordingShortcut)
        {
            note.ForeColor = UI.TextDim;
            note.Text = typeSeg.SelectedIndex switch
            {
                0 => "Keeps the mouse button pressed for as long as you hold the physical button. Good for dragging.",
                1 => "Sends a single click each time you press the physical button.",
                2 => "Type a shortcut or record a key combination. Win shortcuts may need to be typed manually.",
                _ => "Runs in hidden, non-interactive Windows PowerShell when triggered. Only use commands you trust."
            };
        }
    }

    void CaptureShortcutKey(KeyEventArgs e)
    {
        if (!recordingShortcut) return;

        e.Handled = true;
        e.SuppressKeyPress = true;
        if (e.KeyCode == Keys.Escape)
        {
            StopShortcutRecording();
            ShowNote("Shortcut recording cancelled.", UI.TextDim);
            return;
        }
        if (e.KeyCode is Keys.ControlKey or Keys.LControlKey or Keys.RControlKey or
            Keys.ShiftKey or Keys.LShiftKey or Keys.RShiftKey or
            Keys.Menu or Keys.LMenu or Keys.RMenu)
            return;
        if (e.KeyCode is Keys.Back or Keys.Delete)
        {
            shortcutField.Value = "";
            StopShortcutRecording();
            ShowNote("Shortcut cleared.", UI.TextDim);
            return;
        }

        string? key = ShortcutKeyName(e.KeyCode);
        if (key == null)
        {
            ShowNote("That key cannot be recorded here. You can type its shortcut instead.", UI.Danger);
            return;
        }

        var parts = new List<string>();
        if (e.Control) parts.Add("Ctrl");
        if (e.Alt) parts.Add("Alt");
        if (e.Shift) parts.Add("Shift");
        parts.Add(key);
        shortcutField.Value = string.Join(" + ", parts);
        StopShortcutRecording();
        ShowNote($"Recorded {shortcutField.Value}.", UI.Good);
    }

    static string? ShortcutKeyName(Keys key)
    {
        int value = (int)key;
        if (value >= (int)Keys.A && value <= (int)Keys.Z) return ((char)('A' + value - (int)Keys.A)).ToString();
        if (value >= (int)Keys.D0 && value <= (int)Keys.D9) return ((char)('0' + value - (int)Keys.D0)).ToString();
        if (value >= (int)Keys.NumPad0 && value <= (int)Keys.NumPad9) return ((char)('0' + value - (int)Keys.NumPad0)).ToString();
        if (value >= (int)Keys.F1 && value <= (int)Keys.F24) return "F" + (value - (int)Keys.F1 + 1);
        return key switch
        {
            Keys.Tab => "Tab",
            Keys.Enter => "Enter",
            Keys.Escape => "Esc",
            Keys.Space => "Space",
            Keys.Back => "Backspace",
            Keys.Delete => "Delete",
            Keys.Insert => "Insert",
            Keys.Home => "Home",
            Keys.End => "End",
            Keys.PageUp => "PageUp",
            Keys.PageDown => "PageDown",
            Keys.Left => "Left",
            Keys.Up => "Up",
            Keys.Right => "Right",
            Keys.Down => "Down",
            Keys.PrintScreen => "PrintScreen",
            _ => null
        };
    }

    void StopShortcutRecording()
    {
        recordingShortcut = false;
        if (recordShortcutButton != null) recordShortcutButton.Text = "Record";
    }

    void EditCustomAction(CustomAction action)
    {
        editingActionName = action.Name;
        nameField.Value = action.Name;
        typeSeg.SelectedIndex = action.Type;
        shortcutField.Value = action.Shortcut ?? "";
        commandField.Value = action.PowerShellCommand ?? "";
        int targetIndex = Array.IndexOf(TargetNames, action.MouseTarget);
        targetSeg.SelectedIndex = targetIndex >= 0 ? targetIndex : 0;
        StopShortcutRecording();
        UpdateNewActionForm();
        UpdateEditorButtons();
        ShowNote($"Editing “{action.Name}”. Save to update its existing button assignments.", UI.TextDim);
        RefreshLibrary();
    }

    void ResetActionEditor()
    {
        StopShortcutRecording();
        editingActionName = null;
        nameField.Value = "";
        shortcutField.Value = "";
        commandField.Value = "";
        typeSeg.SelectedIndex = 0;
        targetSeg.SelectedIndex = 0;
        note.ForeColor = UI.TextDim;
        UpdateNewActionForm();
        UpdateEditorButtons();
        RefreshLibrary();
    }

    void UpdateEditorButtons()
    {
        if (saveActionButton == null) return;
        saveActionButton.Text = editingActionName == null ? "Save action" : "Update action";
        cancelActionButton.Visible = editingActionName != null;
    }

    void ShowNote(string text, Color color)
    {
        note.Text = text;
        note.ForeColor = color;
    }

    void SaveCustomAction()
    {
        string name = nameField.Value.Trim();
        int type = typeSeg.SelectedIndex;

        if (name.Length == 0) { ShowNote("Give the action a name first.", UI.Danger); nameField.FocusInput(); return; }
        if (actions.ContainsKey(name)) { ShowNote($"“{name}” is already a built-in action. Pick another name.", UI.Danger); nameField.FocusInput(); return; }
        if (customActions.Any(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase) &&
                                   !a.Name.Equals(editingActionName, StringComparison.OrdinalIgnoreCase)))
        {
            ShowNote($"“{name}” already exists. Pick another name.", UI.Danger);
            nameField.FocusInput();
            return;
        }

        string? mouse = null, key = null, command = null;
        if (type == 2)
        {
            key = shortcutField.Value.Trim();
            if (!TryParseShortcut(key, out _, out var error)) { ShowNote(error ?? "That shortcut isn't valid.", UI.Danger); shortcutField.FocusInput(); return; }
        }
        else if (type == 3)
        {
            command = commandField.Value.Trim();
            if (command.Length == 0) { ShowNote("Enter a PowerShell command first.", UI.Danger); commandField.FocusInput(); return; }
        }
        else mouse = TargetNames[Math.Max(0, targetSeg.SelectedIndex)];

        string? previousName = editingActionName;
        if (previousName != null && !previousName.Equals(name, StringComparison.OrdinalIgnoreCase))
        {
            foreach (var binding in bindings.Where(p => p.Value.Equals(previousName, StringComparison.OrdinalIgnoreCase)).ToList())
                bindings[binding.Key] = name;
            foreach (var binding in shiftBindings.Where(p => p.Value.Equals(previousName, StringComparison.OrdinalIgnoreCase)).ToList())
                shiftBindings[binding.Key] = name;
            foreach (var binding in doubleTapBindings.Where(p => p.Value.Equals(previousName, StringComparison.OrdinalIgnoreCase)).ToList())
                doubleTapBindings[binding.Key] = name;
            foreach (var binding in shiftDoubleTapBindings.Where(p => p.Value.Equals(previousName, StringComparison.OrdinalIgnoreCase)).ToList())
                shiftDoubleTapBindings[binding.Key] = name;
        }
        customActions.RemoveAll(a => a.Name.Equals(previousName ?? name, StringComparison.OrdinalIgnoreCase));
        customActions.Add(new CustomAction(name, type, mouse, key, command));
        if (previousName == null)
        {
            nameField.Value = "";
            shortcutField.Value = "";
            commandField.Value = "";
        }
        else editingActionName = name;
        SaveConfig();

        StopShortcutRecording();
        ShowNote(previousName == null
            ? $"Saved “{name}”. Select it on the Buttons page to assign it."
            : $"Updated “{name}”. Existing button assignments are preserved.", UI.Good);
        UpdateEditorButtons();
        RefreshLibrary();
    }

    // ── shared list content ──────────────────────────────────────────────────────────────────
    // forSource is set when the list is for assigning a button (not the library): it hides actions that make no
    // sense there and, on the shift layer, adds the "Same as base layer" row.
    List<ListRow> BuildRows(string? selectedName, string filter, bool deletable, string? forSource = null, int libraryScopeIndex = 0, bool forDoubleTap = false)
    {
        var all = actions.Values.Concat(customActions.Select(c => c.ToDef())).ToList();
        if (deletable && libraryScopeIndex == 1) all.RemoveAll(a => a.Category == "Custom actions");
        else if (deletable && libraryScopeIndex == 2) all.RemoveAll(a => a.Category != "Custom actions");
        if (forSource != null)
        {
            // A layer switch needs a diverted button that has a press and a release: not the wheel, not left/right click.
            bool cannotShift = forDoubleTap || forSource is ScrollUp or ScrollDown or "Left click" or "Right click";
            if (editingShift || cannotShift) all.RemoveAll(a => a.Name == ShiftHold);
            if (editingShift)
                all.Insert(0, new ActionDef(Inherit, "Layers", "Layer", "Do whatever this button does on the base layer", null, null));
        }
        all = all.Where(a => filter.Length == 0 || UI.Has(a.Name, filter) || UI.Has(a.Category, filter) || UI.Has(a.Detail, filter)).ToList();

        var rows = new List<ListRow>();
        foreach (var category in all.Select(a => a.Category).Distinct()
                     .OrderBy(c => { int i = Array.IndexOf(CategoryOrder, c); return i < 0 ? 99 : i; }))
        {
            rows.Add(new ListRow { Kind = RowKind.Header, Title = category });
            foreach (var a in all.Where(a => a.Category == category).OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase))
                rows.Add(new ListRow
                {
                    Kind = RowKind.Item, Title = a.Name, Subtitle = a.Detail, Tag = a.Name,
                    Selected = a.Name == selectedName,
                    Deletable = deletable && category == "Custom actions"
                });
        }
        return rows;
    }

    string GetDisplayedMapping(string source) =>
        editingShift && shiftBindings.TryGetValue(source, out var over) ? over : BaseBinding(source);

    string GetDisplayedDoubleTapMapping(string source) =>
        editingShift && shiftDoubleTapBindings.TryGetValue(source, out var over) ? over : BaseDoubleTapBinding(source);

    bool IsInheritedInShift(string source) => editingShift && !shiftBindings.ContainsKey(source);

    // ── remapping toggle ─────────────────────────────────────────────────────────────────────
    async void OnRemapToggled(bool enable)
    {
        if (toggling) return;
        toggling = true;
        remapSwitch.Busy = true;
        try
        {
            if (!enable) ReleaseAllHeldTargets();
            bool ok = hidpp != null && await hidpp.SetInterceptionAsync(enable);
            if (ok)
            {
                running = enable;
                SetStatus(running ? "Custom button actions are on." : "Custom buttons are off. The MX Ergo buttons behave natively.");
                SyncWheelDiversion(false);
            }
            else SetStatus("Couldn't change button interception. Is the MX Ergo connected?");
        }
        catch (Exception ex) { SetStatus("Couldn't change button interception: " + ex.Message); }
        finally
        {
            toggling = false;
            remapSwitch.Busy = false;
            remapSwitch.Checked = running;
        }
    }

    // ── button handling ──────────────────────────────────────────────────────────────────────
    // Which action a source runs right now: the shift layer's override while any shift button is held, else the base.
    string ResolveBinding(string source) =>
        shiftHolders.Count > 0 && shiftBindings.TryGetValue(source, out var over) ? over : BaseBinding(source);

    void HandleButton(string source, bool pressed)
    {
        // Always process release, even if interception was disabled meanwhile.
        if (!pressed)
        {
            if (buttonPresses.Remove(source, out var gesture))
            {
                if (gesture.IsDoubleTap)
                    ExecuteAction(source, gesture.ActionName, allowHold: false);
                else
                {
                    if (gesture.IsImmediate) ReleaseSource(source);
                    SchedulePendingTap(source, gesture.ActionName, gesture.DoubleTapActionName!, gesture.IsImmediate);
                }
                return;
            }
            ReleaseSource(source);
            return;
        }

        if (!running || toggling || activeMouseTargets.ContainsKey(source) || pendingLeftClicks.ContainsKey(source) ||
            shiftHolders.Contains(source) || buttonPresses.ContainsKey(source)) return;

        if (pendingTaps.TryGetValue(source, out var pending))
        {
            pendingTaps.Remove(source);
            pending.Timer.Stop();
            pending.Timer.Dispose();
            buttonPresses[source] = new ButtonPress(pending.DoubleTapActionName!, null, true, false);
            return;
        }

        // Resolved once, at press time, so the release below always undoes what this press did even if the
        // layer changed while the button was held.
        string actionName = ResolveBinding(source);
        string doubleTapAction = ResolveDoubleTapBinding(source);
        if (actionName == ShiftHold)
        {
            if (shiftHolders.Count == 0) SetStatus("Shift layer active.");
            shiftHolders.Add(source);
            if (doubleTapAction != "Unassigned")
                buttonPresses[source] = new ButtonPress(actionName, doubleTapAction, false, true);
            return;
        }

        if (doubleTapAction != "Unassigned")
        {
            bool immediate = IsHoldAction(actionName);
            if (immediate) ExecuteAction(source, actionName, allowHold: true);
            buttonPresses[source] = new ButtonPress(actionName, doubleTapAction, false, immediate);
            return;
        }

        ExecuteAction(source, actionName, allowHold: true);
    }

    bool IsHoldAction(string actionName)
    {
        var def = GetActionMap().GetValueOrDefault(actionName);
        return def?.CustomType == 0 || actionName is "Left button (hold)" or "Right button (hold)" or "Middle button (hold)";
    }

    void SchedulePendingTap(string source, string actionName, string doubleTapAction, bool singleActionAlreadyExecuted)
    {
        var timer = new System.Windows.Forms.Timer { Interval = DoubleTapWindowMs };
        var pending = new PendingTap(actionName, doubleTapAction, singleActionAlreadyExecuted, timer);
        timer.Tick += (_, _) =>
        {
            if (!pendingTaps.TryGetValue(source, out var current) || !ReferenceEquals(current, pending)) return;
            pendingTaps.Remove(source);
            timer.Stop();
            timer.Dispose();
            if (!singleActionAlreadyExecuted) ExecuteAction(source, actionName, allowHold: false);
        };
        pendingTaps[source] = pending;
        timer.Start();
    }

    // Runs one action. allowHold is false for sources with no release event (wheel notches), where a
    // "hold" action degrades to a click instead of getting stuck down.
    void ExecuteAction(string source, string actionName, bool allowHold)
    {
        if (actionName == "Unassigned" || actionName == "Precision Mode" || actionName == Inherit || actionName == ShiftHold) return;

        var def = GetActionMap().GetValueOrDefault(actionName);
        if (def == null) return;

        if (def.Kind == "Keyboard shortcut")
        {
            const string prefix = "Keyboard shortcut · ";
            string text = def.Detail.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? def.Detail.Substring(prefix.Length) : def.Detail;
            if (TryParseShortcut(text, out var keys, out _)) SendShortcut(keys);
            return;
        }

        if (def.Kind == "PowerShell")
        {
            if (string.IsNullOrWhiteSpace(def.Command))
            {
                SetStatus("This PowerShell action has no command.");
                return;
            }
            RunPowerShellCommand(def.Command);
            return;
        }

        if (def.Kind == "System key" && SystemKeys.TryGetValue(actionName, out byte systemKey))
        {
            SendSystemKey(systemKey);
            return;
        }

        if (def.Kind == "Mouse wheel")
        {
            // One notch per trigger. The tilt buttons are diverted, so their native horizontal scroll is gone
            // and these actions are what make them scroll sideways again.
            switch (actionName)
            {
                case ScrollUp: SendVerticalScroll(120); break;
                case ScrollDown: SendVerticalScroll(-120); break;
                case ScrollLeft: SendMouseHWheel(-120); break;
                case ScrollRight: SendMouseHWheel(120); break;
            }
            return;
        }

        string? target = null;

        // Type 0 holds; type 1 clicks when the source has no release event.
        if (def.CustomType == 0)
        {
            target = def.Target;
        }
        else if (def.CustomType == 1)
        {
            target = def.Target;
        }
        else
        {
            // Built-in mouse actions.
            switch (actionName)
            {
                case "Left click": target = "Left mouse button"; break;
                case "Right click": target = "Right mouse button"; break;
                case "Middle button": target = "Middle mouse button"; break;
                case "Forward": target = "Forward mouse button"; break;
                case "Back": target = "Back mouse button"; break;
                case "Left button (hold)": target = "Left mouse button"; break;
                case "Right button (hold)": target = "Right mouse button"; break;
                case "Middle button (hold)": target = "Middle mouse button"; break;
            }
        }

        if (string.IsNullOrWhiteSpace(target)) return;

        if (allowHold && actionName == "Left click")
        {
            ScheduleLeftClickOrHold(source);
            return;
        }

        if (!allowHold)
        {
            if (target.Equals("Left mouse button", StringComparison.OrdinalIgnoreCase))
                SendLeftClick();
            else
            {
                SendMouseTarget(target, true);
                SendMouseTarget(target, false);
            }
        }
        else
        {
            BeginMouseTargetHold(source, target);
        }
    }

    void ScheduleLeftClickOrHold(string source)
    {
        var timer = new System.Windows.Forms.Timer { Interval = LeftClickHoldThresholdMs };
        pendingLeftClicks[source] = timer;
        timer.Tick += (_, _) =>
        {
            if (!pendingLeftClicks.Remove(source, out var current) || !ReferenceEquals(current, timer)) return;
            timer.Stop();
            timer.Dispose();
            BeginMouseTargetHold(source, "Left mouse button");
        };
        timer.Start();
    }

    void BeginMouseTargetHold(string source, string target)
    {
        // Remember the target per source (before sending down) so the release cannot hit a different button.
        activeMouseTargets[source] = target;
        int count = heldTargetCounts.GetValueOrDefault(target);
        heldTargetCounts[target] = count + 1;
        if (count == 0) SendMouseTarget(target, true);
    }

    void RunPowerShellCommand(string command)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-NonInteractive");
        startInfo.ArgumentList.Add("-Command");
        startInfo.ArgumentList.Add(command);

        try
        {
            using var process = Process.Start(startInfo);
            if (process == null) SetStatus("Could not start Windows PowerShell.");
        }
        catch (Win32Exception ex)
        {
            SetStatus($"Could not start Windows PowerShell: {ex.Message}");
        }
        catch (InvalidOperationException ex)
        {
            SetStatus($"Could not start Windows PowerShell: {ex.Message}");
        }
    }

    // ── scroll wheel ─────────────────────────────────────────────────────────────────────────
    // While the wheel is diverted the mouse sends no native scroll, so every movement arrives here as a delta in
    // notches (positive = up; one event per notch on the MX Ergo). A source is "Scroll up" or "Scroll down" by direction.
    //  • Bound to a scroll action (including the default, which is itself): re-injected one notch per event, so
    //    scrolling feels the same, and binding Scroll up to "Scroll down" inverts the wheel.
    //  • Bound to anything else: runs once per full notch, so a fast spin repeats it and a fingertip nudge doesn't.
    void HandleWheel(int delta)
    {
        if (delta == 0) return;
        if (invertScroll) delta = -delta;
        int mult = Math.Max(1, hidpp?.WheelMultiplier ?? 1);
        int dir = Math.Sign(delta);
        string source = dir > 0 ? ScrollUp : ScrollDown;

        // Not remapping (switched off, or mid-toggle): behave like an ordinary wheel.
        string action = !running || toggling ? source : ResolveBinding(source);

        if (action == ScrollUp || action == ScrollDown)
        {
            wheelAccum = 0;
            wheelInject += Math.Abs(delta) * 120 * (action == ScrollUp ? 1 : -1);
            int send = wheelInject / mult;
            wheelInject -= send * mult;
            if (send != 0) SendVerticalScroll(send);
            return;
        }

        wheelInject = 0;
        if (action == "Unassigned" || action == Inherit || action == ShiftHold) { wheelAccum = 0; return; }

        if (wheelAccum != 0 && Math.Sign(wheelAccum) != dir) wheelAccum = 0;   // turned round: start counting again
        wheelAccum += delta;
        while (Math.Abs(wheelAccum) >= mult)
        {
            wheelAccum -= dir * mult;
            ExecuteAction(source, action, allowHold: false);
        }
    }

    // The wheel only needs diverting when something would actually change; otherwise Windows keeps scrolling it
    // natively and this app is out of the loop. Both layers count, but the shift layer only matters if some
    // button is set to switch to it.
    bool WheelNeeded()
    {
        if (invertScroll || smoothScrolling) return true;
        bool shiftReachable = DivertedButtons.Any(b => BaseBinding(b) == ShiftHold);
        foreach (var source in new[] { ScrollUp, ScrollDown })
        {
            if (BaseBinding(source) != source) return true;
            if (shiftReachable && shiftBindings.TryGetValue(source, out var over) && over != source) return true;
        }
        return false;
    }

    void SendVerticalScroll(int amount)
    {
        if (amount == 0) return;
        if (!smoothScrolling)
        {
            SendMouseWheel(amount);
            return;
        }

        int steps = Math.Min(4, Math.Abs(amount));
        int part = amount / steps, remainder = amount % steps;
        for (int i = 0; i < steps; i++)
            smoothScrollSteps.Enqueue(part + (i < Math.Abs(remainder) ? Math.Sign(remainder) : 0));
        smoothScrollTimer.Start();
    }

    void FlushSmoothScroll()
    {
        if (smoothScrollSteps.Count == 0) return;
        int remaining = 0;
        while (smoothScrollSteps.Count > 0) remaining += smoothScrollSteps.Dequeue();
        smoothScrollTimer.Stop();
        if (remaining != 0) SendMouseWheel(remaining);
    }

    // Brings the device in line with WheelNeeded(). Calls made while one is in flight are coalesced into a re-run.
    async void SyncWheelDiversion(bool warn)
    {
        if (wheelSyncRunning) { wheelSyncAgain = true; return; }
        wheelSyncRunning = true;
        try
        {
            do
            {
                wheelSyncAgain = false;
                var dev = hidpp;
                if (dev == null) break;
                bool need = (running && WheelNeeded()) || invertScroll || smoothScrolling;
                bool ok = await dev.SetWheelDiversionAsync(need);
                if (need && warn && badge.State == BadgeState.Connected)
                {
                    if (!dev.WheelSupported) SetStatus("This MX Ergo doesn't expose the wheel feature (0x2130), so the scroll wheel can't be rebound.");
                    else if (!ok) SetStatus("Couldn't take over the scroll wheel; it keeps scrolling normally.");
                }
                if (!need) { wheelAccum = 0; wheelInject = 0; }
            } while (wheelSyncAgain);
        }
        catch { }
        finally { wheelSyncRunning = false; }
    }

    void ReleaseSource(string source)
    {
        if (shiftHolders.Remove(source) && shiftHolders.Count == 0) SetStatus("Shift layer released.");
        if (pendingLeftClicks.Remove(source, out var pendingClick))
        {
            pendingClick.Stop();
            pendingClick.Dispose();
            SendLeftClick();
            return;
        }
        if (!activeMouseTargets.Remove(source, out var target)) return;
        int count = heldTargetCounts.GetValueOrDefault(target) - 1;
        if (count <= 0)
        {
            heldTargetCounts.Remove(target);
            SendMouseTarget(target, false);
        }
        else heldTargetCounts[target] = count;
    }

    // Safe to call repeatedly: releases every held synthetic target, drops the shift layer and clears all bookkeeping.
    void ReleaseAllHeldTargets()
    {
        var targets = heldTargetCounts.Keys.ToList();
        activeMouseTargets.Clear();
        heldTargetCounts.Clear();
        shiftHolders.Clear();
        buttonPresses.Clear();
        foreach (var timer in pendingLeftClicks.Values)
        {
            timer.Stop();
            timer.Dispose();
        }
        pendingLeftClicks.Clear();
        foreach (var pending in pendingTaps.Values)
        {
            pending.Timer.Stop();
            pending.Timer.Dispose();
        }
        pendingTaps.Clear();
        wheelAccum = 0; wheelInject = 0;
        foreach (var target in targets) SendMouseTarget(target, false);
    }

    // ── keyboard shortcuts ───────────────────────────────────────────────────────────────────
    // Sent as real key events rather than SendKeys, because SendKeys cannot press the Windows key. That is why
    // "Screenshot" (Win + Shift + S) and "Task view" (Win + Tab) used to do nothing.
    static readonly Dictionary<string, byte> KeyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ctrl"] = 0x11, ["control"] = 0x11, ["shift"] = 0x10, ["alt"] = 0x12, ["win"] = 0x5B, ["windows"] = 0x5B,
        ["tab"] = 0x09, ["enter"] = 0x0D, ["return"] = 0x0D, ["esc"] = 0x1B, ["escape"] = 0x1B, ["space"] = 0x20,
        ["backspace"] = 0x08, ["delete"] = 0x2E, ["del"] = 0x2E, ["insert"] = 0x2D, ["home"] = 0x24, ["end"] = 0x23,
        ["pageup"] = 0x21, ["pgup"] = 0x21, ["pagedown"] = 0x22, ["pgdn"] = 0x22,
        ["left"] = 0x25, ["up"] = 0x26, ["right"] = 0x27, ["down"] = 0x28, ["printscreen"] = 0x2C, ["prtsc"] = 0x2C,
    };

    static bool TryParseShortcut(string text, out List<byte> keys, out string? error)
    {
        keys = new List<byte>();
        error = null;
        var parts = text.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) { error = "Enter a shortcut, like Ctrl + Shift + S."; return false; }

        foreach (var part in parts)
        {
            char c = part[0];
            if (KeyNames.TryGetValue(part, out var vk)) keys.Add(vk);
            else if (part.Length == 1 && ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9')))
                keys.Add((byte)char.ToUpperInvariant(c));
            else if ((c == 'F' || c == 'f') && int.TryParse(part.Substring(1), out int n) && n >= 1 && n <= 24)
                keys.Add((byte)(0x6F + n));
            else { error = $"Don't recognise “{part}”. Try Ctrl, Shift, Alt, Win, a letter, a number or F1–F24."; return false; }
        }
        return true;
    }

    static uint ExtendedFlag(byte vk) => (vk >= 0x21 && vk <= 0x28) || vk == 0x2D || vk == 0x2E || vk == 0x5B ? 1u : 0u;

    static void SendShortcut(List<byte> keys)
    {
        foreach (var k in keys) keybd_event(k, 0, ExtendedFlag(k), UIntPtr.Zero);
        for (int i = keys.Count - 1; i >= 0; i--) keybd_event(keys[i], 0, ExtendedFlag(keys[i]) | 2u, UIntPtr.Zero);
    }

    static readonly Dictionary<string, byte> SystemKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Volume down"] = 0xAE,
        ["Volume up"] = 0xAF,
        ["Mute volume"] = 0xAD,
        ["Next track"] = 0xB0,
        ["Previous track"] = 0xB1,
        ["Stop playback"] = 0xB2,
        ["Play / pause"] = 0xB3,
    };

    static void SendSystemKey(byte key)
    {
        const uint extended = 1u;
        keybd_event(key, 0, extended, UIntPtr.Zero);
        keybd_event(key, 0, extended | 2u, UIntPtr.Zero);
    }

    void SendMouseTarget(string? target, bool down)
    {
        string name = target ?? "";

        uint flag;
        uint data = 0;

        if (name.StartsWith("Left", StringComparison.OrdinalIgnoreCase))
            flag = down ? 0x0002u : 0x0004u;
        else if (name.StartsWith("Right", StringComparison.OrdinalIgnoreCase))
            flag = down ? 0x0008u : 0x0010u;
        else if (name.StartsWith("Middle", StringComparison.OrdinalIgnoreCase))
            flag = down ? 0x0020u : 0x0040u;
        else if (name.StartsWith("Forward", StringComparison.OrdinalIgnoreCase))
        {
            flag = down ? 0x0080u : 0x0100u;
            data = 2; // XBUTTON2
        }
        else if (name.StartsWith("Back", StringComparison.OrdinalIgnoreCase))
        {
            flag = down ? 0x0080u : 0x0100u;
            data = 1; // XBUTTON1
        }
        else
            return;

        mouse_event(flag, 0, 0, data, UIntPtr.Zero);
    }

    void SendLeftClick()
    {
        var inputs = new[]
        {
            new NativeInput { Type = 0, Data = new NativeInputUnion { Mouse = new NativeMouseInput { Flags = 0x0002 } } },
            new NativeInput { Type = 0, Data = new NativeInputUnion { Mouse = new NativeMouseInput { Flags = 0x0004 } } }
        };
        uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<NativeInput>());
        if (sent == inputs.Length) return;

        if (sent > 0) SendMouseTarget("Left mouse button", false);
        SetStatus("Windows could not inject the left click.");
    }

    // MOUSEEVENTF_WHEEL; 120 = one notch forward (up). Smaller amounts are fine and give smooth scrolling.
    static void SendMouseWheel(int amount) => mouse_event(0x0800, 0, 0, unchecked((uint)amount), UIntPtr.Zero);

    // MOUSEEVENTF_HWHEEL; positive = right.
    static void SendMouseHWheel(int amount) => mouse_event(0x1000, 0, 0, unchecked((uint)amount), UIntPtr.Zero);

    [DllImport("user32.dll")]
    static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

    [DllImport("user32.dll")]
    static extern void mouse_event(uint dwFlags, uint dx, uint dy, uint dwData, UIntPtr dwExtraInfo);

    [DllImport("user32.dll", SetLastError = true)]
    static extern uint SendInput(uint cInputs, NativeInput[] pInputs, int cbSize);

    [StructLayout(LayoutKind.Sequential)]
    struct NativeInput
    {
        public uint Type;
        public NativeInputUnion Data;
    }

    [StructLayout(LayoutKind.Explicit)]
    struct NativeInputUnion
    {
        [FieldOffset(0)] public NativeMouseInput Mouse;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct NativeMouseInput
    {
        public int Dx;
        public int Dy;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public UIntPtr ExtraInfo;
    }

    // ── bindings & catalog ───────────────────────────────────────────────────────────────────
    // The base-layer action for a source: the user's choice, else the default.
    string BaseBinding(string source) =>
        bindings.TryGetValue(source, out var v) ? v : DefaultMappings.GetValueOrDefault(source, "Unassigned");

    string BaseDoubleTapBinding(string source) =>
        doubleTapBindings.TryGetValue(source, out var v) ? v : "Unassigned";

    string ResolveDoubleTapBinding(string source) =>
        shiftHolders.Count > 0 && shiftDoubleTapBindings.TryGetValue(source, out var over) ? over : BaseDoubleTapBinding(source);

    Dictionary<string, ActionDef> GetActionMap()
    {
        var map = new Dictionary<string, ActionDef>(actions);
        foreach (var custom in customActions) map[custom.Name] = custom.ToDef();
        return map;
    }

    // Drops bindings that point at an action which no longer exists (deleted, or removed from the catalog).
    void PruneBindings()
    {
        var known = GetActionMap();
        foreach (var key in bindings.Where(p => !known.ContainsKey(p.Value)).Select(p => p.Key).ToList())
            bindings.Remove(key);
        foreach (var key in shiftBindings.Where(p => !known.ContainsKey(p.Value)).Select(p => p.Key).ToList())
            shiftBindings.Remove(key);
        foreach (var key in doubleTapBindings.Where(p => !known.ContainsKey(p.Value)).Select(p => p.Key).ToList())
            doubleTapBindings.Remove(key);
        foreach (var key in shiftDoubleTapBindings.Where(p => !known.ContainsKey(p.Value)).Select(p => p.Key).ToList())
            shiftDoubleTapBindings.Remove(key);
    }

    void BuildActionCatalog()
    {
        // Layers
        Add(ShiftHold, "Layers", "Layer", "Hold to use the Shift layer's actions on every other button");
        // Recommended
        Add("Forward", "Recommended", "Mouse button", "Browser forward");
        Add("Back", "Recommended", "Mouse button", "Browser back");
        Add("Paste", "Recommended", "Keyboard shortcut", "Ctrl + V");
        Add("Redo", "Recommended", "Keyboard shortcut", "Ctrl + Y");
        // Media
        Add("Volume down", "Media", "System key", "Decrease system volume");
        Add("Mute volume", "Media", "System key", "Mute or unmute system audio");
        Add("Next track", "Media", "System key", "Skip to the next track");
        Add("Play / pause", "Media", "System key", "Toggle playback");
        Add("Previous track", "Media", "System key", "Return to the previous track");
        Add("Stop playback", "Media", "System key", "Stop media playback");
        Add("Volume up", "Media", "System key", "Increase system volume");
        // Mouse
        Add("Left click", "Mouse", "Mouse button", "Left click; hold the source to drag");
        Add("Right click", "Mouse", "Mouse button", "Right mouse button click");
        Add("Middle button", "Mouse", "Mouse button", "Middle click");
        Add("Left button (hold)", "Mouse", "Mouse button", "Holds the left button while pressed");
        Add("Right button (hold)", "Mouse", "Mouse button", "Holds the right button while pressed");
        Add("Middle button (hold)", "Mouse", "Mouse button", "Holds the middle button while pressed");
        Add(ScrollUp, "Mouse", "Mouse wheel", "Scrolls up");
        Add(ScrollDown, "Mouse", "Mouse wheel", "Scrolls down");
        Add(ScrollLeft, "Mouse", "Mouse wheel", "Scrolls left");
        Add(ScrollRight, "Mouse", "Mouse wheel", "Scrolls right");
        // Keyboard
        Add("Copy", "Keyboard", "Keyboard shortcut", "Ctrl + C");
        Add("Cut", "Keyboard", "Keyboard shortcut", "Ctrl + X");
        Add("Find", "Keyboard", "Keyboard shortcut", "Ctrl + F");
        Add("New tab", "Keyboard", "Keyboard shortcut", "Ctrl + T");
        Add("Close tab", "Keyboard", "Keyboard shortcut", "Ctrl + W");
        Add("Reopen closed tab", "Keyboard", "Keyboard shortcut", "Ctrl + Shift + T");
        Add("Save", "Keyboard", "Keyboard shortcut", "Ctrl + S");
        Add("Undo", "Keyboard", "Keyboard shortcut", "Ctrl + Z");
        Add("Select all", "Keyboard", "Keyboard shortcut", "Ctrl + A");
        // Windows
        Add("Clipboard history", "Windows", "Keyboard shortcut", "Win + V");
        Add("Close window", "Windows", "Keyboard shortcut", "Alt + F4");
        Add("Lock PC", "Windows", "Keyboard shortcut", "Win + L");
        Add("Open Run", "Windows", "Keyboard shortcut", "Win + R");
        Add("Show desktop", "Windows", "Keyboard shortcut", "Win + D");
        Add("Switch app", "Windows", "Keyboard shortcut", "Alt + Tab");
        Add("Task view", "Windows", "Keyboard shortcut", "Win + Tab");
        Add("Windows Settings", "Windows", "Keyboard shortcut", "Win + I");
        Add("Windows Explorer", "Windows", "Keyboard shortcut", "Win + E");
        Add("Screenshot", "Windows", "Keyboard shortcut", "Win + Shift + S");
        // Utility
        Add("Unassigned", "Utility", "Utility", "Do nothing");
    }

    void Add(string name, string category, string kind, string detail) => actions[name] = new ActionDef(name, category, kind, detail, null, null);

    // ── persistence ──────────────────────────────────────────────────────────────────────────
    void SaveConfig()
    {
        try
        {
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(configPath)!);
            System.IO.File.WriteAllText(configPath, JsonSerializer.Serialize(new Config
            {
                Bindings = bindings,
                ShiftBindings = shiftBindings,
                DoubleTapBindings = doubleTapBindings,
                ShiftDoubleTapBindings = shiftDoubleTapBindings,
                CustomActions = customActions,
                PointerSpeedPercent = configuredPointerSpeed,
                InvertScroll = invertScroll,
                SmoothScrolling = smoothScrolling
            }, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    void LoadConfig()
    {
        try
        {
            if (!System.IO.File.Exists(configPath)) return;
            var c = JsonSerializer.Deserialize<Config>(System.IO.File.ReadAllText(configPath));
            if (c?.Bindings != null) foreach (var x in c.Bindings) bindings[x.Key] = x.Value;
            if (c?.ShiftBindings != null) foreach (var x in c.ShiftBindings) shiftBindings[x.Key] = x.Value;
            if (c?.DoubleTapBindings != null) foreach (var x in c.DoubleTapBindings) doubleTapBindings[x.Key] = x.Value;
            if (c?.ShiftDoubleTapBindings != null) foreach (var x in c.ShiftDoubleTapBindings) shiftDoubleTapBindings[x.Key] = x.Value;
            if (c?.CustomActions != null) customActions.AddRange(c.CustomActions);
            if (c?.PointerSpeedPercent is >= 0 and <= 100) configuredPointerSpeed = c.PointerSpeedPercent;
            invertScroll = c?.InvertScroll ?? false;
            smoothScrolling = c?.SmoothScrolling ?? false;
        }
        catch { }
    }
}

sealed record ButtonPress(string ActionName, string? DoubleTapActionName, bool IsDoubleTap, bool IsImmediate);
sealed record PendingTap(string ActionName, string DoubleTapActionName, bool SingleActionAlreadyExecuted, System.Windows.Forms.Timer Timer);

public record ActionDef(string Name, string Category, string Kind, string Detail, int? CustomType, string? Target, string? Command = null);

public sealed class CustomAction
{
    public string Name { get; set; } = ""; public int Type { get; set; } public string? MouseTarget { get; set; } public string? Shortcut { get; set; } public string? PowerShellCommand { get; set; }
    public CustomAction() { }
    public CustomAction(string n, int t, string? m, string? k, string? command) { Name = n; Type = t; MouseTarget = m; Shortcut = k; PowerShellCommand = command; }
    public string Description => Type == 2 ? "Keyboard shortcut · " + Shortcut : Type == 3 ? "PowerShell · " + PowerShellCommand : (Type == 0 ? "Hold native " : "Click native ") + MouseTarget;
    public ActionDef ToDef() => Type == 3
        ? new ActionDef(Name, "Custom actions", "PowerShell", Description, Type, null, PowerShellCommand)
        : new ActionDef(Name, "Custom actions", Type == 2 ? "Keyboard shortcut" : "Mouse button", Description, Type, MouseTarget);
}

public sealed class Config
{
    public Dictionary<string, string> Bindings { get; set; } = new();
    public Dictionary<string, string> ShiftBindings { get; set; } = new();   // absent in older configs: loads empty
    public Dictionary<string, string> DoubleTapBindings { get; set; } = new();
    public Dictionary<string, string> ShiftDoubleTapBindings { get; set; } = new();
    public List<CustomAction> CustomActions { get; set; } = new();
    public int? PointerSpeedPercent { get; set; }
    public bool? InvertScroll { get; set; }
    public bool? SmoothScrolling { get; set; }
}
