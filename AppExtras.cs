namespace Tidy;

/// <summary>
/// Extra data for app search: equivalent app names, plus Windows settings pages and admin tools that are not in the
/// Start menu ("For developers", "Device Manager", "Environment variables"…). Each of them only opens a page or a
/// window; none of them changes a setting by itself.
/// Only the English words are listed here. The Turkish words (Turkish Windows app names and Turkish search input) are
/// matching data in Strings.tr.txt under "match." keys, merged in at first use whatever the UI language is.
/// </summary>
static class AppExtras
{
    /// <summary>
    /// Equivalent names (in folded spelling). If an app's name equals any name in a group, it can also be found by the
    /// other names in that group: on Turkish Windows "calculator" finds the Turkish-named Calculator, and the reverse for an
    /// English-named program. Only the English names are listed here; each group's Turkish names are matching data in
    /// Strings.tr.txt (match.apps.synonyms.&lt;id&gt;), merged in at first use whatever the UI language is.
    /// </summary>
    static readonly (string id, string[] names)[] SynonymGroups =
    {
        ("calculator", new[] { "calculator", "calc" }),
        ("notepad", new[] { "notepad" }),
        ("settings", new[] { "settings" }),
        ("photos", new[] { "photos", "image viewer" }),
        ("snippingtool", new[] { "snipping tool", "screenshot" }),
        ("snipsketch", new[] { "snip sketch", "snip & sketch", "screenshot" }),
        ("taskmgr", new[] { "task manager", "taskmgr" }),
        ("controlpanel", new[] { "control panel" }),
        ("cmd", new[] { "command prompt", "cmd", "terminal" }),
        ("powershell", new[] { "windows powershell", "powershell", "terminal" }),
        ("regedit", new[] { "registry editor", "regedit" }),
        ("explorer", new[] { "file explorer", "explorer" }),
        ("calendar", new[] { "calendar" }),
        ("mail", new[] { "mail" }),
        ("maps", new[] { "maps" }),
        ("clock", new[] { "alarms & clock", "alarms clock", "alarm", "timer", "stopwatch" }),
        ("camera", new[] { "camera" }),
        ("movies", new[] { "movies & tv", "movies tv" }),
        ("weather", new[] { "weather" }),
        ("store", new[] { "microsoft store", "store" }),
        ("people", new[] { "people" }),
        ("voicerecorder", new[] { "voice recorder" }),
        ("stickynotes", new[] { "sticky notes" }),
        ("osk", new[] { "on screen keyboard", "osk" }),
        ("charmap", new[] { "character map", "charmap" }),
        ("remotedesktop", new[] { "remote desktop connection", "mstsc", "rdp" }),
        ("msinfo", new[] { "system information", "msinfo" }),
        ("eventvwr", new[] { "event viewer" }),
        ("services", new[] { "services" }),
        ("taskschd", new[] { "task scheduler" }),
        ("cleanmgr", new[] { "disk cleanup", "cleanmgr" }),
        ("compmgmt", new[] { "computer management" }),
        ("resmon", new[] { "resource monitor", "resmon" }),
        ("perfmon", new[] { "performance monitor", "perfmon" }),
        ("security", new[] { "windows security", "defender", "antivirus" }),
        ("magnifier", new[] { "magnifier" }),
        ("narrator", new[] { "narrator" }),
        ("feedbackhub", new[] { "feedback hub" }),
        ("tips", new[] { "tips" }),
        ("quickassist", new[] { "quick assist" }),
        ("mediaplayer", new[] { "windows media player", "media player" }),
        ("msconfig", new[] { "system configuration", "msconfig" }),
        ("paint", new[] { "paint", "mspaint" }),
        ("wordpad", new[] { "wordpad" }),
        ("gamebar", new[] { "xbox game bar", "game bar" }),
        ("edge", new[] { "microsoft edge", "edge" }),
        ("chrome", new[] { "google chrome", "chrome" }),
        ("firefox", new[] { "firefox", "mozilla firefox" }),
        ("word", new[] { "word" }),
        ("excel", new[] { "excel", "spreadsheet" }),
        ("powerpoint", new[] { "powerpoint", "presentation" }),
        ("outlook", new[] { "outlook" }),
        ("steam", new[] { "steam" }),
    };
    static string[][] _synonyms;
    public static string[][] Synonyms => _synonyms ??= SynonymGroups
        .Select(g => g.names.Concat(Loc.Turkish("match.apps.synonyms." + g.id)).ToArray()).ToArray();

    /// <summary>Apps whose name differs from their process name (to find their open window): folded name → process name.
    /// The names are Turkish Windows app names: matching data in Strings.tr.txt (match.apps.procs.&lt;process&gt;).</summary>
    static readonly string[] ProcNames = { "taskmgr", "regedit", "charmap", "osk" };
    static Dictionary<string, string> _procs;
    public static Dictionary<string, string> Procs => _procs ??= BuildProcs();
    static Dictionary<string, string> BuildProcs()
    {
        var d = new Dictionary<string, string>();
        foreach (var p in ProcNames)
            foreach (var n in Loc.Turkish("match.apps.procs." + p)) d.TryAdd(Fold.Str(n), p);
        return d;
    }

