using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace ErgoControl;

/// <summary>The order here is the order the picker shows its sections in.</summary>
enum ApplicationCategory { Browsers, Communication, Productivity, Media, Creative, Development, Games, Utilities, Other }

readonly record struct UsageInfo(int Launches, DateTime LastUsed);

sealed record DiscoveredApplication(string ProfileKey, string DisplayName, string? ExecutablePath, Bitmap? IconImage)
{
    /// <summary>Packaged-app id, when Windows has one. Matches what UserAssist and the foreground-window lookup use.</summary>
    public string? Aumid { get; init; }
    public bool Running { get; set; }
    public DateTime? LastUsed { get; set; }
    public int LaunchCount { get; set; }
    public ApplicationCategory Category { get; set; } = ApplicationCategory.Other;

    /// <summary>Launched more than once in the last couple of months.</summary>
    public bool IsRecent => LastUsed is { } t && LaunchCount >= 2 && DateTime.Now - t < AppCatalog.RecentWindow;
    public bool InUse => Running || IsRecent;
}

/// <summary>
/// Decides which discovered apps are worth showing and where they belong: drops system tools, installers and
/// helper shortcuts, sorts the rest into categories, and works out which ones the user really uses.
/// </summary>
internal static class AppCatalog
{
    public static readonly TimeSpan RecentWindow = TimeSpan.FromDays(60);

    // ── what to leave out ────────────────────────────────────────────────────────────────────

    /// <summary>Process / exe names that are Windows plumbing or admin tools, never something to bind buttons for.</summary>
    static readonly HashSet<string> HiddenStems = new(StringComparer.OrdinalIgnoreCase)
    {
        "taskmgr", "mmc", "regedit", "msconfig", "services", "eventvwr", "perfmon", "resmon", "dfrgui", "cleanmgr",
        "charmap", "msinfo32", "control", "systemsettings", "lockapp", "searchapp", "searchhost", "applicationframehost",
        "textinputhost", "runtimebroker", "startmenuexperiencehost", "shellexperiencehost", "widgets", "widgetservice",
        "dwm", "sihost", "taskhostw", "ctfmon", "backgroundtaskhost", "smartscreen", "useroobebroker", "crossdeviceresume",
        "gamebar", "gamebarftserver", "phoneexperiencehost", "msedgewebview2", "winlogon", "csrss", "wininit", "conhost",
        "openconsole", "dllhost", "fontdrvhost", "ergocontrol", "magnify", "narrator", "osk", "utilman", "wscript",
        "cscript", "msiexec", "rundll32", "werfault", "wuauclt", "compattelrunner", "audiodg", "spoolsv", "mstsc_helper",
        "securityhealthsystray", "securityhealthui", "windowsterminal_helper"
    };

