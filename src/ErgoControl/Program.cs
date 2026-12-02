using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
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
    readonly Dictionary<string, string> tripleTapBindings = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, string> shiftTripleTapBindings = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, AppBindingProfile> appProfiles = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, DiscoveredApplication> discoveredApplications = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> runningAppProfileKeys = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> runningProfileConflicts = new(StringComparer.OrdinalIgnoreCase);
    readonly AppBindingProfile runningAppProfile = new();
    // Sources currently holding "Shift layer (hold)". The shift layer is active while this is non-empty.
    readonly HashSet<string> shiftHolders = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, ButtonPress> buttonPresses = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, PendingTap> pendingTaps = new(StringComparer.OrdinalIgnoreCase);
    readonly List<CustomAction> customActions = new();
    readonly Dictionary<string, ActionDef> actions = new();
    // Synthetic mouse targets held on behalf of each physical source, plus how many sources hold each target.
    readonly Dictionary<string, string> activeMouseTargets = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, int> heldTargetCounts = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, List<byte>> activeShortcutHolds = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, List<byte>> toggledShortcutHolds = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<byte, int> heldShortcutKeyCounts = new();
    readonly Dictionary<string, System.Windows.Forms.Timer> pendingLeftClicks = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, System.Windows.Forms.Timer> timedMouseReleases = new(StringComparer.OrdinalIgnoreCase);
    int timedMouseReleaseSequence;
    bool allowExit;
    bool editingShift;                       // which layer the Buttons screen is editing
    string? editingAppProfile;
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
    readonly System.Windows.Forms.Timer appProfileTimer = new() { Interval = 2000 };
    string lastAppProfileConflict = "";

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
    const string UseGlobalBinding = "Use global binding";
    const string AppBaseLayer = "\u0001app-base-layer";
    const int DoubleTapWindowMs = 300;
    const int LeftClickHoldThresholdMs = 150;
    const int SyntheticClickDurationMs = 50;
    static readonly string[] DivertedButtons = { "Middle button", "Back", "Forward", "Precision Mode", "Wheel tilt left", "Wheel tilt right" };
    static readonly Dictionary<string, string> FriendlyAppNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["brave"] = "Brave",
        ["chrome"] = "Google Chrome",
        ["code"] = "Visual Studio Code",
        ["discord"] = "Discord",
        ["excel"] = "Microsoft Excel",
        ["firefox"] = "Mozilla Firefox",
        ["msedge"] = "Microsoft Edge",
        ["notepad"] = "Notepad",
        ["outlook"] = "Microsoft Outlook",
        ["powerpnt"] = "Microsoft PowerPoint",
        ["spotify"] = "Spotify",
        ["teams"] = "Microsoft Teams",
        ["vlc"] = "VLC media player",
        ["winword"] = "Microsoft Word"
    };

    static readonly string[] CategoryOrder = { "Layers", "Recommended", "Media", "Mouse", "Keyboard", "Windows", "Utility", "Custom actions" };

    // ── UI ───────────────────────────────────────────────────────────────────────────────────
    string currentScreen = "Buttons";
    string? selectedSource;
    bool appProfilesOpen;
    bool applicationsScanned;
    bool showMoreApplications;
    readonly HashSet<string> appProfileSelection = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, AppProfileActivationCondition> appProfileActivationSelection = new(StringComparer.OrdinalIgnoreCase);

    ConnectionBadge badge = null!;
    FooterBar footer = null!;
    NavItem navButtons = null!, navActions = null!, navSettings = null!;
    Control buttonsScreen = null!, actionsScreen = null!, settingsScreen = null!;
    Control appProfilesScreen = null!;
    TableLayoutPanel contentHost = null!;
    MouseView mouseView = null!;
    BufferedTable buttonsGrid = null!;
    Sheet sheet = null!;
    Heading sheetHeading = null!;
    TextField sheetSearch = null!;
    ItemList sheetList = null!;
    Segmented gestureSeg = null!;
    FlowLayoutPanel appProfileStrip = null!;
    readonly ToolTip appProfileToolTip = new();
    AppList appList = null!;
    TextField appSearch = null!;
    Heading appListHeading = null!;
    Btn showMoreAppsButton = null!, confirmAppsButton = null!;

    ItemList libraryList = null!;
    TextField librarySearch = null!;
    TextField nameField = null!, shortcutField = null!, commandField = null!;
    BufferedTable shortcutEntry = null!;
    Segmented layerSeg = null!;
    Segmented shortcutBehaviorChoice = null!;
    ChoiceCards typeChoice = null!;
    KeyCaps keyCaps = null!;
    BufferedTable shortcutBlock = null!;
    TextLabel editorTitle = null!;
    Btn testButton = null!, assignButton = null!;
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
    IntPtr shortcutCaptureHook;
    readonly LowLevelKeyboardProc shortcutCaptureHookProc;
    readonly HashSet<Keys> pressedShortcutModifiers = new();
    readonly HashSet<string> recordedShortcutModifiers = new(StringComparer.OrdinalIgnoreCase);

    public MainForm()
    {
        shortcutCaptureHookProc = ShortcutCaptureHookCallback;
        UI.Scale = DeviceDpi / 96f;
        AutoScaleMode = AutoScaleMode.None;
        KeyPreview = true;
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
        appProfileTimer.Tick += (_, _) => RefreshRunningAppProfiles();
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
                footer.SetConnected(connected);
                if (!connected) ReleaseAllHeldTargets();
                else
                {
                    SetStatus("Connected.");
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
            BeginInvoke(new Action(() => footer.SetBatteryStatus(percentage, charging)));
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
            RefreshRunningAppProfiles();
            appProfileTimer.Start();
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
            StopShortcutRecording();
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
                appProfileTimer.Stop();
                appProfileTimer.Dispose();
                hidpp?.Dispose();
                foreach (var app in discoveredApplications.Values)
                    app.IconImage?.Dispose();
                discoveredApplications.Clear();
                SaveConfig();
            }
        };
        Deactivate += (_, _) =>
        {
            if (recordingShortcut) StopShortcutRecording();
        };
    }

    // ── window chrome ────────────────────────────────────────────────────────────────────────
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
    const int WhKeyboardLl = 13;
    const int WmKeyDown = 0x0100, WmKeyUp = 0x0101, WmSysKeyDown = 0x0104, WmSysKeyUp = 0x0105;
    delegate IntPtr LowLevelKeyboardProc(int code, IntPtr wParam, IntPtr lParam);
    [StructLayout(LayoutKind.Sequential)]
    struct LowLevelKeyboardInput
    {
        public uint VkCode;
        public uint ScanCode;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }
    [DllImport("user32.dll", SetLastError = true)]
    static extern IntPtr SetWindowsHookEx(int hookId, LowLevelKeyboardProc callback, IntPtr module, uint threadId);
    [DllImport("user32.dll", SetLastError = true)]
    static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")]
    static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr GetModuleHandle(string? moduleName);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll", SetLastError = true)] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
    delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);
    [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr hwnd, EnumWindowsProc callback, IntPtr lParam);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern int GetApplicationUserModelId(IntPtr process, ref uint applicationUserModelIdLength, StringBuilder? applicationUserModelId);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    static extern int SHCreateItemFromParsingName(string path, IntPtr bindContext, ref Guid interfaceId, out IShellItemImageFactory imageFactory);
    [DllImport("shell32.dll", PreserveSig = true)]
    static extern int SHGetPropertyStoreForWindow(IntPtr window, ref Guid interfaceId, out IPropertyStore propertyStore);
    [DllImport("ole32.dll")]
    static extern int PropVariantClear(ref NativePropVariant value);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr handle);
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

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (recordingShortcut)
        {
            CaptureShortcutKey(e);
            return;
        }
        base.OnKeyDown(e);
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        if (recordingShortcut)
        {
            CaptureShortcutModifierKeyUp(e);
            e.Handled = true;
            e.SuppressKeyPress = true;
            return;
        }
        base.OnKeyUp(e);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (recordingShortcut && msg.Msg is (0x0100 or 0x0104))
        {
            var keyEvent = new KeyEventArgs(keyData);
            CaptureShortcutKey(keyEvent);
            if (keyEvent.Handled) return true;
        }
        if (keyData == Keys.Escape && appProfilesOpen)
        {
            ShowScreen(currentScreen);
            return true;
        }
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
        if (runningProfileConflicts.Count > 0)
            SetStatus("Conflicting open app profiles. Their conflicting bindings use global actions; edit a profile or close an app to resolve.");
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
        var bar = new BufferedTable { Dock = DockStyle.Fill, RowCount = 2, ColumnCount = 4, BottomBorder = true };
        bar.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        bar.RowStyles.Add(new RowStyle(SizeType.Absolute, UI.Px(1)));
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, UI.F(32)));
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        var title = new TextLabel("MX Ergo", 15f, true) { Margin = new Padding(0, 0, UI.Px(16), 0), Anchor = AnchorStyles.Left };
        badge = new ConnectionBadge("Looking for your mouse…") { Anchor = AnchorStyles.Left };

        bar.Controls.Add(title, 1, 0);
        bar.Controls.Add(badge, 2, 0);
        bar.Controls.Add(BuildAppProfileBar(), 3, 0);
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
        side.RowStyles.Add(new RowStyle(SizeType.Absolute, UI.F(36)));

        var nav = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false,
            Padding = Padding.Empty, Margin = Padding.Empty, BackColor = UI.Bg
        };
        navButtons = new NavItem("Buttons", Glyph.Mouse) { Width = UI.Px(184), Margin = new Padding(0, 0, 0, UI.Px(4)) };
        navActions = new NavItem("Actions", Glyph.Bolt) { Width = UI.Px(184), Margin = new Padding(0, 0, 0, UI.Px(4)) };
        navSettings = new NavItem("Settings", Glyph.Settings) { Width = UI.Px(184), Margin = Padding.Empty };
        navButtons.Click += (_, _) => ShowScreen("Buttons");
        navActions.Click += (_, _) => ShowScreen("Actions");
        navSettings.Click += (_, _) => ShowScreen("Settings");
        nav.Controls.Add(navButtons);
        nav.Controls.Add(navActions);
        nav.Controls.Add(navSettings);

        side.Controls.Add(nav, 0, 0);

        var closeApp = new Btn("Close App", BtnKind.Ghost, Glyph.Close)
        {
            Dock = DockStyle.Fill,
            Margin = Padding.Empty,
            TextLeftAligned = true
        };
        closeApp.Click += (_, _) => ExitApplication();
        side.Controls.Add(closeApp, 0, 1);

        buttonsScreen = BuildButtonsScreen();
        actionsScreen = BuildActionsScreen();
        settingsScreen = BuildSettingsScreen();
        appProfilesScreen = BuildAppProfilesScreen();

        contentHost = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            Margin = Padding.Empty,
            Padding = new Padding(0, UI.Px(12), 0, 0),
            ColumnCount = 2,
            RowCount = 1,
            BackColor = UI.Bg
        };
        contentHost.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        contentHost.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 0));
        contentHost.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        foreach (Control screen in new[] { buttonsScreen, actionsScreen, settingsScreen })
        {
            screen.Dock = DockStyle.Fill;
            contentHost.Controls.Add(screen, 0, 0);
        }
        appProfilesScreen.Dock = DockStyle.Fill;
        appProfilesScreen.Visible = false;
        contentHost.Controls.Add(appProfilesScreen, 1, 0);
        body.Controls.Add(side, 0, 0);
        body.Controls.Add(contentHost, 1, 0);
        return body;
    }

    void ShowScreen(string screen)
    {
        if (appProfilesOpen && HasPendingAppProfileChanges())
        {
            DialogResult result = MessageBox.Show(this,
                "Save app profile changes before leaving this page?",
                "Unsaved app profile changes",
                MessageBoxButtons.YesNoCancel,
                MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button1);
            if (result == DialogResult.Cancel) return;
            if (result == DialogResult.Yes)
                SaveAppProfileChanges();
            else
            {
                RefreshAppProfileManagerLists();
                CloseAppProfiles();
            }
        }
        else if (appProfilesOpen)
            CloseAppProfiles();

        currentScreen = screen;
        navButtons.Selected = screen == "Buttons";
        navActions.Selected = screen == "Actions";
        navSettings.Selected = screen == "Settings";
        buttonsScreen.Visible = screen == "Buttons";
        actionsScreen.Visible = screen == "Actions";
        settingsScreen.Visible = screen == "Settings";
        if (screen == "Actions") RefreshLibrary();
        else if (screen == "Buttons") mouseView.Invalidate();
    }

    int PendingAppProfileChangeCount()
    {
        var selected = SelectedAppProfileKeys();
        int changes = discoveredApplications.Keys.Count(key => appProfiles.ContainsKey(key) != selected.Contains(key));
        foreach (string key in selected)
            if (appProfiles.TryGetValue(key, out var profile) &&
                appProfileActivationSelection.GetValueOrDefault(key, profile.ActivationCondition) != profile.ActivationCondition)
                changes++;
        return changes;
    }

    bool HasPendingAppProfileChanges() => appList != null && PendingAppProfileChangeCount() > 0;

    HashSet<string> SelectedAppProfileKeys() =>
        new(appProfileSelection, StringComparer.OrdinalIgnoreCase);

    // ── Buttons screen ───────────────────────────────────────────────────────────────────────
    Control BuildButtonsScreen()
    {
        buttonsGrid = new BufferedTable { Dock = DockStyle.Fill, RowCount = 2, ColumnCount = 2 };
        buttonsGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        buttonsGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 0));
        buttonsGrid.RowStyles.Add(new RowStyle(SizeType.Absolute, UI.F(44)));
        buttonsGrid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        mouseView = new MouseView { Dock = DockStyle.Fill, Margin = Padding.Empty, MappingText = GetDisplayedMapping, MappingInherited = IsMappingInherited };
        mouseView.Clicked += OpenSheet;

        sheet = BuildSheet();
        sheet.Visible = false;
        sheet.Dock = DockStyle.Fill;
        sheet.Margin = Padding.Empty;

        buttonsGrid.Controls.Add(BuildLayerBar(), 0, 0);
        buttonsGrid.Controls.Add(mouseView, 0, 1);
        buttonsGrid.Controls.Add(sheet, 1, 0);
        buttonsGrid.SetRowSpan(sheet, 2);
        return buttonsGrid;
    }

    Control BuildAppProfileBar()
    {
        appProfileStrip = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.RightToLeft,
            WrapContents = false,
            AutoScroll = true,
            Padding = new Padding(0, 0, UI.Px(28), 0),
            Margin = Padding.Empty,
            BackColor = UI.Bg
        };
        appProfileStrip.Resize += (_, _) => CenterAppProfileStrip();
        appProfileToolTip.InitialDelay = 400;
        RefreshAppProfileSelector();
        return appProfileStrip;
    }

    void CenterAppProfileStrip()
    {
        int top = Math.Max(0, (appProfileStrip.Height - UI.Px(36)) / 2);
        appProfileStrip.Padding = new Padding(0, top, UI.Px(28), 0);
    }

    void RefreshAppProfileSelector()
    {
        if (appProfileStrip == null) return;

        EnsureApplicationsScanned();
        foreach (Control control in appProfileStrip.Controls.Cast<Control>().ToArray())
        {
            appProfileStrip.Controls.Remove(control);
            control.Dispose();
        }

        var add = new Btn("", BtnKind.Ghost, Glyph.Plus)
        {
            AutoFit = false,
            Width = UI.Px(36),
            Height = UI.Px(36),
            Margin = new Padding(UI.Px(2), 0, 0, 0),
            AccessibleName = "Manage app profiles",
            AccessibleRole = AccessibleRole.PushButton
        };
        add.Click += (_, _) => ManageAppProfiles();
        appProfileToolTip.SetToolTip(add, "Add or remove app profiles");
        appProfileStrip.Controls.Add(add);

        foreach (string processName in appProfiles.Keys.OrderBy(name =>
                     discoveredApplications.TryGetValue(name, out var item) ? item.DisplayName : name,
                     StringComparer.OrdinalIgnoreCase))
        {
            discoveredApplications.TryGetValue(processName, out var app);
            var profileButton = new AppProfileButton(app?.DisplayName ?? processName, app?.IconImage, false)
            {
                Selected = string.Equals(editingAppProfile, processName, StringComparison.OrdinalIgnoreCase),
                ProfileName = processName,
                Margin = new Padding(0, 0, UI.Px(4), 0)
            };
            string profileName = processName;
            profileButton.Click += (_, _) => SelectAppProfile(profileName);
            string activation = appProfiles[processName].ActivationCondition == AppProfileActivationCondition.WhileRunning
                ? "while open"
                : "while focused";
            appProfileToolTip.SetToolTip(profileButton, $"{app?.DisplayName ?? processName} keybindings · {activation}");
            appProfileStrip.Controls.Add(profileButton);
        }

        var global = new AppProfileButton("Global bindings", null, isGlobal: true)
        {
            Selected = editingAppProfile == null,
            Margin = new Padding(0, 0, UI.Px(4), 0)
        };
        global.Click += (_, _) => SelectAppProfile(null);
        appProfileToolTip.SetToolTip(global, "Global keybindings");
        appProfileStrip.Controls.Add(global);
    }

    void EnsureApplicationsScanned()
    {
        if (applicationsScanned) return;
        applicationsScanned = true;
        DiscoverApplications();
    }

    void RescanApplications()
    {
        HashSet<string>? selectedProfiles = appProfilesOpen ? SelectedAppProfileKeys() : null;
        Cursor.Current = Cursors.WaitCursor;
        // Rows hold references to the icons below; empty the list before they are disposed.
        appList?.SetRows(Array.Empty<AppRow>());
        foreach (Control control in appProfileStrip.Controls.Cast<Control>().ToArray())
        {
            appProfileStrip.Controls.Remove(control);
            control.Dispose();
        }
        foreach (var app in discoveredApplications.Values)
            app.IconImage?.Dispose();
        discoveredApplications.Clear();
        applicationsScanned = false;
        EnsureApplicationsScanned();
        selectedProfiles?.IntersectWith(discoveredApplications.Keys);
        RefreshAppProfileSelector();
        if (appProfilesOpen)
            RefreshAppProfileManagerLists(selectedProfiles);
    }

    void SelectAppProfile(string? processName)
    {
        editingAppProfile = processName;
        foreach (Control control in appProfileStrip.Controls)
            if (control is AppProfileButton profileButton)
                profileButton.Selected = string.Equals(
                    editingAppProfile, profileButton.IsGlobal ? null : profileButton.ProfileName,
                    StringComparison.OrdinalIgnoreCase);

        UpdateLayerHint();
        mouseView.Invalidate();
        if (selectedSource != null)
        {
            sheetHeading.Title = SheetTitle(selectedSource);
            UpdateSheetSubtitle(selectedSource);
            RebuildSheet(false);
            sheetList.ScrollToSelected();
        }
    }

    void DiscoverApplications()
    {
        DiscoverInstalledApplications();
        DiscoverRunningApplications();
        AddUncataloguedProfiles();
        FinishDiscovery(AppCatalog.ReadUsage());
    }

    /// <summary>Marks catalogued apps that are open right now, and adds open apps the Start menu doesn't know about.</summary>
    void DiscoverRunningApplications()
    {
        Process[] processes;
        try { processes = Process.GetProcesses(); }
        catch (Win32Exception ex)
        {
            SetStatus($"Could not discover running apps: {ex.Message}");
            return;
        }

        foreach (Process process in processes)
        {
            using (process)
            {
                string processName;
                uint processId;
                try
                {
                    if (process.MainWindowHandle == IntPtr.Zero || string.IsNullOrWhiteSpace(process.MainWindowTitle))
                        continue;
                    processName = process.ProcessName;
                    processId = (uint)process.Id;
                }
                catch (InvalidOperationException) { continue; }
                catch (Win32Exception) { continue; }

                bool hasProfile = appProfiles.ContainsKey(processName);
                if (IsSystemHostProcess(processName) || (!hasProfile && AppCatalog.IsHiddenStem(processName)))
                    continue;

                string? executablePath = null;
                try { executablePath = process.MainModule?.FileName; }
                catch (InvalidOperationException) { }
                catch (Win32Exception) { }
                catch (NotSupportedException) { }

                // Already in the Start-menu catalogue? Then it is just running, not a new app.
                string? aumid = GetApplicationIdForProcess(processId);
                DiscoveredApplication? known = null;
                if (aumid != null) discoveredApplications.TryGetValue(aumid, out known);
                if (known == null) discoveredApplications.TryGetValue(processName, out known);
                if (known == null && executablePath != null)
                    known = discoveredApplications.Values.FirstOrDefault(a =>
                        string.Equals(a.ExecutablePath, executablePath, StringComparison.OrdinalIgnoreCase));
                if (known != null)
                {
                    known.Running = true;
                    continue;
                }

                string displayName = FriendlyProcessName(processName);
                if (!string.IsNullOrWhiteSpace(executablePath))
                {
                    try
                    {
                        var version = FileVersionInfo.GetVersionInfo(executablePath);
                        string? description = version.FileDescription;
                        if (string.IsNullOrWhiteSpace(description))
                            description = version.ProductName;
                        if (!string.IsNullOrWhiteSpace(description) &&
                            !description.Trim().Equals(processName, StringComparison.OrdinalIgnoreCase))
                            displayName = description.Trim();
                    }
                    catch (ArgumentException) { }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
                displayName = AppCatalog.CleanName(displayName);
                if (!hasProfile && AppCatalog.IsJunk(displayName, processName, executablePath))
                    continue;

                Bitmap? iconImage = string.IsNullOrWhiteSpace(executablePath) ? null : ExtractExecutableIcon(executablePath);
                discoveredApplications[processName] =
                    new DiscoveredApplication(processName, displayName, executablePath, iconImage)
                    { Aumid = aumid, Running = true };
            }
        }
    }

    void RefreshRunningAppProfiles()
    {
        var running = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool hasPackagedProfiles = appProfiles.Any(entry =>
            entry.Key.Contains('!') && entry.Value.ActivationCondition == AppProfileActivationCondition.WhileRunning);
        Process[] processes;
        try { processes = Process.GetProcesses(); }
        catch (Win32Exception ex)
        {
            runningAppProfileKeys.Clear();
            RebuildRunningAppProfile();
            SetStatus($"Could not check running app profiles: {ex.Message}");
            return;
        }

        foreach (Process process in processes)
        {
            using (process)
            {
                string processName;
                uint processId;
                IntPtr mainWindowHandle;
                try
                {
                    mainWindowHandle = process.MainWindowHandle;
                    processName = process.ProcessName;
                    processId = (uint)process.Id;
                }
                catch (InvalidOperationException) { continue; }
                catch (Win32Exception) { continue; }

                AddRunningAppProfile(running, processName);
                if (hasPackagedProfiles)
                {
                    if (IsSystemHostProcess(processName))
                    {
                        if (mainWindowHandle != IntPtr.Zero)
                        {
                            EnumChildWindows(mainWindowHandle, (child, _) =>
                            {
                                if (GetWindowThreadProcessId(child, out uint childProcessId) == 0 ||
                                    childProcessId == 0 || childProcessId == processId)
                                    return true;
                                AddRunningAppProfile(running, GetApplicationIdForProcess(childProcessId));
                                return true;
                            }, IntPtr.Zero);
                        }
                    }
                    else
                        AddRunningAppProfile(running, GetApplicationIdForProcess(processId));
                }
            }
        }

        runningAppProfileKeys.Clear();
        runningAppProfileKeys.UnionWith(running);
        RebuildRunningAppProfile();
    }

    void AddRunningAppProfile(HashSet<string> running, string? profileKey)
    {
        if (profileKey != null &&
            appProfiles.TryGetValue(profileKey, out var profile) &&
            profile.ActivationCondition == AppProfileActivationCondition.WhileRunning)
            running.Add(profileKey);
    }

    void RebuildRunningAppProfile()
    {
        var profiles = runningAppProfileKeys
            .Where(appProfiles.ContainsKey)
            .Select(key => appProfiles[key])
            .ToArray();

        runningAppProfile.Bindings.Clear();
        runningAppProfile.ShiftBindings.Clear();
        runningAppProfile.DoubleTapBindings.Clear();
        runningAppProfile.ShiftDoubleTapBindings.Clear();
        runningAppProfile.TripleTapBindings.Clear();
        runningAppProfile.ShiftTripleTapBindings.Clear();
        runningProfileConflicts.Clear();
        MergeRunningBindings(profiles, profile => profile.Bindings, runningAppProfile.Bindings, "Base");
        MergeRunningBindings(profiles, profile => profile.ShiftBindings, runningAppProfile.ShiftBindings, "Shift");
        MergeRunningBindings(profiles, profile => profile.DoubleTapBindings, runningAppProfile.DoubleTapBindings, "Double-tap");
        MergeRunningBindings(profiles, profile => profile.ShiftDoubleTapBindings, runningAppProfile.ShiftDoubleTapBindings, "Shift double-tap");
        MergeRunningBindings(profiles, profile => profile.TripleTapBindings, runningAppProfile.TripleTapBindings, "Triple-tap");
        MergeRunningBindings(profiles, profile => profile.ShiftTripleTapBindings, runningAppProfile.ShiftTripleTapBindings, "Shift triple-tap");

        string conflictSignature = string.Join("|", runningProfileConflicts.OrderBy(key => key, StringComparer.OrdinalIgnoreCase));
        if (conflictSignature.Length > 0 && conflictSignature != lastAppProfileConflict)
        {
            trayIcon.Visible = true;
            trayIcon.BalloonTipTitle = "App profile conflict";
            trayIcon.BalloonTipText = "Open app profiles assign different actions to the same control. Open ErgoControl to resolve the conflict.";
            trayIcon.ShowBalloonTip(5000, trayIcon.BalloonTipTitle, trayIcon.BalloonTipText, ToolTipIcon.Warning);
            SetStatus("Conflicting open app profiles. Open ErgoControl to resolve them.");
        }
        else if (conflictSignature.Length == 0 && lastAppProfileConflict.Length > 0 &&
                 trayIcon.Visible && Visible)
        {
            trayIcon.Visible = false;
        }
        lastAppProfileConflict = conflictSignature;
    }

    void MergeRunningBindings(
        IEnumerable<AppBindingProfile> profiles,
        Func<AppBindingProfile, Dictionary<string, string>> selectMap,
        Dictionary<string, string> merged,
        string layerName)
    {
        var conflicts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var map in profiles.Select(selectMap))
        {
            foreach (var binding in map)
            {
                if (conflicts.Contains(binding.Key)) continue;
                if (merged.TryGetValue(binding.Key, out string? existing))
                {
                    if (!existing.Equals(binding.Value, StringComparison.OrdinalIgnoreCase))
                    {
                        merged.Remove(binding.Key);
                        conflicts.Add(binding.Key);
                        runningProfileConflicts.Add($"{layerName}: {binding.Key}");
                    }
                }
                else
                    merged[binding.Key] = binding.Value;
            }
        }
    }

    /// <summary>Sorts apps into categories, attaches launch history, and folds duplicate Start-menu entries together.</summary>
    void FinishDiscovery(Dictionary<string, UsageInfo> usage)
    {
        foreach (var app in discoveredApplications.Values)
        {
            app.Category = AppCatalog.Categorize(app);
            AppCatalog.ApplyUsage(app, usage);
        }

        // The Start menu often lists one app several times (x86/x64 shortcuts, per-user and all-users copies).
        foreach (var group in discoveredApplications.Values
                     .GroupBy(a => a.DisplayName, StringComparer.OrdinalIgnoreCase)
                     .Where(g => g.Count() > 1)
                     .ToList())
        {
            var keep = group
                .OrderByDescending(a => appProfiles.ContainsKey(a.ProfileKey))
                .ThenByDescending(a => a.Running)
                .ThenByDescending(a => a.LaunchCount)
                .ThenByDescending(a => a.ExecutablePath != null)
                .First();
            foreach (var extra in group)
            {
                if (ReferenceEquals(extra, keep) || appProfiles.ContainsKey(extra.ProfileKey)) continue;
                keep.Running |= extra.Running;
                keep.LaunchCount = Math.Max(keep.LaunchCount, extra.LaunchCount);
                if ((extra.LastUsed ?? DateTime.MinValue) > (keep.LastUsed ?? DateTime.MinValue))
                    keep.LastUsed = extra.LastUsed;
                discoveredApplications.Remove(extra.ProfileKey);
                extra.IconImage?.Dispose();
            }
        }
    }

    void DiscoverInstalledApplications()
    {
        object? shell = null, folder = null, items = null;
        try
        {
            Type? shellType = Type.GetTypeFromProgID("Shell.Application");
            if (shellType == null)
                throw new InvalidOperationException("The Windows Shell application catalog is unavailable.");
            shell = Activator.CreateInstance(shellType)
                ?? throw new InvalidOperationException("Could not create the Windows Shell application catalog.");
            folder = InvokeShellMember(shell, "NameSpace", BindingFlags.InvokeMethod, "shell:AppsFolder");
            if (folder == null)
                throw new InvalidOperationException("Windows did not provide the AppsFolder catalog.");
            items = InvokeShellMember(folder, "Items", BindingFlags.InvokeMethod);
            if (items == null)
                throw new InvalidOperationException("Windows did not return AppsFolder items.");
            int count = Convert.ToInt32(InvokeShellMember(items, "Count", BindingFlags.GetProperty));

            for (int i = 0; i < count; i++)
            {
                object? item = null;
                try
                {
                    item = InvokeShellMember(items, "Item", BindingFlags.InvokeMethod, i);
                    if (item == null) continue;

                    string? displayName = InvokeShellMember(item, "Name", BindingFlags.GetProperty) as string;
                    string? itemPath = InvokeShellMember(item, "Path", BindingFlags.GetProperty) as string;
                    string? targetPath = InvokeShellMember(item, "ExtendedProperty", BindingFlags.InvokeMethod,
                        "System.Link.TargetParsingPath") as string;
                    string? appUserModelId = InvokeShellMember(item, "ExtendedProperty", BindingFlags.InvokeMethod,
                        "System.AppUserModel.ID") as string;
                    if (string.IsNullOrWhiteSpace(displayName) || string.IsNullOrWhiteSpace(itemPath))
                        continue;

                    string cleanName = AppCatalog.CleanName(displayName);
                    string? executablePath = IsExecutablePath(targetPath) ? targetPath
                        : IsExecutablePath(itemPath) ? itemPath
                        : null;
                    string? profileKey = ApplicationProfileKey(itemPath, appUserModelId, executablePath, cleanName);
                    if (profileKey == null || discoveredApplications.ContainsKey(profileKey))
                        continue;
                    // Skip system tools, installers and help shortcuts before paying for the icon. Apps that
                    // already have a saved profile always stay, so nothing the user set up can vanish.
                    if (!appProfiles.ContainsKey(profileKey) && AppCatalog.IsJunk(cleanName, profileKey, executablePath))
                        continue;

                    Bitmap? icon = ExtractShellItemIcon(itemPath);
                    icon ??= executablePath == null ? null : ExtractExecutableIcon(executablePath);
                    discoveredApplications[profileKey] = new DiscoveredApplication(
                        profileKey, cleanName, executablePath, icon) { Aumid = appUserModelId };
                }
                finally
                {
                    if (item != null && Marshal.IsComObject(item))
                        Marshal.ReleaseComObject(item);
                }
            }
        }
        catch (COMException ex)
        {
            SetStatus($"Could not read the Windows app catalog: {ex.Message}");
        }
        catch (TargetInvocationException ex) when (ex.InnerException is COMException comException)
        {
            SetStatus($"Could not read the Windows app catalog: {comException.Message}");
        }
        catch (TargetInvocationException ex)
        {
            SetStatus($"Could not read the Windows app catalog: {(ex.InnerException ?? ex).Message}");
        }
        catch (InvalidOperationException ex)
        {
            SetStatus($"Could not read the Windows app catalog: {ex.Message}");
        }
        finally
        {
            if (items != null && Marshal.IsComObject(items)) Marshal.ReleaseComObject(items);
            if (folder != null && Marshal.IsComObject(folder)) Marshal.ReleaseComObject(folder);
            if (shell != null && Marshal.IsComObject(shell)) Marshal.ReleaseComObject(shell);
        }
    }

    static object? InvokeShellMember(object target, string member, BindingFlags operation, params object[] arguments) =>
        target.GetType().InvokeMember(member,
            operation | BindingFlags.Instance | BindingFlags.Public,
            binder: null, target, arguments, culture: null);

    static string? ApplicationProfileKey(string itemPath, string? appUserModelId, string? executablePath, string displayName)
    {
        if (executablePath != null)
        {
            string executableName = Path.GetFileNameWithoutExtension(executablePath);

            // Squirrel-installed apps (Discord, GitHub Desktop, Slack...) point every shortcut at Update.exe, but the
            // running process is named after the app, so key the profile the way the foreground lookup will see it.
            if (executableName.Equals("Update", StringComparison.OrdinalIgnoreCase) ||
                executableName.Equals("Squirrel", StringComparison.OrdinalIgnoreCase))
            {
                string appKey = Regex.Replace(displayName, "[^A-Za-z0-9]", "");
                if (appKey.Length > 0) return appKey;
            }

            if (!Path.GetFileName(executablePath).Equals("chrome_proxy.exe", StringComparison.OrdinalIgnoreCase))
                return executableName;
        }

        bool isShellApplicationId = !itemPath.Contains('\\') && !itemPath.Contains('/') &&
            !Uri.IsWellFormedUriString(itemPath, UriKind.Absolute);
        if (itemPath.Contains('!') || isShellApplicationId)
            return string.IsNullOrWhiteSpace(appUserModelId) ? itemPath : appUserModelId;
        return null;
    }

    static bool IsExecutablePath(string? path) =>
        !string.IsNullOrWhiteSpace(path) &&
        path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);

    static bool IsSystemHostProcess(string processName) =>
        processName.Equals("ErgoControl", StringComparison.OrdinalIgnoreCase) ||
        processName.Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase) ||
        processName.Equals("TextInputHost", StringComparison.OrdinalIgnoreCase) ||
        processName.Equals("RuntimeBroker", StringComparison.OrdinalIgnoreCase) ||
        processName.Equals("StartMenuExperienceHost", StringComparison.OrdinalIgnoreCase) ||
        processName.Equals("ShellExperienceHost", StringComparison.OrdinalIgnoreCase) ||
        processName.Equals("SearchHost", StringComparison.OrdinalIgnoreCase);

    void AddUncataloguedProfiles()
    {
        foreach (string profileKey in appProfiles.Keys)
            if (!discoveredApplications.ContainsKey(profileKey))
                discoveredApplications[profileKey] = new DiscoveredApplication(
                    profileKey, FriendlyProfileName(profileKey), null, null);
    }

    static string FriendlyProfileName(string profileKey)
    {
        int separator = profileKey.IndexOf('!');
        if (separator > 0)
        {
            string packageName = profileKey.Substring(0, separator);
            int publisher = packageName.LastIndexOf('_');
            if (publisher > 0) packageName = packageName.Substring(0, publisher);
            return FriendlyProcessName(packageName);
        }
        return FriendlyProcessName(profileKey);
    }

    static Bitmap? ExtractExecutableIcon(string executablePath)
    {
        try
        {
            using Icon? icon = Icon.ExtractAssociatedIcon(executablePath);
            return icon?.ToBitmap();
        }
        catch (ArgumentException) { return null; }
        catch (ExternalException) { return null; }
        catch (IOException) { return null; }
    }

    static Bitmap? ExtractShellItemIcon(string itemPath)
    {
        IShellItemImageFactory? factory = null;
        IntPtr bitmapHandle = IntPtr.Zero;
        try
        {
            Guid iid = typeof(IShellItemImageFactory).GUID;
            int result = SHCreateItemFromParsingName(
                $"shell:AppsFolder\\{itemPath}", IntPtr.Zero, ref iid, out factory);
            if (result < 0 || factory == null) return null;

            var size = new NativeSize(64, 64);
            result = factory.GetImage(size, 4, out bitmapHandle);
            if (result < 0 || bitmapHandle == IntPtr.Zero) return null;

            using var image = Image.FromHbitmap(bitmapHandle);
            return new Bitmap(image);
        }
        catch (COMException) { return null; }
        catch (ExternalException) { return null; }
        catch (ArgumentException) { return null; }
        finally
        {
            if (bitmapHandle != IntPtr.Zero) DeleteObject(bitmapHandle);
            if (factory != null && Marshal.IsComObject(factory)) Marshal.ReleaseComObject(factory);
        }
    }

    Control BuildAppProfilesScreen()
    {
        var panel = new Sheet { Dock = DockStyle.Fill, Margin = Padding.Empty };
        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            Margin = Padding.Empty,
            ColumnCount = 1,
            RowCount = 5,
            Padding = new Padding(UI.Px(24), UI.Px(12), UI.Px(24), UI.Px(16)),
            BackColor = UI.Bg
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, UI.F(64)));    // title
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, UI.F(52)));    // search
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, UI.F(48)));    // section title + show more
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));          // list
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, UI.F(76)));    // confirm / discard

        var heading = new Heading(20f)
        {
            Title = "Select applications",
            Subtitle = "Choose apps and set when each profile applies.",
            PadX = 0,
            Dock = DockStyle.Fill
        };
        var rescan = new Btn("", BtnKind.Ghost, Glyph.Refresh)
        {
            AutoFit = false,
            Width = UI.Px(36),
            Height = UI.Px(36),
            AccessibleName = "Rescan apps",
            AccessibleRole = AccessibleRole.PushButton
        };
        rescan.Click += (_, _) => RescanApplications();
        appProfileToolTip.SetToolTip(rescan, "Rescan installed and running apps");
        heading.Trailing = rescan;

        appSearch = new TextField(Glyph.Search, "Search apps or categories")
        {
            Dock = DockStyle.Fill,
            Margin = new Padding(0, UI.Px(4), 0, UI.Px(8))
        };
        appSearch.ValueChanged += (_, _) => RenderAppList(resetScroll: true);
        appSearch.InputKeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Escape && appSearch.Value.Length > 0)
            {
                appSearch.Value = "";
                e.Handled = e.SuppressKeyPress = true;
            }
            else if (e.KeyCode == Keys.Down)
            {
                appList.Focus();
                e.Handled = e.SuppressKeyPress = true;
            }
        };

        appListHeading = new Heading(10f)
        {
            Title = "APPLICATIONS",
            Subtitle = "Apps you use, plus ones you might.",
            PadX = 0,
            Dock = DockStyle.Fill
        };
        showMoreAppsButton = new Btn("Show more", BtnKind.Ghost)
        {
            AutoFit = false,
            Width = UI.Px(116),
            Height = UI.Px(34),
            AccessibleName = "Show more applications"
        };
        showMoreAppsButton.Click += (_, _) =>
        {
            showMoreApplications = !showMoreApplications;
            RenderAppList(resetScroll: false);
        };
        appListHeading.Trailing = showMoreAppsButton;

        appList = new AppList { Dock = DockStyle.Fill };
        appList.Toggled += row =>
        {
            if (row.Checked) appProfileSelection.Add(row.Key);
            else appProfileSelection.Remove(row.Key);
            UpdateConfirmButton();
        };
        appList.ActivationChanged += row =>
        {
            appProfileActivationSelection[row.Key] = row.ActivationCondition;
            UpdateConfirmButton();
        };
        appProfileToolTip.SetToolTip(appList, "For each checked app, choose whether its profile applies when focused or while open.");
        var listHost = new Panel { Dock = DockStyle.Fill, BackColor = UI.Surface };
        listHost.Controls.Add(appList);

        var footer = new Panel { Dock = DockStyle.Fill, BackColor = UI.Bg };
        confirmAppsButton = new Btn("Confirm", BtnKind.Primary)
        {
            Dock = DockStyle.Top,
            Height = UI.Px(38),
            Margin = Padding.Empty
        };
        confirmAppsButton.Click += (_, _) => SaveAppProfileChanges();
        var discard = new Btn("Discard", BtnKind.Ghost)
        {
            Width = UI.Px(100),
            Height = UI.Px(30),
            Anchor = AnchorStyles.Bottom
        };
        footer.Resize += (_, _) =>
            discard.Location = new Point((footer.ClientSize.Width - discard.Width) / 2, footer.ClientSize.Height - discard.Height);
        discard.Click += (_, _) =>
        {
            RefreshAppProfileManagerLists();
            CloseAppProfiles();
            SetStatus("App profile changes discarded.");
        };

        layout.Controls.Add(heading, 0, 0);
        layout.Controls.Add(appSearch, 0, 1);
        layout.Controls.Add(appListHeading, 0, 2);
        layout.Controls.Add(listHost, 0, 3);
        layout.Controls.Add(footer, 0, 4);
        footer.Controls.Add(discard);
        footer.Controls.Add(confirmAppsButton);
        panel.Controls.Add(layout);
        return panel;
    }

    void ManageAppProfiles()
    {
        if (appProfilesOpen) return;
        RefreshAppProfileSelector();
        appSearch.Value = "";
        RefreshAppProfileManagerLists();
        appProfilesOpen = true;
        contentHost.SuspendLayout();
        contentHost.ColumnStyles[1].Width = UI.F(380);
        appProfilesScreen.Visible = true;
        contentHost.ResumeLayout(true);
        appSearch.FocusInput();
    }

    void CloseAppProfiles()
    {
        if (!appProfilesOpen) return;
        appProfilesOpen = false;
        contentHost.SuspendLayout();
        appProfilesScreen.Visible = false;
        contentHost.ColumnStyles[1].Width = 0;
        contentHost.ResumeLayout(true);
    }

    /// <summary>Resets the checkmarks to what is saved (or to <paramref name="selectedProfiles"/>) and redraws the list.</summary>
    void RefreshAppProfileManagerLists(HashSet<string>? selectedProfiles = null)
    {
        if (appList == null) return;

        Dictionary<string, AppProfileActivationCondition>? pendingConditions = selectedProfiles == null
            ? null
            : new Dictionary<string, AppProfileActivationCondition>(appProfileActivationSelection, StringComparer.OrdinalIgnoreCase);
        appProfileSelection.Clear();
        if (selectedProfiles != null) appProfileSelection.UnionWith(selectedProfiles);
        else appProfileSelection.UnionWith(appProfiles.Keys);
        appProfileActivationSelection.Clear();
        foreach (var app in discoveredApplications.Values)
        {
            if (pendingConditions != null && pendingConditions.TryGetValue(app.ProfileKey, out var pending))
                appProfileActivationSelection[app.ProfileKey] = pending;
            else if (appProfiles.TryGetValue(app.ProfileKey, out var profile))
                appProfileActivationSelection[app.ProfileKey] = profile.ActivationCondition;
            else
                appProfileActivationSelection[app.ProfileKey] = AppProfileActivationCondition.Focused;
        }
        RenderAppList(resetScroll: true);
    }

    static bool MatchesAppQuery(DiscoveredApplication app, string query)
    {
        string haystack = $"{app.DisplayName} {app.ProfileKey} {AppCatalog.CategoryTitle(app.Category)}";
        foreach (string word in query.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            if (haystack.IndexOf(word, StringComparison.OrdinalIgnoreCase) < 0) return false;
        return true;
    }

    /// <summary>
    /// Builds the picker from the discovered apps. Without a search it shows what is open right now, then apps the
    /// user has launched lately and installed apps in a recognised category, grouped by category. Everything else
    /// (uncategorised, not recently used) hides behind "Show more". Searching looks through all of it.
    /// </summary>
    void RenderAppList(bool resetScroll = true)
    {
        if (appList == null) return;

        string query = appSearch?.Value.Trim() ?? "";
        bool searching = query.Length > 0;

        bool IsMore(DiscoveredApplication a) =>
            a.Category == ApplicationCategory.Other && !a.InUse && !appProfileSelection.Contains(a.ProfileKey);

        IEnumerable<DiscoveredApplication> pool = discoveredApplications.Values;
        int moreCount = 0;
        if (searching)
            pool = pool.Where(a => MatchesAppQuery(a, query));
        else
        {
            moreCount = pool.Count(IsMore);
            if (!showMoreApplications) pool = pool.Where(a => !IsMore(a));
        }
        var apps = pool.ToList();
        int shown = apps.Count;

        var rows = new List<AppRow>();
        void AddSection(string title, IEnumerable<DiscoveredApplication> items)
        {
            var list = items.ToList();
            if (list.Count == 0) return;
            rows.Add(new AppRow { Kind = AppRowKind.Header, Title = title, Count = list.Count });
            foreach (var app in list) rows.Add(ToAppRow(app));
        }

        if (!searching)
        {
            AddSection("Running now", apps.Where(a => a.Running)
                .OrderBy(a => a.DisplayName, StringComparer.OrdinalIgnoreCase));
            apps = apps.Where(a => !a.Running).ToList();
        }
        foreach (ApplicationCategory category in Enum.GetValues(typeof(ApplicationCategory)))
            AddSection(AppCatalog.CategoryTitle(category), apps
                .Where(a => a.Category == category)
                .OrderByDescending(a => a.Running)
                .ThenByDescending(a => a.IsRecent ? a.LastUsed : (DateTime?)null)
                .ThenBy(a => a.DisplayName, StringComparer.OrdinalIgnoreCase));

        showMoreAppsButton.Visible = !searching && moreCount > 0;
        showMoreAppsButton.Text = showMoreApplications ? "Show less" : $"Show {moreCount} more";
        showMoreAppsButton.AccessibleName = showMoreApplications ? "Show fewer applications" : "Show more applications";
        appProfileToolTip.SetToolTip(showMoreAppsButton, "Apps that are not recognised and have not been used lately");
        appListHeading.Subtitle = searching
            ? (shown == 1 ? "1 match" : $"{shown} matches")
            : "Apps you use, plus ones you might.";

        appList.EmptyText = searching ? $"No apps match \u201c{query}\u201d." : "No applications were found.";
        appList.SetRows(rows, keepScroll: !resetScroll);
        UpdateConfirmButton();
    }

    AppRow ToAppRow(DiscoveredApplication app) => new()
    {
        Kind = AppRowKind.App,
        Title = app.DisplayName,
        Key = app.ProfileKey,
        Icon = app.IconImage,
        Checked = appProfileSelection.Contains(app.ProfileKey),
        ActivationCondition = appProfileActivationSelection.GetValueOrDefault(app.ProfileKey,
            appProfiles.TryGetValue(app.ProfileKey, out var profile)
                ? profile.ActivationCondition
                : AppProfileActivationCondition.Focused),
        Tag = app.Running ? "Running" : app.IsRecent ? AppCatalog.UsedAgo(app.LastUsed!.Value) : null,
        TagColor = app.Running ? (Color?)UI.Good : null
    };

    void UpdateConfirmButton()
    {
        if (confirmAppsButton == null) return;
        int changes = PendingAppProfileChangeCount();
        confirmAppsButton.Text = changes == 0 ? "Confirm" : changes == 1 ? "Confirm 1 change" : $"Confirm {changes} changes";
    }

    void SaveAppProfileChanges()
    {
        var selectedProfiles = SelectedAppProfileKeys();
        var profilesToRemove = appProfiles.Keys.Where(key => !selectedProfiles.Contains(key)).ToList();
        var profilesToAdd = selectedProfiles.Where(key => !appProfiles.ContainsKey(key)).ToList();
        var profilesWithConditionChanges = selectedProfiles.Where(key =>
                appProfiles.TryGetValue(key, out var profile) &&
                appProfileActivationSelection.GetValueOrDefault(key, profile.ActivationCondition) != profile.ActivationCondition)
            .ToList();
        if (profilesToRemove.Count == 0 && profilesToAdd.Count == 0 && profilesWithConditionChanges.Count == 0)
        {
            CloseAppProfiles();
            return;
        }

        foreach (string profileKey in profilesToRemove)
            appProfiles.Remove(profileKey);
        if (editingAppProfile != null && profilesToRemove.Contains(editingAppProfile, StringComparer.OrdinalIgnoreCase))
            editingAppProfile = null;

        foreach (string profileKey in profilesToAdd)
            if (!appProfiles.ContainsKey(profileKey))
                appProfiles[profileKey] = new AppBindingProfile
                {
                    ActivationCondition = appProfileActivationSelection.GetValueOrDefault(
                        profileKey, AppProfileActivationCondition.Focused)
                };
        foreach (string profileKey in profilesWithConditionChanges)
            appProfiles[profileKey].ActivationCondition = appProfileActivationSelection[profileKey];
        if (profilesToAdd.Count > 0)
            editingAppProfile = profilesToAdd.LastOrDefault(key => appProfiles.ContainsKey(key));

        bool saved = SaveConfig();
        if (profilesToRemove.Count > 0) SyncWheelDiversion(false);
        RefreshRunningAppProfiles();
        if (saved)
            SetStatus($"App profiles updated ({profilesToAdd.Count} added, {profilesToRemove.Count} removed, {profilesWithConditionChanges.Count} activation changes).");

        RefreshAppProfileSelector();
        RefreshAppProfileManagerLists();
        UpdateLayerHint();
        mouseView.Invalidate();
        if (selectedSource != null)
        {
            sheetHeading.Title = SheetTitle(selectedSource);
            UpdateSheetSubtitle(selectedSource);
            RebuildSheet(false);
        }
        CloseAppProfiles();
    }

    static string FriendlyProcessName(string processName)
    {
        if (FriendlyAppNames.TryGetValue(processName, out string? knownName))
            return knownName;

        string spaced = Regex.Replace(processName, "([a-z0-9])([A-Z])", "$1 $2");
        spaced = Regex.Replace(spaced, "([A-Z])([A-Z][a-z])", "$1 $2");
        spaced = Regex.Replace(spaced, "[._-]+", " ").Trim();
        return spaced.Length == 0
            ? processName
            : char.ToUpperInvariant(spaced[0]) + spaced.Substring(1);
    }

    // Picks which layer the cards and the action sheet edit. The mouse itself switches layers with a button
    // bound to "Shift layer (hold)".
    Control BuildLayerBar()
    {
        var bar = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty, BackColor = UI.Bg };
        layerSeg = new Segmented
        {
            Items = new[] { "Base layer", "Shift layer" },
            Location = new Point(UI.Px(24), UI.Px(6)),
            Size = new Size(UI.Px(220), UI.Px(40))
        };
        layerHint = new TextLabel("", 9f, false, UI.TextDim) { Left = UI.Px(24 + 220 + 16) };
        bar.Resize += (_, _) => CenterLayerBarControls(bar);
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
        bar.Controls.Add(layerSeg);
        bar.Controls.Add(layerHint);
        UpdateLayerHint();
        return bar;
    }

    void CenterLayerBarControls(Panel bar)
    {
        layerSeg.Top = Math.Max(0, (bar.ClientSize.Height - layerSeg.Height) / 2);
        layerHint.Top = Math.Max(0, (bar.ClientSize.Height - layerHint.Height) / 2);
    }

    void UpdateLayerHint()
    {
        layerHint.Visible = editingAppProfile == null;
        layerHint.Text = editingShift
            ? "Dimmed buttons are not overridden here and keep their base action."
            : "Give any button “Shift layer (hold)”, then hold it to use the Shift layer.";
        if (layerHint.Parent is Panel bar) CenterLayerBarControls(bar);
    }

    // Puts every button, scroll, and tap-gesture binding on both layers back to its default. Custom actions are kept.
    void ResetBindings()
    {
        if (!AllBindingMaps().Any(map => map.Count > 0))
        { SetStatus("Everything is already at its defaults."); return; }

        var answer = MessageBox.Show(this,
            "Reset every button, scroll, and tap-gesture binding, including app profiles, to its default?\n\nYour custom actions and app profiles are kept.",
            "Reset to defaults", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
        if (answer != DialogResult.Yes) return;

        ReleaseAllHeldTargets();   // drop any held button or active shift layer before the mappings change under them
        foreach (var map in AllBindingMaps()) map.Clear();
        bool saved = SaveConfig();
        RebuildRunningAppProfile();
        SyncWheelDiversion(false); // defaults need no wheel diversion, so the wheel goes back to native scrolling
        if (selectedSource != null) RebuildSheet(false);
        mouseView.Invalidate();
        if (saved) SetStatus("All bindings reset to their defaults.");
    }

    // One label + description on the left, the control on the right, hairline between rows.
    static BufferedTable SettingRow(string title, string description, Control control, int controlWidth, bool last = false)
    {
        var row = new BufferedTable
        {
            ColumnCount = 2, RowCount = 1, BackColor = UI.Surface,
            BottomBorder = !last, Padding = new Padding(0, 0, 0, 1)
        };
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, UI.F(controlWidth)));
        row.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var text = Column(UI.Surface);
        AddRow(text, new Panel { BackColor = UI.Surface }, 0);
        AddRow(text, new TextLabel(title, 10f, true) { AutoFit = false }, 24);
        AddRow(text, new TextLabel(description, 9f, false, UI.TextDim) { AutoFit = false }, 20);
        AddRow(text, new Panel { BackColor = UI.Surface }, 0);
        text.Dock = DockStyle.Fill;
        text.Margin = Padding.Empty;

        control.Margin = new Padding(UI.Px(16), 0, 0, 0);
        row.Controls.Add(text, 0, 0);
        row.Controls.Add(control, 1, 0);
        return row;
    }

    static Card SettingsCard(params Control[] rows)
    {
        var card = new Card { Padding = new Padding(UI.Px(24), UI.Px(2), UI.Px(24), UI.Px(2)), HonorPadding = true };
        var stack = Column(UI.Surface);
        foreach (var r in rows) AddRow(stack, r, 80);
        card.Controls.Add(stack);
        return card;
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
            Subtitle = "Pointer, scrolling and reset options for your MX Ergo.",
            Dock = DockStyle.Fill,
            Margin = Padding.Empty
        };

        // Pointer speed: slider with the live percentage beside it.
        pointerSpeedValue = new TextLabel($"{pointerSpeedPercent}%", 10f, true, UI.Accent) { Anchor = AnchorStyles.Right, Margin = new Padding(UI.Px(10), 0, 0, 0) };
        pointerSpeedSlider = new RangeSlider { Value = pointerSpeedPercent, Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = Padding.Empty };
        pointerSpeedSlider.ValueChanged += (_, _) =>
        {
            if (!suppressPointerSpeedChange) ChangePointerSpeed(pointerSpeedSlider.Value);
        };
        var speedCell = new BufferedTable { ColumnCount = 2, RowCount = 1, BackColor = UI.Surface, Anchor = AnchorStyles.Left | AnchorStyles.Right, Height = UI.Px(36) };
        speedCell.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        speedCell.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, UI.F(52)));
        speedCell.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        speedCell.Controls.Add(pointerSpeedSlider, 0, 0);
        speedCell.Controls.Add(pointerSpeedValue, 1, 0);

        scrollDirection = new Segmented { Items = new[] { "Standard", "Inverted" }, SelectedIndex = invertScroll ? 1 : 0, Anchor = AnchorStyles.Left | AnchorStyles.Right, Height = UI.Px(40) };
        scrollDirection.SelectedIndexChanged += (_, _) =>
        {
            invertScroll = scrollDirection.SelectedIndex == 1;
            SaveConfig();
            SyncWheelDiversion(true);
        };

        smoothScrollToggle = new ToggleSwitch("") { Checked = smoothScrolling, Anchor = AnchorStyles.Right };
        smoothScrollToggle.UserToggled += enabled =>
        {
            smoothScrolling = enabled;
            smoothScrollToggle.Checked = enabled;
            if (!enabled) FlushSmoothScroll();
            SaveConfig();
            SyncWheelDiversion(true);
        };

        var reset = new Btn("Reset to defaults", BtnKind.Secondary) { Anchor = AnchorStyles.Right };
        reset.Click += (_, _) => ResetBindings();

        var pointerCard = SettingsCard(
            SettingRow("Pointer speed", "Set on the MX Ergo itself. The Windows setting is unchanged.", speedCell, 340),
            SettingRow("Scroll direction", "Standard follows the wheel; Inverted reverses it.", scrollDirection, 240),
            SettingRow("Smooth scrolling", "Pages glide instead of jumping a notch at a time.", smoothScrollToggle, 60, last: true));
        var resetCard = SettingsCard(
            SettingRow("Reset bindings", "Put every button, scroll and double-tap binding back to its default. Custom actions are kept.", reset, 190, last: true));

        var stack = Column(UI.Bg);
        AddRow(stack, new TextLabel("POINTER AND SCROLLING", 8.5f, true, UI.TextFaint) { AutoFit = false }, 26, new Padding(UI.Px(36), 0, 0, UI.Px(4)));
        AddRow(stack, pointerCard, 250, new Padding(UI.Px(32), 0, 0, UI.Px(24)));
        AddRow(stack, new TextLabel("RESET", 8.5f, true, UI.TextFaint) { AutoFit = false }, 26, new Padding(UI.Px(36), 0, 0, UI.Px(4)));
        AddRow(stack, resetCard, 88, new Padding(UI.Px(32), 0, 0, 0));
        AddRow(stack, new Panel { BackColor = UI.Bg }, 0);

        var body = new BufferedTable { Dock = DockStyle.Fill, RowCount = 1, ColumnCount = 2 };
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, UI.F(800)));
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        body.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        stack.Dock = DockStyle.Fill;
        body.Controls.Add(stack, 0, 0);

        grid.Controls.Add(heading, 0, 0);
        grid.Controls.Add(body, 0, 1);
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

    string SheetTitle(string source) =>
        source + (editingAppProfile != null ? " · " + AppProfileDisplayName(editingAppProfile) : "") +
        (editingShift ? " · Shift layer" : "");

    string AppProfileDisplayName(string profileKey) =>
        discoveredApplications.TryGetValue(profileKey, out var app)
            ? app.DisplayName
            : FriendlyProfileName(profileKey);

    Sheet BuildSheet()
    {
        var s = new Sheet();
        var t = Column(UI.Surface);

        sheetHeading = new Heading(15f) { PadX = UI.Px(20), Subtitle = "Choose what this button does" };
        var close = new Btn("", BtnKind.Ghost, Glyph.Close) { AutoFit = false, Size = new Size(UI.Px(34), UI.Px(34)) };
        close.Click += (_, _) => CloseSheet();
        sheetHeading.Trailing = close;
        AddRow(t, sheetHeading, 84);

        gestureSeg = new Segmented { Items = new[] { "Single press", "Double-tap", "Triple-tap" }, Dock = DockStyle.Fill };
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
            int gestureIndex = gestureSeg.SelectedIndex;
            var map = EditingBindingMap(gestureIndex);
            if (name == UseGlobalBinding) map.Remove(selectedSource);
            else if (editingShift && name == Inherit)
            {
                if (editingAppProfile == null) map.Remove(selectedSource);
                else map[selectedSource] = AppBaseLayer;
            }
            else map[selectedSource] = name;
            bool saved = SaveConfig();
            RebuildRunningAppProfile();
            SyncWheelDiversion(true);
            RebuildSheet(true);
            mouseView.Invalidate();
            string gesture = GestureName(gestureIndex);
            if (saved)
                SetStatus(name == UseGlobalBinding
                    ? $"{selectedSource} ({gesture}) now uses its global binding."
                    : editingShift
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
        gestureSeg.Visible = SupportsTapGestures(source);
        UpdateSheetSubtitle(source);
        sheetSearch.Value = "";
        buttonsGrid.ColumnStyles[1].Width = UI.F(380);
        sheet.Visible = true;
        RebuildSheet(false);
        sheetList.ScrollToSelected();
    }

    static bool SupportsTapGestures(string source) =>
        source is not (ScrollUp or ScrollDown or "Left click" or "Right click");

    static string GestureName(int gestureIndex) => gestureIndex switch
    {
        0 => "Single press",
        1 => "Double-tap",
        2 => "Triple-tap",
        _ => throw new ArgumentOutOfRangeException(nameof(gestureIndex))
    };

    void UpdateSheetSubtitle(string source)
    {
        bool wheelSource = source == ScrollUp || source == ScrollDown;
        string singleAction = GetDisplayedMapping(source);
        bool singleActionIsHold = singleAction == ShiftHold || IsHoldAction(singleAction);
        sheetHeading.Subtitle = wheelSource && badge.State == BadgeState.Connected && hidpp?.WheelSupported != true
            ? "This mouse doesn't allow wheel rebinding, so this has no effect"
            : gestureSeg.SelectedIndex == 1
                ? GetDisplayedTripleTapMapping(source) != "Unassigned"
                    ? $"Two taps wait up to {DoubleTapWindowMs} ms for a third"
                    : "Choose the action for two quick taps"
                : gestureSeg.SelectedIndex == 2
                    ? "Choose the action for three quick taps"
                    : SupportsTapGestures(source) &&
                      (GetDisplayedDoubleTapMapping(source) != "Unassigned" ||
                       GetDisplayedTripleTapMapping(source) != "Unassigned")
                    ? singleActionIsHold
                        ? "Hold actions stay immediate when tap gestures are assigned"
                        : $"Single presses wait up to {DoubleTapWindowMs} ms for another tap"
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
        int gestureIndex = gestureSeg.SelectedIndex;
        var map = EditingBindingMap(gestureIndex);
        string current = editingAppProfile != null
            ? map.TryGetValue(selectedSource, out var appValue)
                ? appValue == AppBaseLayer ? Inherit : appValue
                : UseGlobalBinding
            : editingShift
                ? map.GetValueOrDefault(selectedSource) ?? Inherit
                : BaseGestureBinding(selectedSource, gestureIndex);
        sheetList.SetRows(BuildRows(current, sheetSearch.Value.Trim(), false, selectedSource, 0, gestureIndex > 0), keepScroll);
    }

    // ── Actions screen ───────────────────────────────────────────────────────────────────────
    Control BuildActionsScreen()
    {
        var grid = new BufferedTable { Dock = DockStyle.Fill, RowCount = 1, ColumnCount = 2 };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, UI.F(456)));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        grid.Controls.Add(BuildNewActionCard(), 0, 0);
        grid.Controls.Add(BuildLibraryCard(), 1, 0);
        return grid;
    }

    Control BuildNewActionCard()
    {
        var card = new Card { Dock = DockStyle.Fill, Margin = new Padding(UI.Px(32), 0, UI.Px(12), UI.Px(32)), Padding = new Padding(UI.Px(22)), HonorPadding = true };
        var t = Column(UI.Surface);
        var label = UI.TextDim;

        editorTitle = new TextLabel("New action", 12f, true);
        AddRow(t, editorTitle, 40);

        AddRow(t, new TextLabel("Name", 9f, true, label), 26);
        nameField = new TextField(null, "e.g. Screenshot region");
        nameField.ValueChanged += (_, _) => UpdateNewActionForm();
        AddRow(t, nameField, 46, new Padding(0, 0, 0, UI.Px(14)));

        AddRow(t, new TextLabel("What should it do?", 9f, true, label), 26);
        typeChoice = new ChoiceCards
        {
            Height = UI.Px(78),
            Items = new[]
            {
                new ChoiceCards.Choice("Keyboard shortcut", "Press a key combination", Glyph.Keyboard),
                new ChoiceCards.Choice("PowerShell", "Run a command or script", Glyph.Terminal)
            }
        };
        typeChoice.SelectedIndexChanged += (_, _) => UpdateNewActionForm();
        AddRow(t, typeChoice, 78, new Padding(0, 0, 0, UI.Px(14)));

        targetLabel = new TextLabel("Shortcut", 9f, true, label);
        AddRow(t, targetLabel, 26);

        // One input area; the shortcut block or the command field is shown depending on the choice above.
        var swap = new Panel { BackColor = UI.Surface };

        shortcutField = new TextField(null, "Type it, e.g. Ctrl + Shift + S");
        shortcutField.ValueChanged += (_, _) => UpdateNewActionForm();
        shortcutField.InputKeyDown += (_, e) => CaptureShortcutKey(e);
        recordShortcutButton = new Btn("Record", BtnKind.Secondary) { AutoFit = false, Width = UI.Px(82) };
        recordShortcutButton.Click += (_, _) =>
        {
            pressedShortcutModifiers.Clear();
            recordedShortcutModifiers.Clear();
            recordingShortcut = true;
            bool keyboardCaptureAvailable = StartShortcutCaptureHook(out int hookError);
            recordShortcutButton.Text = "Listening";
            shortcutField.FocusInput();
            ShowNote(
                keyboardCaptureAvailable
                    ? "Press the key or key combination to record it. Keys are intercepted while listening; Escape cancels."
                    : $"Keyboard capture is unavailable (Win32 error {hookError}); other keys may not be diverted.",
                keyboardCaptureAvailable ? UI.TextDim : UI.Danger);
        };
        shortcutEntry = new BufferedTable { RowCount = 1, ColumnCount = 2, BackColor = UI.Surface };
        shortcutEntry.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        shortcutEntry.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, UI.F(94)));
        shortcutEntry.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        shortcutField.Dock = DockStyle.Fill;
        shortcutField.Margin = Padding.Empty;
        recordShortcutButton.Dock = DockStyle.Fill;
        recordShortcutButton.Margin = new Padding(UI.Px(8), 0, 0, 0);
        shortcutEntry.Controls.Add(shortcutField, 0, 0);
        shortcutEntry.Controls.Add(recordShortcutButton, 1, 0);

        keyCaps = new KeyCaps();
        shortcutBehaviorChoice = new Segmented
        {
            Items = new[] { "Send once", "Hold", "Toggle hold" },
            Dock = DockStyle.Fill
        };
        shortcutBehaviorChoice.SelectedIndexChanged += (_, _) => UpdateNewActionForm();
        shortcutBlock = new BufferedTable { Dock = DockStyle.Top, ColumnCount = 1, BackColor = UI.Surface, Height = UI.Px(132) };
        shortcutBlock.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        AddRow(shortcutBlock, shortcutBehaviorChoice, 36, new Padding(0, 0, 0, UI.Px(8)));
        AddRow(shortcutBlock, shortcutEntry, 44, new Padding(0, 0, 0, UI.Px(8)));
        AddRow(shortcutBlock, keyCaps, 36);

        commandField = new TextField(null, "e.g. Start-Process notepad") { Dock = DockStyle.Top, Height = UI.Px(44), Visible = false, Margin = Padding.Empty };
        commandField.ValueChanged += (_, _) => UpdateNewActionForm();

        swap.Controls.Add(commandField);
        swap.Controls.Add(shortcutBlock);
        AddRow(t, swap, 136);

        note = new TextLabel("", 9f, false, UI.TextDim) { Wrap = true, AutoFit = false };
        AddRow(t, note, 52, new Padding(0, UI.Px(6), 0, 0));

        var editorButtons = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, FlowDirection = FlowDirection.LeftToRight, WrapContents = false,
            Margin = Padding.Empty, BackColor = UI.Surface
        };
        var gap = new Padding(0, 0, UI.Px(8), 0);
        saveActionButton = new Btn("Save action", BtnKind.Primary) { Margin = gap };
        saveActionButton.Click += (_, _) => SaveCustomAction();
        cancelActionButton = new Btn("Cancel", BtnKind.Secondary) { Visible = false, Margin = gap };
        cancelActionButton.Click += (_, _) => { ResetActionEditor(); ShowNote("Edit cancelled.", UI.TextDim); };
        testButton = new Btn("Test run", BtnKind.Secondary, Glyph.Play) { Visible = false, Margin = gap };
        testButton.Click += (_, _) =>
        {
            string command = commandField.Value.Trim();
            if (command.Length == 0) { ShowNote("Enter a command to test first.", UI.Danger); commandField.FocusInput(); return; }
            RunPowerShellCommand(command);
            ShowNote("Started. It runs hidden, so you will only see a result if your command shows one.", UI.TextDim);
        };
        assignButton = new Btn("Assign to a button", BtnKind.Ghost, Glyph.Mouse) { Visible = false, Margin = gap };
        assignButton.Click += (_, _) => ShowScreen("Buttons");
        editorButtons.Controls.Add(saveActionButton);
        editorButtons.Controls.Add(cancelActionButton);
        editorButtons.Controls.Add(testButton);
        editorButtons.Controls.Add(assignButton);
        AddRow(t, editorButtons, 40, new Padding(0, UI.Px(8), 0, 0));
        AddRow(t, new Panel { BackColor = UI.Surface }, 0);   // flexible spacer

        card.Controls.Add(t);
        UpdateNewActionForm();
        return card;
    }

    Control BuildLibraryCard()
    {
        var card = new Card { Dock = DockStyle.Fill, Margin = new Padding(UI.Px(12), 0, UI.Px(32), UI.Px(32)), Padding = new Padding(UI.Px(10)), HonorPadding = true };
        var t = Column(UI.Surface);
        var titleRow = new BufferedTable { Dock = DockStyle.Fill, RowCount = 1, ColumnCount = 2, BackColor = UI.Surface };
        titleRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        titleRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        titleRow.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        titleRow.Controls.Add(new TextLabel("Action library", 12f, true) { PadLeft = UI.Px(6), AutoFit = false, Dock = DockStyle.Fill }, 0, 0);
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
            ReleaseToggledShortcutHold(name);
            customActions.RemoveAll(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            foreach (var map in AllBindingMaps())
                foreach (var key in map.Where(p => p.Value.Equals(name, StringComparison.OrdinalIgnoreCase)).Select(p => p.Key).ToList())
                    map.Remove(key);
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
            : libraryScope?.SelectedIndex == 2 ? "No custom actions yet. Create your first one on the left." : "No actions available.";
        int actionCount = rows.Count(row => row.Kind == RowKind.Item);
        libraryCount.Text = actionCount == 1 ? "1 action" : $"{actionCount} actions";
        libraryList.SetRows(rows, true);
    }

    void UpdateNewActionForm()
    {
        if (assignButton == null) return;   // editor still being built
        bool shortcut = typeChoice.SelectedIndex == 0;
        shortcutBlock.Visible = shortcut;
        commandField.Visible = !shortcut;
        testButton.Visible = !shortcut;
        assignButton.Visible = false;
        if (!shortcut && recordingShortcut) StopShortcutRecording();
        targetLabel.Text = shortcut ? "Shortcut" : "PowerShell command";

        string typed = shortcutField.Value.Trim();
        keyCaps.Value = typed;
        keyCaps.Invalid = typed.Length > 0 && !TryParseShortcut(typed, out _, out _);

        if (!recordingShortcut)
        {
            note.ForeColor = UI.TextDim;
            note.Text = shortcut
                ? "Click Record or type a combination. " + ShortcutBehaviorNote(shortcutBehaviorChoice.SelectedIndex)
                : "Runs hidden in Windows PowerShell each time the button is pressed. Only use commands you trust.";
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
        if (ShortcutModifierName(e.KeyCode) is { } modifier)
        {
            pressedShortcutModifiers.Add(e.KeyCode);
            recordedShortcutModifiers.Add(modifier);
            ShowNote("Modifier held. Press another key, or release it to record the modifier alone.", UI.TextDim);
            return;
        }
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
        if (pressedShortcutModifiers.Any(key => ShortcutModifierName(key) == "Ctrl") || e.Control) parts.Add("Ctrl");
        if (pressedShortcutModifiers.Any(key => ShortcutModifierName(key) == "Alt") || e.Alt) parts.Add("Alt");
        if (pressedShortcutModifiers.Any(key => ShortcutModifierName(key) == "Shift") || e.Shift) parts.Add("Shift");
        if (pressedShortcutModifiers.Any(key => ShortcutModifierName(key) == "Win")) parts.Add("Win");
        parts.Add(key);
        shortcutField.Value = string.Join(" + ", parts);
        StopShortcutRecording();
        ShowNote($"Recorded {shortcutField.Value}.", UI.Good);
    }

    void CaptureShortcutModifierKeyUp(KeyEventArgs e)
    {
        if (ShortcutModifierName(e.KeyCode) == null) return;

        pressedShortcutModifiers.Remove(e.KeyCode);
        if (pressedShortcutModifiers.Count > 0 || recordedShortcutModifiers.Count == 0) return;

        var parts = new[] { "Ctrl", "Alt", "Shift", "Win" }
            .Where(recordedShortcutModifiers.Contains)
            .ToList();
        shortcutField.Value = string.Join(" + ", parts);
        StopShortcutRecording();
        ShowNote($"Recorded {shortcutField.Value}.", UI.Good);
    }

    static string? ShortcutModifierName(Keys key) => key switch
    {
        Keys.ControlKey or Keys.LControlKey or Keys.RControlKey => "Ctrl",
        Keys.ShiftKey or Keys.LShiftKey or Keys.RShiftKey => "Shift",
        Keys.Menu or Keys.LMenu or Keys.RMenu => "Alt",
        Keys.LWin or Keys.RWin => "Win",
        _ => null
    };

    static string? ShortcutKeyName(Keys key)
    {
        int value = (int)key;
        if (value >= (int)Keys.A && value <= (int)Keys.Z) return ((char)('A' + value - (int)Keys.A)).ToString();
        if (value >= (int)Keys.D0 && value <= (int)Keys.D9) return ((char)('0' + value - (int)Keys.D0)).ToString();
        if (value >= (int)Keys.NumPad0 && value <= (int)Keys.NumPad9) return "Numpad" + (value - (int)Keys.NumPad0);
        if (value >= (int)Keys.F1 && value <= (int)Keys.F24) return "F" + (value - (int)Keys.F1 + 1);
        string? knownName = key switch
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
            Keys.CapsLock => "CapsLock",
            Keys.NumLock => "NumLock",
            Keys.Scroll => "ScrollLock",
            Keys.Pause => "Pause",
            Keys.Apps => "Apps",
            Keys.Clear => "Clear",
            Keys.Select => "Select",
            Keys.Print => "Print",
            Keys.Execute => "Execute",
            Keys.Help => "Help",
            Keys.Multiply => "NumpadMultiply",
            Keys.Add => "NumpadAdd",
            Keys.Separator => "NumpadSeparator",
            Keys.Subtract => "NumpadSubtract",
            Keys.Decimal => "NumpadDecimal",
            Keys.Divide => "NumpadDivide",
            Keys.OemSemicolon => "SemicolonKey",
            Keys.Oemplus => "EqualsKey",
            Keys.Oemcomma => "CommaKey",
            Keys.OemMinus => "MinusKey",
            Keys.OemPeriod => "PeriodKey",
            Keys.OemQuestion => "SlashKey",
            Keys.Oemtilde => "BacktickKey",
            Keys.OemOpenBrackets => "LeftBracketKey",
            Keys.OemPipe => "BackslashKey",
            Keys.OemCloseBrackets => "RightBracketKey",
            Keys.OemQuotes => "QuoteKey",
            Keys.Oem8 => "Oem8",
            Keys.Oem102 => "IntlBackslashKey",
            Keys.BrowserBack => "BrowserBack",
            Keys.BrowserForward => "BrowserForward",
            Keys.BrowserRefresh => "BrowserRefresh",
            Keys.BrowserStop => "BrowserStop",
            Keys.BrowserSearch => "BrowserSearch",
            Keys.BrowserFavorites => "BrowserFavorites",
            Keys.BrowserHome => "BrowserHome",
            Keys.VolumeMute => "VolumeMute",
            Keys.VolumeDown => "VolumeDown",
            Keys.VolumeUp => "VolumeUp",
            Keys.MediaNextTrack => "MediaNextTrack",
            Keys.MediaPreviousTrack => "MediaPreviousTrack",
            Keys.MediaStop => "MediaStop",
            Keys.MediaPlayPause => "MediaPlayPause",
            Keys.LaunchMail => "LaunchMail",
            Keys.SelectMedia => "SelectMedia",
            Keys.LaunchApplication1 => "LaunchApplication1",
            Keys.LaunchApplication2 => "LaunchApplication2",
            _ => null
        };
        if (knownName != null) return knownName;
        return value is > 0 and < 0xFF ? $"VK_{value:X2}" : null;
    }

    void StopShortcutRecording()
    {
        recordingShortcut = false;
        if (shortcutCaptureHook != IntPtr.Zero)
        {
            if (UnhookWindowsHookEx(shortcutCaptureHook))
                shortcutCaptureHook = IntPtr.Zero;
            else
                SetStatus($"Couldn't stop keyboard capture (Win32 error {Marshal.GetLastWin32Error()}).");
        }
        pressedShortcutModifiers.Clear();
        recordedShortcutModifiers.Clear();
        if (recordShortcutButton != null) recordShortcutButton.Text = "Record";
    }

    bool StartShortcutCaptureHook(out int error)
    {
        error = 0;
        if (shortcutCaptureHook != IntPtr.Zero) return true;

        shortcutCaptureHook = SetWindowsHookEx(WhKeyboardLl, shortcutCaptureHookProc, GetModuleHandle(null), 0);
        if (shortcutCaptureHook != IntPtr.Zero) return true;

        error = Marshal.GetLastWin32Error();
        return false;
    }

    IntPtr ShortcutCaptureHookCallback(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0 && recordingShortcut)
        {
            int message = wParam.ToInt32();
            if (message is WmKeyDown or WmSysKeyDown or WmKeyUp or WmSysKeyUp)
            {
                var input = Marshal.PtrToStructure<LowLevelKeyboardInput>(lParam);
                if (input.VkCode is > 0 and < 0xFF)
                {
                    var key = (Keys)input.VkCode;
                    if (message is WmKeyDown or WmSysKeyDown)
                        CaptureShortcutKey(new KeyEventArgs(key));
                    else
                        CaptureShortcutModifierKeyUp(new KeyEventArgs(key));
                    return new IntPtr(1);
                }
            }
        }

        return CallNextHookEx(shortcutCaptureHook, code, wParam, lParam);
    }

    void EditCustomAction(CustomAction action)
    {
        // Types 0 and 1 are the old mouse hold/click actions. They keep working, but the editor only offers
        // shortcuts and PowerShell now, so editing one starts a conversion.
        bool legacy = action.Type < 2;
        editingActionName = action.Name;
        nameField.Value = action.Name;
        typeChoice.SelectedIndex = action.Type == 3 ? 1 : 0;
        shortcutField.Value = action.Type == 2 ? action.Shortcut ?? "" : "";
        shortcutBehaviorChoice.SelectedIndex = Enum.IsDefined(typeof(ShortcutBehavior), action.KeyBehavior)
            ? (int)action.KeyBehavior
            : 0;
        commandField.Value = action.Type == 3 ? action.PowerShellCommand ?? "" : "";
        StopShortcutRecording();
        UpdateNewActionForm();
        UpdateEditorButtons();
        ShowNote(legacy
            ? $"“{action.Name}” is an old mouse button action. Pick a shortcut or script and save to replace it. Buttons using it keep their assignment."
            : $"Editing “{action.Name}”. Saving keeps its existing button assignments.", UI.TextDim);
        RefreshLibrary();
    }

    void ResetActionEditor()
    {
        StopShortcutRecording();
        editingActionName = null;
        nameField.Value = "";
        shortcutField.Value = "";
        shortcutBehaviorChoice.SelectedIndex = 0;
        commandField.Value = "";
        typeChoice.SelectedIndex = 0;
        UpdateNewActionForm();
        UpdateEditorButtons();
        RefreshLibrary();
    }

    void UpdateEditorButtons()
    {
        if (saveActionButton == null) return;
        bool editing = editingActionName != null;
        editorTitle.Text = editing ? "Edit action" : "New action";
        saveActionButton.Text = editing ? "Update action" : "Save action";
        cancelActionButton.Visible = editing;
    }

    void ShowNote(string text, Color color)
    {
        note.Text = text;
        note.ForeColor = color;
    }

    static string ShortcutBehaviorNote(int selectedIndex) => selectedIndex switch
    {
        1 => "Hold stays down while the assigned button is held. Wheel inputs send once.",
        2 => "Toggle hold stays down until this action is triggered again. Wheel inputs toggle normally.",
        _ => "Sends and releases the combination once."
    };

    void SaveCustomAction()
    {
        string name = nameField.Value.Trim();
        bool isShortcut = typeChoice.SelectedIndex == 0;
        int type = isShortcut ? 2 : 3;

        if (name.Length == 0) { ShowNote("Give the action a name first.", UI.Danger); nameField.FocusInput(); return; }
        if (name.Equals(Inherit, StringComparison.OrdinalIgnoreCase) ||
            name.Equals(UseGlobalBinding, StringComparison.OrdinalIgnoreCase))
        {
            ShowNote("That name is reserved for binding inheritance.", UI.Danger);
            nameField.FocusInput();
            return;
        }
        if (actions.ContainsKey(name)) { ShowNote($"“{name}” is already a built-in action. Pick another name.", UI.Danger); nameField.FocusInput(); return; }
        if (customActions.Any(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase) &&
                                   !a.Name.Equals(editingActionName, StringComparison.OrdinalIgnoreCase)))
        {
            ShowNote($"“{name}” already exists. Pick another name.", UI.Danger);
            nameField.FocusInput();
            return;
        }

        string? key = null, command = null;
        if (isShortcut)
        {
            key = shortcutField.Value.Trim();
            if (!TryParseShortcut(key, out _, out var error)) { ShowNote(error ?? "That shortcut isn't valid.", UI.Danger); shortcutField.FocusInput(); return; }
        }
        else
        {
            command = commandField.Value.Trim();
            if (command.Length == 0) { ShowNote("Enter a PowerShell command first.", UI.Danger); commandField.FocusInput(); return; }
        }

        string? previousName = editingActionName;
        if (previousName != null && !previousName.Equals(name, StringComparison.OrdinalIgnoreCase))
        {
            foreach (var map in AllBindingMaps())
                foreach (var binding in map.Where(p => p.Value.Equals(previousName, StringComparison.OrdinalIgnoreCase)).ToList())
                    map[binding.Key] = name;
        }
        if (previousName != null) ReleaseToggledShortcutHold(previousName);
        customActions.RemoveAll(a => a.Name.Equals(previousName ?? name, StringComparison.OrdinalIgnoreCase));
        customActions.Add(new CustomAction(name, type, null, key, command)
        {
            KeyBehavior = isShortcut && Enum.IsDefined(typeof(ShortcutBehavior), shortcutBehaviorChoice.SelectedIndex)
                ? (ShortcutBehavior)shortcutBehaviorChoice.SelectedIndex
                : ShortcutBehavior.SendOnce
        });
        SaveConfig();

        // Back to a blank editor, show the result in the library, and offer the next step.
        ResetActionEditor();
        if (libraryScope != null && libraryScope.SelectedIndex == 1) libraryScope.SelectedIndex = 2;
        ShowNote(previousName == null
            ? $"Saved “{name}”. Assign it to a button to start using it."
            : $"Updated “{name}”. Existing button assignments are preserved.", UI.Good);
        assignButton.Visible = true;
    }

    // ── shared list content ──────────────────────────────────────────────────────────────────
    // forSource is set when the list is for assigning a button (not the library): it hides actions that make no
    // sense there and, on the shift layer, adds the "Same as base layer" row.
    List<ListRow> BuildRows(string? selectedName, string filter, bool deletable, string? forSource = null, int libraryScopeIndex = 0, bool forTapGesture = false)
    {
        var all = actions.Values.Concat(customActions.Select(c => c.ToDef())).ToList();
        var priorityNames = new List<string>();
        if (deletable && libraryScopeIndex == 1) all.RemoveAll(a => a.Category == "Custom actions");
        else if (deletable && libraryScopeIndex == 2) all.RemoveAll(a => a.Category != "Custom actions");
        if (forSource != null)
        {
            // A layer switch needs a diverted button that has a press and a release: not the wheel, not left/right click.
            bool cannotShift = forTapGesture || forSource is ScrollUp or ScrollDown or "Left click" or "Right click";
            if (editingShift || cannotShift) all.RemoveAll(a => a.Name == ShiftHold);
            if (editingAppProfile != null)
            {
                all.Insert(0, new ActionDef(UseGlobalBinding, "Layers", "Layer", "Use this button's global binding", null, null));
                priorityNames.Add(UseGlobalBinding);
                if (editingShift)
                {
                    all.Insert(1, new ActionDef(Inherit, "Layers", "Layer", "Use this app profile's base-layer action", null, null));
                    priorityNames.Add(Inherit);
                }
            }
            else if (editingShift)
            {
                all.Insert(0, new ActionDef(Inherit, "Layers", "Layer", "Do whatever this button does on the base layer", null, null));
                priorityNames.Add(Inherit);
            }
            priorityNames.Add("Unassigned");
        }
        all = all.Where(a => filter.Length == 0 || UI.Has(a.Name, filter) || UI.Has(a.Category, filter) || UI.Has(a.Detail, filter)).ToList();

        var rows = new List<ListRow>();
        foreach (var name in priorityNames)
        {
            var a = all.FirstOrDefault(a => a.Name == name);
            if (a != null) rows.Add(new ListRow
            {
                Kind = RowKind.Item, Title = a.Name, Subtitle = a.Detail, Tag = a.Name,
                Selected = a.Name == selectedName
            });
        }
        var categorized = all.Where(a => !priorityNames.Contains(a.Name)).ToList();
        foreach (var category in categorized.Select(a => a.Category).Distinct()
                     .OrderBy(c => { int i = Array.IndexOf(CategoryOrder, c); return i < 0 ? 99 : i; }))
        {
            rows.Add(new ListRow { Kind = RowKind.Header, Title = category });
            foreach (var a in categorized.Where(a => a.Category == category).OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase))
                rows.Add(new ListRow
                {
                    Kind = RowKind.Item, Title = a.Name, Subtitle = a.Detail, Tag = a.Name,
                    Selected = a.Name == selectedName,
                    Deletable = deletable && category == "Custom actions"
                });
        }
        return rows;
    }

    string GetDisplayedMapping(string source)
    {
        var profile = EditingAppProfile();
        if (editingShift)
        {
            if (profile != null && profile.ShiftBindings.TryGetValue(source, out var appOver))
                return appOver == AppBaseLayer ? AppBaseBinding(source, profile) : appOver;
            if (shiftBindings.TryGetValue(source, out var globalOver)) return globalOver;
        }
        return AppBaseBinding(source, profile);
    }

    string GetDisplayedDoubleTapMapping(string source)
    {
        var profile = EditingAppProfile();
        if (editingShift)
        {
            if (profile != null && profile.ShiftDoubleTapBindings.TryGetValue(source, out var appOver))
                return appOver == AppBaseLayer ? AppBaseDoubleTapBinding(source, profile) : appOver;
            if (shiftDoubleTapBindings.TryGetValue(source, out var globalOver)) return globalOver;
        }
        return AppBaseDoubleTapBinding(source, profile);
    }

    string GetDisplayedTripleTapMapping(string source)
    {
        var profile = EditingAppProfile();
        if (editingShift)
        {
            if (profile != null && profile.ShiftTripleTapBindings.TryGetValue(source, out var appOver))
                return appOver == AppBaseLayer ? AppBaseTripleTapBinding(source, profile) : appOver;
            if (shiftTripleTapBindings.TryGetValue(source, out var globalOver)) return globalOver;
        }
        return AppBaseTripleTapBinding(source, profile);
    }

    bool IsMappingInherited(string source) => editingAppProfile != null
        ? !EditingBindingMap(0).ContainsKey(source)
        : editingShift && !shiftBindings.ContainsKey(source);

    AppBindingProfile? EditingAppProfile() =>
        editingAppProfile != null && appProfiles.TryGetValue(editingAppProfile, out var profile) ? profile : null;

    Dictionary<string, string> EditingBindingMap(int gestureIndex)
    {
        var profile = EditingAppProfile();
        if (profile == null)
            return (editingShift, gestureIndex) switch
            {
                (false, 0) => bindings,
                (true, 0) => shiftBindings,
                (false, 1) => doubleTapBindings,
                (true, 1) => shiftDoubleTapBindings,
                (false, 2) => tripleTapBindings,
                (true, 2) => shiftTripleTapBindings,
                _ => throw new ArgumentOutOfRangeException(nameof(gestureIndex))
            };
        return (editingShift, gestureIndex) switch
        {
            (false, 0) => profile.Bindings,
            (true, 0) => profile.ShiftBindings,
            (false, 1) => profile.DoubleTapBindings,
            (true, 1) => profile.ShiftDoubleTapBindings,
            (false, 2) => profile.TripleTapBindings,
            (true, 2) => profile.ShiftTripleTapBindings,
            _ => throw new ArgumentOutOfRangeException(nameof(gestureIndex))
        };
    }

    // ── button handling ──────────────────────────────────────────────────────────────────────
    // Which action a source runs right now: the shift layer's override while any shift button is held, else the base.
    string ResolveBinding(string source, string? processName) =>
        ResolveLayerBinding(source, processName, gestureIndex: 0);

    string ResolveDoubleTapBinding(string source, string? processName) =>
        ResolveLayerBinding(source, processName, gestureIndex: 1);

    string ResolveTripleTapBinding(string source, string? processName) =>
        ResolveLayerBinding(source, processName, gestureIndex: 2);

    void HandleButton(string source, bool pressed)
    {
        // Always process release, even if interception was disabled meanwhile.
        if (!pressed)
        {
            if (buttonPresses.Remove(source, out var press))
            {
                if (press.TapCount == 1)
                {
                    if (press.IsImmediate) ReleaseSource(source);
                    SchedulePendingTap(source, press, tapCount: 1);
                }
                else if (press.TapCount == 2)
                {
                    if (press.TripleTapActionName != "Unassigned")
                        SchedulePendingTap(source, press, tapCount: 2);
                    else if (press.DoubleTapActionName != "Unassigned")
                        ExecuteAction(source, press.DoubleTapActionName, allowHold: false);
                }
                else if (press.TripleTapActionName != "Unassigned")
                    ExecuteAction(source, press.TripleTapActionName, allowHold: false);
                return;
            }
            ReleaseSource(source);
            return;
        }

        if (activeMouseTargets.ContainsKey(source) || pendingLeftClicks.ContainsKey(source) ||
            shiftHolders.Contains(source) || buttonPresses.ContainsKey(source)) return;

        if (pendingTaps.TryGetValue(source, out var pending))
        {
            CancelPendingTap(source, pending);
            buttonPresses[source] = new ButtonPress(
                pending.ActionName,
                pending.DoubleTapActionName,
                pending.TripleTapActionName,
                pending.TapCount + 1,
                false,
                pending.SingleActionAlreadyExecuted);
            return;
        }

        // Resolved once, at press time, so the release below always undoes what this press did even if the
        // layer changed while the button was held.
        string? processName = ForegroundProcessName();
        string actionName = ResolveBinding(source, processName);
        string doubleTapAction = ResolveDoubleTapBinding(source, processName);
        string tripleTapAction = ResolveTripleTapBinding(source, processName);
        bool hasTapGesture = doubleTapAction != "Unassigned" || tripleTapAction != "Unassigned";
        if (actionName == ShiftHold)
        {
            if (shiftHolders.Count == 0) SetStatus("Shift layer active.");
            shiftHolders.Add(source);
            if (hasTapGesture)
                buttonPresses[source] = new ButtonPress(actionName, doubleTapAction, tripleTapAction, 1, true, true);
            return;
        }

        if (hasTapGesture)
        {
            bool immediate = IsHoldAction(actionName);
            if (immediate) ExecuteAction(source, actionName, allowHold: true);
            buttonPresses[source] = new ButtonPress(
                actionName, doubleTapAction, tripleTapAction, 1, immediate, immediate);
            return;
        }

        ExecuteAction(source, actionName, allowHold: true);
    }

    bool IsHoldAction(string actionName)
    {
        var def = GetActionMap().GetValueOrDefault(actionName);
        return def?.CustomType == 0 ||
               (def?.Kind == "Keyboard shortcut" && def.KeyBehavior != ShortcutBehavior.SendOnce) ||
               actionName is "Left button (hold)" or "Right button (hold)" or "Middle button (hold)";
    }

    void SchedulePendingTap(string source, ButtonPress press, int tapCount)
    {
        var timer = new System.Windows.Forms.Timer { Interval = DoubleTapWindowMs };
        var pending = new PendingTap(
            press.ActionName,
            press.DoubleTapActionName,
            press.TripleTapActionName,
            tapCount,
            press.SingleActionAlreadyExecuted,
            timer);
        timer.Tick += (_, _) =>
        {
            if (!pendingTaps.TryGetValue(source, out var current) || !ReferenceEquals(current, pending)) return;
            pendingTaps.Remove(source);
            timer.Stop();
            timer.Dispose();
            string actionName = tapCount == 1 ? press.ActionName : press.DoubleTapActionName;
            bool actionAlreadyExecuted = tapCount == 1 && press.SingleActionAlreadyExecuted;
            if (!actionAlreadyExecuted && actionName != "Unassigned")
                ExecuteAction(source, actionName, allowHold: false);
        };
        pendingTaps[source] = pending;
        timer.Start();
    }

    void CancelPendingTap(string source, PendingTap pending)
    {
        pendingTaps.Remove(source);
        pending.Timer.Stop();
        pending.Timer.Dispose();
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
            string text = def.Shortcut ?? (def.Detail.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? def.Detail.Substring(prefix.Length) : def.Detail);
            if (!TryParseShortcut(text, out var keys, out _)) return;
            switch (def.KeyBehavior)
            {
                case ShortcutBehavior.Hold when allowHold:
                    BeginShortcutHold(source, keys);
                    break;
                case ShortcutBehavior.ToggleHold:
                    ToggleShortcutHold(actionName, keys);
                    break;
                default:
                    SendShortcutOnce(keys);
                    break;
            }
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

        string action = ResolveBinding(source, ForegroundProcessName());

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
        bool shiftReachable = DivertedButtons.Any(b =>
            BaseBinding(b) == ShiftHold || appProfiles.Values.Any(profile => AppBaseBinding(b, profile) == ShiftHold));
        foreach (var source in new[] { ScrollUp, ScrollDown })
        {
            if (BaseBinding(source) != source) return true;
            if (shiftReachable && shiftBindings.TryGetValue(source, out var over) && over != source) return true;
            foreach (var profile in appProfiles.Values)
            {
                if (AppBaseBinding(source, profile) != source) return true;
                if (shiftReachable && profile.ShiftBindings.TryGetValue(source, out var appOver) &&
                    appOver != source && appOver != AppBaseLayer) return true;
            }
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
                bool need = WheelNeeded() || invertScroll || smoothScrolling;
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
        ReleaseShortcutHold(source);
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
        var shortcutKeys = activeShortcutHolds.Values
            .Concat(toggledShortcutHolds.Values)
            .SelectMany(keys => keys)
            .Distinct()
            .ToList();
        activeMouseTargets.Clear();
        heldTargetCounts.Clear();
        activeShortcutHolds.Clear();
        toggledShortcutHolds.Clear();
        heldShortcutKeyCounts.Clear();
        shiftHolders.Clear();
        buttonPresses.Clear();
        foreach (var timer in pendingLeftClicks.Values)
        {
            timer.Stop();
            timer.Dispose();
        }
        pendingLeftClicks.Clear();
        foreach (var timer in timedMouseReleases.Values)
        {
            timer.Stop();
            timer.Dispose();
        }
        timedMouseReleases.Clear();
        foreach (var pending in pendingTaps.Values)
        {
            pending.Timer.Stop();
            pending.Timer.Dispose();
        }
        pendingTaps.Clear();
        wheelAccum = 0; wheelInject = 0;
        foreach (var target in targets) SendMouseTarget(target, false);
        if (shortcutKeys.Count > 0) SendKeyChanges(shortcutKeys, down: false);
    }

    // ── keyboard shortcuts ───────────────────────────────────────────────────────────────────
    // Sent as real key events rather than SendKeys, because SendKeys cannot press the Windows key. That is why
    // "Screenshot" (Win + Shift + S) and "Task view" (Win + Tab) used to do nothing.
    static readonly Dictionary<string, byte> KeyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ctrl"] = 0x11, ["control"] = 0x11, ["shift"] = 0x10, ["alt"] = 0x12, ["win"] = 0x5B, ["windows"] = 0x5B,
        ["capslock"] = 0x14, ["pause"] = 0x13, ["numlock"] = 0x90, ["scrolllock"] = 0x91, ["apps"] = 0x5D,
        ["clear"] = 0x0C, ["select"] = 0x29, ["print"] = 0x2A, ["execute"] = 0x2B, ["help"] = 0x2F,
        ["numpadmultiply"] = 0x6A, ["numpadadd"] = 0x6B, ["numpadseparator"] = 0x6C,
        ["numpadsubtract"] = 0x6D, ["numpaddecimal"] = 0x6E, ["numpaddivide"] = 0x6F,
        ["numpad0"] = 0x60, ["numpad1"] = 0x61, ["numpad2"] = 0x62, ["numpad3"] = 0x63, ["numpad4"] = 0x64,
        ["numpad5"] = 0x65, ["numpad6"] = 0x66, ["numpad7"] = 0x67, ["numpad8"] = 0x68, ["numpad9"] = 0x69,
        ["semicolonkey"] = 0xBA, [";"] = 0xBA,
        ["equalskey"] = 0xBB, ["equals"] = 0xBB, ["oemplus"] = 0xBB, ["="] = 0xBB,
        ["commakey"] = 0xBC, [","] = 0xBC,
        ["minuskey"] = 0xBD, ["oemminus"] = 0xBD, ["-"] = 0xBD,
        ["periodkey"] = 0xBE, ["."] = 0xBE,
        ["slashkey"] = 0xBF, ["/"] = 0xBF,
        ["backtickkey"] = 0xC0, ["`"] = 0xC0,
        ["leftbracketkey"] = 0xDB, ["["] = 0xDB,
        ["backslashkey"] = 0xDC, ["\\"] = 0xDC,
        ["rightbracketkey"] = 0xDD, ["]"] = 0xDD,
        ["quotekey"] = 0xDE, ["'"] = 0xDE,
        ["oem8"] = 0xDF, ["intlbackslashkey"] = 0xE2,
        ["browserback"] = 0xA6, ["browserforward"] = 0xA7, ["browserrefresh"] = 0xA8,
        ["browserstop"] = 0xA9, ["browsersearch"] = 0xAA, ["browserfavorites"] = 0xAB, ["browserhome"] = 0xAC,
        ["volumemute"] = 0xAD, ["volumedown"] = 0xAE, ["volumeup"] = 0xAF,
        ["medianexttrack"] = 0xB0, ["mediaprevioustrack"] = 0xB1, ["mediastop"] = 0xB2,
        ["mediaplaypause"] = 0xB3, ["launchmail"] = 0xB4, ["selectmedia"] = 0xB5,
        ["launchapplication1"] = 0xB6, ["launchapplication2"] = 0xB7,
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
            else if (part.StartsWith("VK_", StringComparison.OrdinalIgnoreCase) &&
                     byte.TryParse(part.AsSpan(3), System.Globalization.NumberStyles.HexNumber,
                         System.Globalization.CultureInfo.InvariantCulture, out byte genericVk) &&
                     genericVk is > 0 and < 0xFF)
                keys.Add(genericVk);
            else { error = $"Don't recognise “{part}”. Try Ctrl, Shift, Alt, Win, a letter, a number, F1–F24, MinusKey or VK_XX."; return false; }
        }
        return true;
    }

    static uint ExtendedFlag(byte vk) =>
        (vk >= 0x21 && vk <= 0x28) || vk is 0x2C or 0x2D or 0x2E or 0x5B or 0x5C or 0x5D or 0x6F or 0x90 ||
        vk is >= 0xA6 and <= 0xB7 ? 1u : 0u;

    void SendShortcut(List<byte> keys)
    {
        var inputs = new NativeInput[keys.Count * 2];
        for (int i = 0; i < keys.Count; i++)
        {
            inputs[i] = CreateKeyboardInput(keys[i], ExtendedFlag(keys[i]));
            int releaseIndex = keys.Count + keys.Count - i - 1;
            inputs[releaseIndex] = CreateKeyboardInput(keys[i], ExtendedFlag(keys[i]) | 2u);
        }

        uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<NativeInput>());
        if (sent == inputs.Length) return;

        var releases = keys.AsEnumerable().Reverse()
            .Select(key => CreateKeyboardInput(key, ExtendedFlag(key) | 2u))
            .ToArray();
        if (releases.Length > 0) SendInput((uint)releases.Length, releases, Marshal.SizeOf<NativeInput>());
        SetStatus("Windows could not send the keyboard shortcut.");
    }

    void SendShortcutOnce(List<byte> keys)
    {
        if (heldShortcutKeyCounts.Count == 0)
        {
            SendShortcut(keys);
            return;
        }

        var pressedKeys = keys.Distinct().ToList();
        if (AcquireShortcutKeys(pressedKeys))
            ReleaseShortcutKeys(pressedKeys);
    }

    void BeginShortcutHold(string source, List<byte> keys)
    {
        if (activeShortcutHolds.ContainsKey(source)) return;
        var heldKeys = keys.Distinct().ToList();
        if (AcquireShortcutKeys(heldKeys))
            activeShortcutHolds[source] = heldKeys;
    }

    void ToggleShortcutHold(string actionName, List<byte> keys)
    {
        if (toggledShortcutHolds.Remove(actionName, out var heldKeys))
        {
            ReleaseShortcutKeys(heldKeys);
            return;
        }

        heldKeys = keys.Distinct().ToList();
        if (AcquireShortcutKeys(heldKeys))
            toggledShortcutHolds[actionName] = heldKeys;
    }

    void ReleaseToggledShortcutHold(string actionName)
    {
        if (toggledShortcutHolds.Remove(actionName, out var heldKeys))
            ReleaseShortcutKeys(heldKeys);
    }

    void ReleaseShortcutHold(string source)
    {
        if (activeShortcutHolds.Remove(source, out var heldKeys))
            ReleaseShortcutKeys(heldKeys);
    }

    bool AcquireShortcutKeys(List<byte> keys)
    {
        var newKeys = keys.Where(key => !heldShortcutKeyCounts.ContainsKey(key)).ToList();
        if (newKeys.Count > 0 && !SendKeyChanges(newKeys, down: true))
            return false;

        foreach (byte key in keys)
            heldShortcutKeyCounts[key] = heldShortcutKeyCounts.GetValueOrDefault(key) + 1;
        return true;
    }

    void ReleaseShortcutKeys(List<byte> keys)
    {
        var releasedKeys = new List<byte>();
        foreach (byte key in keys)
        {
            int count = heldShortcutKeyCounts.GetValueOrDefault(key) - 1;
            if (count <= 0)
            {
                heldShortcutKeyCounts.Remove(key);
                releasedKeys.Add(key);
            }
            else heldShortcutKeyCounts[key] = count;
        }

        if (releasedKeys.Count > 0) SendKeyChanges(releasedKeys, down: false);
    }

    bool SendKeyChanges(List<byte> keys, bool down)
    {
        var orderedKeys = down ? keys.ToArray() : keys.AsEnumerable().Reverse().ToArray();
        var inputs = orderedKeys
            .Select(key => CreateKeyboardInput(key, ExtendedFlag(key) | (down ? 0u : 2u)))
            .ToArray();
        if (inputs.Length == 0) return true;

        uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<NativeInput>());
        if (sent == inputs.Length) return true;

        if (down && sent > 0)
        {
            var releases = orderedKeys.Take((int)sent).Reverse()
                .Select(key => CreateKeyboardInput(key, ExtendedFlag(key) | 2u))
                .ToArray();
            SendInput((uint)releases.Length, releases, Marshal.SizeOf<NativeInput>());
        }
        else if (!down && sent < inputs.Length)
        {
            var retries = orderedKeys.Skip((int)sent)
                .Select(key => CreateKeyboardInput(key, ExtendedFlag(key) | 2u))
                .ToArray();
            if (retries.Length > 0) SendInput((uint)retries.Length, retries, Marshal.SizeOf<NativeInput>());
        }

        SetStatus("Windows could not update the held keyboard shortcut.");
        return false;
    }

    static NativeInput CreateKeyboardInput(byte key, uint flags) => new()
    {
        Type = 1,
        Data = new NativeInputUnion
        {
            Keyboard = new NativeKeyboardInput { VirtualKey = key, Flags = flags }
        }
    };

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

        if (name.StartsWith("Left", StringComparison.OrdinalIgnoreCase))
        {
            var input = new[]
            {
                new NativeInput
                {
                    Type = 0,
                    Data = new NativeInputUnion
                    {
                        Mouse = new NativeMouseInput { Flags = down ? 0x0002u : 0x0004u }
                    }
                }
            };
            if (SendInput(1, input, Marshal.SizeOf<NativeInput>()) != 1)
                SetStatus("Windows could not inject the left mouse button.");
            return;
        }

        uint flag;
        uint data = 0;

        if (name.StartsWith("Right", StringComparison.OrdinalIgnoreCase))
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
        string source = $"$synthetic-left-click-{++timedMouseReleaseSequence}";
        BeginMouseTargetHold(source, "Left mouse button");

        var timer = new System.Windows.Forms.Timer { Interval = SyntheticClickDurationMs };
        timedMouseReleases[source] = timer;
        timer.Tick += (_, _) =>
        {
            if (!timedMouseReleases.Remove(source, out var current) || !ReferenceEquals(current, timer)) return;
            timer.Stop();
            timer.Dispose();
            ReleaseSource(source);
        };
        timer.Start();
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
        [FieldOffset(0)] public NativeKeyboardInput Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct NativeKeyboardInput
    {
        public ushort VirtualKey;
        public ushort ScanCode;
        public uint Flags;
        public uint Time;
        public UIntPtr ExtraInfo;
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

    string AppBaseBinding(string source, AppBindingProfile? profile) =>
        profile != null && profile.Bindings.TryGetValue(source, out var appOver) ? appOver : BaseBinding(source);

    string AppBaseDoubleTapBinding(string source, AppBindingProfile? profile) =>
        profile != null && profile.DoubleTapBindings.TryGetValue(source, out var appOver) ? appOver : BaseDoubleTapBinding(source);

    string BaseTripleTapBinding(string source) =>
        tripleTapBindings.TryGetValue(source, out var v) ? v : "Unassigned";

    string AppBaseTripleTapBinding(string source, AppBindingProfile? profile) =>
        profile != null && profile.TripleTapBindings.TryGetValue(source, out var appOver) ? appOver : BaseTripleTapBinding(source);

    string BaseGestureBinding(string source, int gestureIndex) => gestureIndex switch
    {
        0 => BaseBinding(source),
        1 => BaseDoubleTapBinding(source),
        2 => BaseTripleTapBinding(source),
        _ => throw new ArgumentOutOfRangeException(nameof(gestureIndex))
    };

    AppBindingProfile? FocusedAppProfileFor(string? processName) =>
        processName != null && appProfiles.TryGetValue(processName, out var profile) ? profile : null;

    AppBindingProfile? RunningAppProfileFor() =>
        runningAppProfileKeys.Count > 0 ? runningAppProfile : null;

    string ResolveLayerBinding(string source, string? processName, int gestureIndex)
    {
        var focusedProfile = FocusedAppProfileFor(processName);
        var runningProfile = RunningAppProfileFor();
        var globalBase = gestureIndex switch
        {
            0 => bindings,
            1 => doubleTapBindings,
            2 => tripleTapBindings,
            _ => throw new ArgumentOutOfRangeException(nameof(gestureIndex))
        };
        var globalShift = gestureIndex switch
        {
            0 => shiftBindings,
            1 => shiftDoubleTapBindings,
            2 => shiftTripleTapBindings,
            _ => throw new ArgumentOutOfRangeException(nameof(gestureIndex))
        };

        string GlobalBase() => globalBase.TryGetValue(source, out var value)
            ? value
            : gestureIndex == 0 ? DefaultMappings.GetValueOrDefault(source, "Unassigned") : "Unassigned";

        string ProfileBase(AppBindingProfile profile)
        {
            var profileBase = gestureIndex switch
            {
                0 => profile.Bindings,
                1 => profile.DoubleTapBindings,
                2 => profile.TripleTapBindings,
                _ => throw new ArgumentOutOfRangeException(nameof(gestureIndex))
            };
            return profileBase.TryGetValue(source, out var value) ? value : GlobalBase();
        }

        string? ProfileShift(AppBindingProfile? profile)
        {
            if (profile == null) return null;
            var profileShift = gestureIndex switch
            {
                0 => profile.ShiftBindings,
                1 => profile.ShiftDoubleTapBindings,
                2 => profile.ShiftTripleTapBindings,
                _ => throw new ArgumentOutOfRangeException(nameof(gestureIndex))
            };
            if (!profileShift.TryGetValue(source, out var value)) return null;
            return value == AppBaseLayer ? ProfileBase(profile) : value;
        }

        if (shiftHolders.Count > 0)
        {
            string? focusedShift = ProfileShift(focusedProfile);
            if (focusedShift != null) return focusedShift;
            string? runningShift = ProfileShift(runningProfile);
            if (runningShift != null) return runningShift;
            if (globalShift.TryGetValue(source, out var globalOver)) return globalOver;
        }

        if (focusedProfile != null && (gestureIndex switch
                {
                    0 => focusedProfile.Bindings,
                    1 => focusedProfile.DoubleTapBindings,
                    2 => focusedProfile.TripleTapBindings,
                    _ => throw new ArgumentOutOfRangeException(nameof(gestureIndex))
                }).ContainsKey(source))
            return ProfileBase(focusedProfile);
        if (runningProfile != null && (gestureIndex switch
                {
                    0 => runningProfile.Bindings,
                    1 => runningProfile.DoubleTapBindings,
                    2 => runningProfile.TripleTapBindings,
                    _ => throw new ArgumentOutOfRangeException(nameof(gestureIndex))
                }).ContainsKey(source))
            return ProfileBase(runningProfile);
        return GlobalBase();
    }

    string? ForegroundProcessName()
    {
        IntPtr window = GetForegroundWindow();
        if (window == IntPtr.Zero || GetWindowThreadProcessId(window, out uint processId) == 0 || processId == 0)
            return null;

        string? windowAppId = GetWindowAppUserModelId(window);
        windowAppId ??= GetApplicationIdForProcess(processId);
        if (windowAppId != null && appProfiles.ContainsKey(windowAppId))
            return windowAppId;

        try
        {
            using var process = Process.GetProcessById((int)processId);
            if (IsSystemHostProcess(process.ProcessName))
            {
                string? childAppId = null;
                EnumChildWindows(window, (child, _) =>
                {
                    if (GetWindowThreadProcessId(child, out uint childProcessId) == 0 || childProcessId == 0 ||
                        childProcessId == processId)
                        return true;
                    string? childId = GetApplicationIdForProcess(childProcessId);
                    if (childId == null || !appProfiles.ContainsKey(childId))
                        return true;
                    childAppId = childId;
                    return false;
                }, IntPtr.Zero);
                return childAppId;
            }
            return process.ProcessName;
        }
        catch (ArgumentException) { return null; }
        catch (InvalidOperationException) { return null; }
        catch (Win32Exception) { return null; }
    }

    static string? GetWindowAppUserModelId(IntPtr window)
    {
        IPropertyStore? store = null;
        NativePropVariant value = default;
        try
        {
            Guid iid = typeof(IPropertyStore).GUID;
            if (SHGetPropertyStoreForWindow(window, ref iid, out store) < 0 || store == null)
                return null;

            var key = new NativePropertyKey(
                new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), 5);
            if (store.GetValue(ref key, out value) < 0 || value.Type != 31 || value.StringPointer == IntPtr.Zero)
                return null;
            return Marshal.PtrToStringUni(value.StringPointer);
        }
        catch (COMException) { return null; }
        finally
        {
            if (value.Type != 0) PropVariantClear(ref value);
            if (store != null && Marshal.IsComObject(store)) Marshal.ReleaseComObject(store);
        }
    }

    static string? GetApplicationIdForProcess(uint processId)
    {
        try
        {
            using var process = Process.GetProcessById((int)processId);
            var value = new StringBuilder(512);
            uint length = (uint)value.Capacity;
            return GetApplicationUserModelId(process.Handle, ref length, value) == 0
                ? value.ToString()
                : null;
        }
        catch (ArgumentException) { return null; }
        catch (InvalidOperationException) { return null; }
        catch (Win32Exception) { return null; }
    }

    IEnumerable<Dictionary<string, string>> AllBindingMaps()
    {
        yield return bindings;
        yield return shiftBindings;
        yield return doubleTapBindings;
        yield return shiftDoubleTapBindings;
        yield return tripleTapBindings;
        yield return shiftTripleTapBindings;
        foreach (var profile in appProfiles.Values)
        {
            yield return profile.Bindings;
            yield return profile.ShiftBindings;
            yield return profile.DoubleTapBindings;
            yield return profile.ShiftDoubleTapBindings;
            yield return profile.TripleTapBindings;
            yield return profile.ShiftTripleTapBindings;
        }
    }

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
        foreach (var map in AllBindingMaps())
            foreach (var key in map.Where(p => p.Value != AppBaseLayer && !known.ContainsKey(p.Value)).Select(p => p.Key).ToList())
                map.Remove(key);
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
        Add("Lock PC", "Windows", "PowerShell", "Lock workstation", "rundll32.exe user32.dll,LockWorkStation");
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

    void Add(string name, string category, string kind, string detail, string? command = null) =>
        actions[name] = new ActionDef(name, category, kind, detail, null, null, command);

    // ── persistence ──────────────────────────────────────────────────────────────────────────
    bool SaveConfig()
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
                TripleTapBindings = tripleTapBindings,
                ShiftTripleTapBindings = shiftTripleTapBindings,
                AppProfiles = appProfiles,
                CustomActions = customActions,
                PointerSpeedPercent = configuredPointerSpeed,
                InvertScroll = invertScroll,
                SmoothScrolling = smoothScrolling
            }, new JsonSerializerOptions { WriteIndented = true }));
            return true;
        }
        catch (IOException ex) { SetStatus($"Could not save settings: {ex.Message}"); }
        catch (UnauthorizedAccessException ex) { SetStatus($"Could not save settings: {ex.Message}"); }
        catch (JsonException ex) { SetStatus($"Could not save settings: {ex.Message}"); }
        catch (NotSupportedException ex) { SetStatus($"Could not save settings: {ex.Message}"); }
        return false;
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
            if (c?.TripleTapBindings != null) foreach (var x in c.TripleTapBindings) tripleTapBindings[x.Key] = x.Value;
            if (c?.ShiftTripleTapBindings != null) foreach (var x in c.ShiftTripleTapBindings) shiftTripleTapBindings[x.Key] = x.Value;
            if (c?.AppProfiles != null)
            {
                foreach (var entry in c.AppProfiles)
                {
                    if (entry.Value == null) continue;
                    var profile = new AppBindingProfile();
                    CopyBindings(entry.Value.Bindings, profile.Bindings);
                    CopyBindings(entry.Value.ShiftBindings, profile.ShiftBindings);
                    CopyBindings(entry.Value.DoubleTapBindings, profile.DoubleTapBindings);
                    CopyBindings(entry.Value.ShiftDoubleTapBindings, profile.ShiftDoubleTapBindings);
                    CopyBindings(entry.Value.TripleTapBindings, profile.TripleTapBindings);
                    CopyBindings(entry.Value.ShiftTripleTapBindings, profile.ShiftTripleTapBindings);
                    profile.ActivationCondition = entry.Value.ActivationCondition;
                    appProfiles[entry.Key] = profile;
                }
            }
            if (c?.CustomActions != null) customActions.AddRange(c.CustomActions);
            if (c?.PointerSpeedPercent is >= 0 and <= 100) configuredPointerSpeed = c.PointerSpeedPercent;
            invertScroll = c?.InvertScroll ?? false;
            smoothScrolling = c?.SmoothScrolling ?? false;
        }
        catch { }
    }

    static void CopyBindings(Dictionary<string, string>? source, Dictionary<string, string> target)
    {
        if (source == null) return;
        foreach (var binding in source) target[binding.Key] = binding.Value;
    }
}