    /// <summary>
    /// Search keywords of a settings page or tool: the English ones from the table plus the Turkish ones users type
    /// (matching data in Strings.tr.txt, "match." + name key, phrases separated by '|').
    /// </summary>
    public static string Keys(string nameKey, string english)
    {
        var tr = Loc.Turkish("match." + nameKey);
        return tr.Length == 0 ? english : english + " " + string.Join(" ", tr);
    }

    public const string SettingsIcon = @"shell:AppsFolder\windows.immersivecontrolpanel_cw5n1h2txyewy!microsoft.windows.immersivecontrolpanel";

    /// <summary>Windows 10 Settings pages: (language key of the display name, ms-settings URI, extra English search keywords).
    /// The Turkish keywords are in Strings.tr.txt ("match." + name key), see <see cref="Keys"/>.</summary>
    public static readonly (string nameKey, string uri, string keys)[] SettingsPages =
    {
        ("extras.page.developers", "ms-settings:developers", "developer mode developer settings for developers"),
        ("extras.page.display", "ms-settings:display", "display resolution scale monitor"),
        ("extras.page.nightlight", "ms-settings:nightlight", "night light"),
        ("extras.page.sound", "ms-settings:sound", "sound audio speaker output input"),
        ("extras.page.notifications", "ms-settings:notifications", "notifications"),
        ("extras.page.focusassist", "ms-settings:quiethours", "focus assist do not disturb"),
        ("extras.page.power", "ms-settings:powersleep", "power sleep"),
        ("extras.page.storage", "ms-settings:storagesense", "storage storage sense"),
        ("extras.page.clipboard", "ms-settings:clipboard", "clipboard"),
        ("extras.page.multitasking", "ms-settings:multitasking", "multitasking snap alt tab virtual desktop"),
        ("extras.page.remotedesktop", "ms-settings:remotedesktop", "remote desktop settings"),
        ("extras.page.about", "ms-settings:about", "about pc name system info version specs"),
        ("extras.page.bluetooth", "ms-settings:bluetooth", "bluetooth devices headphones"),
        ("extras.page.printers", "ms-settings:printers", "printers scanners"),
        ("extras.page.mouse", "ms-settings:mousetouchpad", "mouse touchpad"),
        ("extras.page.typing", "ms-settings:typing", "typing keyboard"),
        ("extras.page.autoplay", "ms-settings:autoplay", "autoplay"),
        ("extras.page.networkstatus", "ms-settings:network-status", "network status"),
        ("extras.page.wifi", "ms-settings:network-wifi", "wifi wi fi wireless"),
        ("extras.page.ethernet", "ms-settings:network-ethernet", "ethernet"),
        ("extras.page.vpn", "ms-settings:network-vpn", "vpn"),
        ("extras.page.hotspot", "ms-settings:network-mobilehotspot", "mobile hotspot"),
        ("extras.page.proxy", "ms-settings:network-proxy", "proxy"),
        ("extras.page.background", "ms-settings:personalization-background", "background wallpaper personalization"),
        ("extras.page.colors", "ms-settings:colors", "colors dark mode light mode accent"),
        ("extras.page.lockscreen", "ms-settings:lockscreen", "lock screen"),
        ("extras.page.themes", "ms-settings:themes", "themes desktop icons"),
        ("extras.page.fonts", "ms-settings:fonts", "fonts font"),
        ("extras.page.start", "ms-settings:personalization-start", "start menu settings"),
        ("extras.page.taskbar", "ms-settings:taskbar", "taskbar"),
        ("extras.page.appsfeatures", "ms-settings:appsfeatures", "apps features uninstall programs installed apps"),
        ("extras.page.defaultapps", "ms-settings:defaultapps", "default apps default browser"),
        ("extras.page.startupapps", "ms-settings:startupapps", "startup apps"),
        ("extras.page.optionalfeatures", "ms-settings:optionalfeatures", "optional features"),
        ("extras.page.signin", "ms-settings:signinoptions", "sign in options pin password windows hello"),
        ("extras.page.yourinfo", "ms-settings:yourinfo", "account your info"),
        ("extras.page.datetime", "ms-settings:dateandtime", "date time time zone"),
        ("extras.page.region", "ms-settings:regionformatting", "region format"),
        ("extras.page.language", "ms-settings:regionlanguage", "language input"),
        ("extras.page.gamemode", "ms-settings:gaming-gamemode", "game mode"),
        ("extras.page.gamebar", "ms-settings:gaming-gamebar", "game bar settings"),
        ("extras.page.captures", "ms-settings:gaming-gamedvr", "captures game dvr"),
        ("extras.page.graphics", "ms-settings:display-advancedgraphics", "graphics settings gpu"),
        ("extras.page.windowsupdate", "ms-settings:windowsupdate", "update"),
        ("extras.page.recovery", "ms-settings:recovery", "recovery reset"),
        ("extras.page.activation", "ms-settings:activation", "activation product key"),
        ("extras.page.backup", "ms-settings:backup", "backup"),
        ("extras.page.troubleshoot", "ms-settings:troubleshoot", "troubleshoot"),
        ("extras.page.privacy", "ms-settings:privacy", "privacy permissions"),
        ("extras.page.camera", "ms-settings:privacy-webcam", "camera permission privacy"),
        ("extras.page.microphone", "ms-settings:privacy-microphone", "microphone permission privacy"),
        ("extras.page.location", "ms-settings:privacy-location", "location permission privacy"),
        ("extras.page.textsize", "ms-settings:easeofaccess-display", "text size ease of access accessibility"),
        ("extras.page.projecting", "ms-settings:project", "projecting"),
        ("extras.page.virus", "windowsdefender://threat", "virus threat protection antivirus defender"),
        ("extras.page.firewall", "windowsdefender://network", "firewall network protection"),
    };