    /// <summary>System-folder programs people genuinely use, which the system-folder rule must not catch.</summary>
    static readonly HashSet<string> AllowedSystemStems = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "notepad", "calc", "calculator", "mspaint", "snippingtool", "wt", "windowsterminal",
        "powershell", "pwsh", "cmd", "mstsc"
    };

    /// <summary>Start-menu entries that are admin tools or Windows chrome, matched on the whole name.</summary>
    static readonly HashSet<string> HiddenNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Windows Tools", "Administrative Tools", "Control Panel", "Settings", "Task Manager", "Registry Editor",
        "Services", "Computer Management", "Event Viewer", "Resource Monitor", "Performance Monitor",
        "System Information", "System Configuration", "Task Scheduler", "Disk Cleanup", "Defragment and Optimize Drives",
        "Character Map", "Component Services", "ODBC Data Sources", "iSCSI Initiator", "Windows Memory Diagnostic",
        "Memory Diagnostics Tool", "Print Management", "Local Security Policy", "Windows PowerShell ISE", "Steps Recorder",
        "Quick Assist", "Windows Fax and Scan", "Math Input Panel", "XPS Viewer", "Windows Security",
        "Windows Defender Firewall with Advanced Security", "Get Help", "Tips", "Feedback Hub", "Microsoft Store",
        "Windows Backup", "Narrator", "On-Screen Keyboard", "Magnifier", "Speech Recognition",
        "Windows Speech Recognition", "Cortana", "Get Started", "Windows Media Player Legacy Settings"
    };

    static readonly string[] HiddenPackagePrefixes =
    {
        "windows.immersivecontrolpanel", "microsoft.windows.cortana", "microsoft.windows.secureassessmentbrowser",
        "microsoft.windows.sechealthui", "microsoft.windows.shellexperiencehost", "microsoft.windows.startmenuexperiencehost",
        "microsoft.windows.contentdeliverymanager", "microsoft.windows.oobenetworkconnectionflow", "microsoft.xboxgamecallableui",
        "microsoft.getstarted", "microsoft.gethelp", "microsoft.windowsfeedbackhub", "microsoft.windowsstore"
    };

    /// <summary>Names that mark installers, updaters, docs, runtimes and "configure me" shortcuts.</summary>
    static readonly Regex JunkName = new(
        @"\b(uninstall(er)?|set-?up|install(er|ation)?|updater|updates?|readme|read me|release notes|documentation|user guide|manual|licen[sc]e|changelog|repair|redistributable|runtime|debugger|diagnostics?|language (preferences|accessory pack)|upload center|telemetry|spreadsheet compare|database compare|wizard|crash reporter|feedback|getting started|what.?s new|web ?site|help)\b" +
        @"|developer (command prompt|powershell)|native tools|cross tools",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    static readonly Regex JunkStem = new(
        @"^(setup|install|installer|uninstall|uninstaller|uninst|unins\d*|updater|crashhandler|crashreporter|elevate)$|[-_. ](setup|installer|uninstaller|updater)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    static readonly Regex ArchSuffix = new(
        @"\s*[\(\[](x64|x86|64-?bit|32-?bit|classic)[\)\]]\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    static readonly string[] SystemDirectories =
    {
        @"\Windows\System32\", @"\Windows\SysWOW64\", @"\Windows\WinSxS\", @"\Windows\Servicing\",
        @"\Windows\Installer\", @"\Windows\Microsoft.NET\", @"\Windows\SystemApps\", @"\Package Cache\"
    };

    public static bool IsHiddenStem(string stem) => HiddenStems.Contains(stem) || JunkStem.IsMatch(stem);

    /// <summary>"Chrome (x64)" -> "Chrome".</summary>
    public static string CleanName(string name) => ArchSuffix.Replace(name.Trim(), "").Trim();

    /// <summary>True for system tools, installers and helper shortcuts that should never be offered.</summary>
    public static bool IsJunk(string cleanName, string profileKey, string? executablePath)
    {
        bool packaged = profileKey.Contains('!');
        string stem = packaged ? "" : profileKey;

        if (stem.Length > 0 && AllowedSystemStems.Contains(stem)) return false;
        if (stem.Length > 0 && IsHiddenStem(stem)) return true;
        if (HiddenNames.Contains(cleanName)) return true;
        if (JunkName.IsMatch(cleanName)) return true;
        if (packaged)
            foreach (string prefix in HiddenPackagePrefixes)
                if (profileKey.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
        if (executablePath != null)
            foreach (string dir in SystemDirectories)
                if (executablePath.Contains(dir, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    // ── categories ───────────────────────────────────────────────────────────────────────────

    static readonly Regex GamePath = new(
        @"\\(steamapps\\common|Epic Games|GOG Galaxy\\Games|GOG Games|Riot Games|XboxGames|EA Games|Battle\.net)\\",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    static readonly Dictionary<string, ApplicationCategory> KnownStems = new(StringComparer.OrdinalIgnoreCase)
    {
        ["code"] = ApplicationCategory.Development,
        ["code - insiders"] = ApplicationCategory.Development,
        ["wt"] = ApplicationCategory.Development,
    };

    // Keywords are written in normalised form (lower case, punctuation -> space). A leading "=" or a length of
    // four or less means "whole word only", so "obs" never matches "jobs" and "photos" never matches "photoshop".
    // Rules run top to bottom, so the more specific groups come first.
    static readonly (ApplicationCategory Category, string[] Keywords)[] Rules =
    {
        (ApplicationCategory.Browsers, new[]
        {
            "chrome", "msedge", "microsoft edge", "=edge", "firefox", "brave", "opera", "vivaldi", "librewolf",
            "waterfox", "tor browser", "chromium", "zen browser", "arc browser", "=browser"
        }),
        (ApplicationCategory.Development, new[]
        {
            "visual studio", "devenv", "vscode", "=cursor", "windsurf", "=rider", "intellij", "=idea", "pycharm",
            "webstorm", "clion", "goland", "datagrip", "phpstorm", "rubymine", "android studio", "sublime",
            "notepadplusplus", "=atom", "=zed", "github desktop", "gitkraken", "sourcetree", "=git", "git bash",
            "git gui", "windows terminal", "=terminal", "=wt", "powershell", "pwsh", "command prompt", "=cmd",
            "docker", "postman", "insomnia", "dbeaver", "heidisql", "ssms", "sql server management", "=unity",
            "unity hub", "unreal", "godot", "wireshark", "putty", "winscp", "filezilla", "mobaxterm", "vmware",
            "virtualbox", "arduino", "jupyter", "anaconda", "=idle", "=python"
        }),
        (ApplicationCategory.Creative, new[]
        {
            "photoshop", "illustrator", "premiere", "after effects", "afterfx", "lightroom", "indesign", "=figma",
            "blender", "davinci", "=resolve", "=gimp", "krita", "inkscape", "affinity", "capcut", "=canva",
            "clip studio", "paintdotnet", "paint net", "paint 3d", "3d builder", "sketchup", "=maya", "zbrush",
            "substance", "fl studio", "ableton", "=reaper", "cubase", "audition", "handbrake", "shotcut",
            "kdenlive", "openshot", "darktable", "rawtherapee", "aseprite"
        }),
        (ApplicationCategory.Communication, new[]
        {
            "discord", "slack", "teams", "zoom", "skype", "telegram", "whatsapp", "=signal", "outlook",
            "thunderbird", "=mail", "gmail", "webex", "=element", "messenger", "viber", "google meet",
            "mattermost", "guilded", "=olk", "=chat", "revolt", "beeper"
        }),
        (ApplicationCategory.Games, new[]
        {
            "steam", "epic games", "epicgameslauncher", "gog galaxy", "battle net", "ea app", "ea desktop",
            "eadesktop", "ubisoft", "=upc", "riot client", "valorant", "league of legends", "minecraft", "xbox",
            "playnite", "heroic", "=itch", "=game", "=games", "roblox", "fortnite", "overwatch"
        }),
        (ApplicationCategory.Media, new[]
        {
            "spotify", "=vlc", "media player", "wmplayer", "itunes", "apple music", "foobar", "musicbee", "plex",
            "potplayer", "mpc hc", "=mpc", "netflix", "youtube", "prime video", "disney", "twitch", "=photos",
            "movies tv", "=groove", "=obs", "obs64", "obs studio", "audacity", "sonobus", "streamlabs", "kodi",
            "winamp", "tidal", "deezer", "amazon music", "soundcloud", "=camera", "voice recorder",
            "sound recorder", "clipchamp", "=music", "=video", "=videos", "=podcasts", "jellyfin", "captura"
        }),
        (ApplicationCategory.Productivity, new[]
        {
            "microsoft word", "=word", "winword", "excel", "powerpoint", "powerpnt", "onenote", "=access",
            "=publisher", "visio", "notion", "obsidian", "evernote", "todoist", "ticktick", "microsoft to do",
            "sticky notes", "=calendar", "acrobat", "acrord32", "adobe reader", "sumatra", "foxit",
            "libreoffice", "soffice", "openoffice", "trello", "=anki", "zotero", "calibre", "kindle", "logseq",
            "microsoft 365", "=office", "=planner", "=whiteboard", "=loop", "copilot", "chatgpt", "=claude",
            "perplexity"
        }),
        (ApplicationCategory.Utilities, new[]
        {
            "file explorer", "=explorer", "notepad", "wordpad", "calculator", "=calc", "=paint", "snipping tool",
            "sharex", "greenshot", "lightshot", "powertoys", "autohotkey", "7 zip", "7zfm", "winrar", "peazip",
            "bandizip", "=everything", "voicemeeter", "razer", "synapse", "logitech", "g hub", "=logi",
            "display manager", "nvidia", "afterburner", "hwinfo", "cpu z", "gpu z", "qbittorrent", "bitwarden",
            "1password", "keepass", "nordvpn", "protonvpn", "teamviewer", "anydesk", "remote desktop", "=mstsc",
            "=ditto", "clipboard", "wacom", "steelseries", "corsair", "=icue", "rainmeter", "=flux", "ccleaner",
            "treesize", "wiztree"
        }),
    };

    public static ApplicationCategory Categorize(DiscoveredApplication app)
    {
        string? path = app.ExecutablePath;
        if (path != null && GamePath.IsMatch(path)) return ApplicationCategory.Games;

        string stem = app.ProfileKey.Contains('!')
            ? (path == null ? "" : Path.GetFileNameWithoutExtension(path))
            : app.ProfileKey;
        if (stem.Length > 0 && KnownStems.TryGetValue(stem, out var known)) return known;

        string padded = Normalize($"{app.DisplayName} {app.ProfileKey} {stem} {app.Aumid}");
        foreach (var (category, keywords) in Rules)
            foreach (string keyword in keywords)
                if (Hit(padded, keyword)) return category;
        return ApplicationCategory.Other;
    }

    static string Normalize(string text)
    {
        text = text.ToLowerInvariant().Replace("++", "plusplus").Replace("#", "sharp");
        return " " + Regex.Replace(text, "[^a-z0-9]+", " ").Trim() + " ";
    }

    static bool Hit(string padded, string keyword)
    {
        bool whole = keyword[0] == '=';
        string k = whole ? keyword.Substring(1) : keyword;
        if (whole || (k.Length <= 4 && !k.Contains(' ')))
            return padded.Contains(" " + k + " ", StringComparison.Ordinal);
        return padded.Contains(k, StringComparison.Ordinal);
    }

    public static string CategoryTitle(ApplicationCategory category) => category switch
    {
        ApplicationCategory.Other => "Other apps",
        _ => category.ToString()
    };

    // ── what the user actually uses ──────────────────────────────────────────────────────────

    const string UserAssistRoot = @"Software\Microsoft\Windows\CurrentVersion\Explorer\UserAssist\";
    static readonly string[] UserAssistGuids =
    {
        "{CEBFF5CD-ACE2-4F4F-9178-9926F41749EA}",   // programs launched by path / app id
        "{F4E57C4B-2036-45F0-A9AB-443BCFE33D9F}"    // shortcuts launched (Start menu, taskbar)
    };

    /// <summary>
    /// Windows already keeps a launch count and last-run time for everything started from Start, the taskbar or
    /// Explorer (the "UserAssist" list). Reading it tells us what the user really runs, without any tracking of our own.
    /// Keys are lower-case exe names, shortcut names and packaged-app ids. Best effort: returns what it can read.
    /// </summary>
    public static Dictionary<string, UsageInfo> ReadUsage()
    {
        var usage = new Dictionary<string, UsageInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (string guid in UserAssistGuids)
        {
            try
            {
                using RegistryKey? key = Registry.CurrentUser.OpenSubKey(UserAssistRoot + guid + @"\Count");
                if (key == null) continue;
                foreach (string encoded in key.GetValueNames())
                {
                    if (key.GetValue(encoded) is not byte[] data || data.Length < 68) continue;
                    int launches = BitConverter.ToInt32(data, 4);
                    long fileTime = BitConverter.ToInt64(data, 60);
                    if (launches <= 0 || fileTime <= 0) continue;

                    DateTime lastUsed;
                    try { lastUsed = DateTime.FromFileTimeUtc(fileTime).ToLocalTime(); }
                    catch (ArgumentOutOfRangeException) { continue; }

                    foreach (string usageKey in UsageKeys(Rot13(encoded)))
                    {
                        usage.TryGetValue(usageKey, out var existing);
                        usage[usageKey] = new UsageInfo(existing.Launches + launches,
                            lastUsed > existing.LastUsed ? lastUsed : existing.LastUsed);
                    }
                }
            }
            catch (Exception ex) when (ex is SecurityException or IOException or UnauthorizedAccessException or ArgumentException) { }
        }
        return usage;
    }

    static IEnumerable<string> UsageKeys(string decoded)
    {
        string leaf = decoded.Substring(decoded.LastIndexOf('\\') + 1);
        if (leaf.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || leaf.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
            yield return Path.GetFileNameWithoutExtension(leaf);
        else if (decoded.IndexOf('\\') < 0)
            yield return decoded;                       // packaged-app id such as Package_abc!App
    }

    static string Rot13(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (char c in text)
            sb.Append(c is >= 'a' and <= 'z' ? (char)('a' + (c - 'a' + 13) % 26)
                    : c is >= 'A' and <= 'Z' ? (char)('A' + (c - 'A' + 13) % 26)
                    : c);
        return sb.ToString();
    }

    public static void ApplyUsage(DiscoveredApplication app, Dictionary<string, UsageInfo> usage)
    {
        if (usage.Count == 0) return;
        var tried = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int launches = 0;
        DateTime last = DateTime.MinValue;

        void Try(string? key)
        {
            if (string.IsNullOrWhiteSpace(key) || !tried.Add(key) || !usage.TryGetValue(key, out var info)) return;
            launches += info.Launches;
            if (info.LastUsed > last) last = info.LastUsed;
        }

        Try(app.ProfileKey);
        Try(app.Aumid);
        Try(app.DisplayName);
        if (!string.IsNullOrWhiteSpace(app.ExecutablePath))
            Try(Path.GetFileNameWithoutExtension(app.ExecutablePath));

        if (launches > 0)
        {
            app.LaunchCount = launches;
            app.LastUsed = last;
        }
    }

    /// <summary>"Used today", "Used 3d ago", "Used 5w ago".</summary>
    public static string UsedAgo(DateTime when)
    {
        int days = Math.Max(0, (DateTime.Today - when.Date).Days);
        return days == 0 ? "Used today"
             : days == 1 ? "Used yesterday"
             : days < 14 ? $"Used {days}d ago"
             : days < 90 ? $"Used {days / 7}w ago"
             : $"Used {days / 30}mo ago";
    }
}