sealed record ButtonPress(
    string ActionName,
    string DoubleTapActionName,
    string TripleTapActionName,
    int TapCount,
    bool IsImmediate,
    bool SingleActionAlreadyExecuted);
sealed record PendingTap(
    string ActionName,
    string DoubleTapActionName,
    string TripleTapActionName,
    int TapCount,
    bool SingleActionAlreadyExecuted,
    System.Windows.Forms.Timer Timer);

[StructLayout(LayoutKind.Sequential)]
struct NativePropertyKey(Guid formatId, uint propertyId)
{
    public Guid FormatId = formatId;
    public uint PropertyId = propertyId;
}

[StructLayout(LayoutKind.Sequential)]
struct NativePropVariant
{
    public ushort Type;
    public ushort Reserved1;
    public ushort Reserved2;
    public ushort Reserved3;
    public IntPtr StringPointer;
}

[ComImport]
[Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IPropertyStore
{
    [PreserveSig] int GetCount(out uint count);
    [PreserveSig] int GetAt(uint index, out NativePropertyKey key);
    [PreserveSig] int GetValue(ref NativePropertyKey key, out NativePropVariant value);
    [PreserveSig] int SetValue(ref NativePropertyKey key, ref NativePropVariant value);
    [PreserveSig] int Commit();
}

[StructLayout(LayoutKind.Sequential)]
struct NativeSize(int width, int height)
{
    public int Width = width;
    public int Height = height;
}

[ComImport]
[Guid("BCC18B79-BA16-442F-80C4-8A59C30C463B")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IShellItemImageFactory
{
    [PreserveSig]
    int GetImage(NativeSize size, uint flags, out IntPtr bitmap);
}

public enum ShortcutBehavior { SendOnce, Hold, ToggleHold }

public record ActionDef(string Name, string Category, string Kind, string Detail, int? CustomType, string? Target, string? Command = null,
    ShortcutBehavior KeyBehavior = ShortcutBehavior.SendOnce, string? Shortcut = null);

public sealed class CustomAction
{
    public string Name { get; set; } = ""; public int Type { get; set; } public string? MouseTarget { get; set; } public string? Shortcut { get; set; } public string? PowerShellCommand { get; set; }
    public ShortcutBehavior KeyBehavior { get; set; } = ShortcutBehavior.SendOnce;
    public CustomAction() { }
    public CustomAction(string n, int t, string? m, string? k, string? command) { Name = n; Type = t; MouseTarget = m; Shortcut = k; PowerShellCommand = command; }
    public string Description => Type == 2
        ? $"Keyboard shortcut · {Shortcut} · {KeyBehavior switch { ShortcutBehavior.Hold => "Hold", ShortcutBehavior.ToggleHold => "Toggle hold", _ => "Send once" }}"
        : Type == 3 ? "PowerShell · " + PowerShellCommand : (Type == 0 ? "Hold native " : "Click native ") + MouseTarget;
    public ActionDef ToDef() => Type == 3
        ? new ActionDef(Name, "Custom actions", "PowerShell", Description, Type, null, PowerShellCommand)
        : new ActionDef(Name, "Custom actions", Type == 2 ? "Keyboard shortcut" : "Mouse button", Description, Type, MouseTarget,
            KeyBehavior: KeyBehavior, Shortcut: Shortcut);
}

public sealed class Config
{
    public Dictionary<string, string> Bindings { get; set; } = new();
    public Dictionary<string, string> ShiftBindings { get; set; } = new();   // absent in older configs: loads empty
    public Dictionary<string, string> DoubleTapBindings { get; set; } = new();
    public Dictionary<string, string> ShiftDoubleTapBindings { get; set; } = new();
    public Dictionary<string, string> TripleTapBindings { get; set; } = new();
    public Dictionary<string, string> ShiftTripleTapBindings { get; set; } = new();
    public Dictionary<string, AppBindingProfile> AppProfiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<CustomAction> CustomActions { get; set; } = new();
    public int? PointerSpeedPercent { get; set; }
    public bool? InvertScroll { get; set; }
    public bool? SmoothScrolling { get; set; }
}

public sealed class AppBindingProfile
{
    public Dictionary<string, string> Bindings { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> ShiftBindings { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> DoubleTapBindings { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> ShiftDoubleTapBindings { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> TripleTapBindings { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> ShiftTripleTapBindings { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public AppProfileActivationCondition ActivationCondition { get; set; }
}

public enum AppProfileActivationCondition { Focused, WhileRunning }