    /// <summary>
    /// Windows admin tools: (language key of the display name, file — looked up in System32 or the Windows folder, argument, extra keywords).
    /// If the file doesn't exist on this PC (e.g. gpedit.msc on Home editions), the tool is left out of the list.
    /// The keywords are English; the Turkish ones are in Strings.tr.txt ("match." + name key), see <see cref="Keys"/>.
    /// </summary>
    public static readonly (string nameKey, string file, string args, string keys)[] Tools =
    {
        ("extras.tool.controlpanel", "control.exe", null, "control panel"),
        ("extras.tool.devmgmt", "devmgmt.msc", null, "device manager driver"),
        ("extras.tool.diskmgmt", "diskmgmt.msc", null, "disk management partition"),
        ("extras.tool.services", "services.msc", null, "services"),
        ("extras.tool.regedit", "regedit.exe", null, "registry editor regedit"),
        ("extras.tool.taskmgr", "taskmgr.exe", null, "task manager processes"),
        ("extras.tool.eventvwr", "eventvwr.msc", null, "event viewer log"),
        ("extras.tool.taskschd", "taskschd.msc", null, "task scheduler"),
        ("extras.tool.compmgmt", "compmgmt.msc", null, "computer management"),
        ("extras.tool.resmon", "resmon.exe", null, "resource monitor"),
        ("extras.tool.perfmon", "perfmon.exe", null, "performance monitor"),
        ("extras.tool.msinfo", "msinfo32.exe", null, "system information msinfo hardware"),
        ("extras.tool.msconfig", "msconfig.exe", null, "system configuration msconfig"),
        ("extras.tool.envvars", "rundll32.exe", "sysdm.cpl,EditEnvironmentVariables", "environment variables path"),
        ("extras.tool.advsystem", "SystemPropertiesAdvanced.exe", null, "advanced system settings system properties virtual memory pagefile"),
        ("extras.tool.sysprotection", "SystemPropertiesProtection.exe", null, "system protection restore point"),
        ("extras.tool.sysrestore", "rstrui.exe", null, "system restore"),
        ("extras.tool.netconn", "ncpa.cpl", null, "network connections adapter"),
        ("extras.tool.programs", "appwiz.cpl", null, "programs and features"),
        ("extras.tool.power", "powercfg.cpl", null, "power options"),
        ("extras.tool.sounddevices", "mmsys.cpl", null, "sound control panel playback recording"),
        ("extras.tool.mouseprops", "main.cpl", null, "mouse properties cursor"),
        ("extras.tool.firewall", "firewall.cpl", null, "firewall"),
        ("extras.tool.netplwiz", "netplwiz.exe", null, "user accounts netplwiz"),
        ("extras.tool.cleanmgr", "cleanmgr.exe", null, "disk cleanup cleanmgr"),
        ("extras.tool.defrag", "dfrgui.exe", null, "defrag defragment optimize drives trim"),
        ("extras.tool.winfeatures", "optionalfeatures.exe", null, "windows features hyper v wsl"),
        ("extras.tool.credentials", "control.exe", "/name Microsoft.CredentialManager", "credential manager saved passwords"),
        ("extras.tool.gpedit", "gpedit.msc", null, "group policy gpedit"),
        ("extras.tool.secpol", "secpol.msc", null, "local security policy secpol"),
        ("extras.tool.mstsc", "mstsc.exe", null, "remote desktop connection rdp"),
        ("extras.tool.dxdiag", "dxdiag.exe", null, "dxdiag directx"),
        ("extras.tool.charmap", "charmap.exe", null, "character map"),
        ("extras.tool.osk", "osk.exe", null, "on screen keyboard"),
    };
}
