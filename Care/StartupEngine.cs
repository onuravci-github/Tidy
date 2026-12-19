using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Windows;
using Microsoft.Win32;

namespace Tidy.Care;

// =====================================================================
// Startup manager: everything that runs automatically when the computer starts.
//
// Sources
//   • Registry Run (HKCU, HKLM, HKLM 32-bit) — can be enabled/disabled
//   • RunOnce (HKCU, HKLM) — shown only (Windows runs it once and deletes it)
//   • Startup folders (user + common) — .lnk targets are resolved
//   • Task Scheduler: tasks triggered at logon (9) / at boot (8)
//   • Auto-start, non-Microsoft Win32 services
//
// Enabling/disabling works exactly like Task Manager: the Run value is never
// deleted; only the binary value under Explorer\StartupApproved is written
// (disabled: 03 00 00 00 + FILETIME, enabled: 02 + 11 zeros). Before every change
// a backup is taken with RegBackup and an undoable entry is recorded in ChangeLog.
// All registry/folder locations are supplied from outside via StartupEnv, so
// SelfTest runs under HKCU\Software\TidyTest\Startup and in a test folder
// without ever touching the real system.
// =====================================================================

public enum StartupGroup { App, Task, Service }
public enum StartupKind { RegistryRun, RunOnce, StartupFolder, ScheduledTask, Service }

/// <summary>A registry location: hive (HKCU/HKLM), subkey and view (32/64-bit).</summary>
public sealed record RegLoc(string Hive, string Key, RegistryView View)
{
    public RegistryKey OpenBase() => RegistryKey.OpenBaseKey(Hive == "HKCU" ? RegistryHive.CurrentUser : RegistryHive.LocalMachine, View);

    /// <summary>Opens the key (null if it doesn't exist). Throws UnauthorizedAccessException/SecurityException if write access is denied.</summary>
    public RegistryKey Open(bool write = false)
    {
        using var b = OpenBase();
        return b.OpenSubKey(Key, write);
    }

    public RegLoc Sub(string name) => this with { Key = Key + "\\" + name };
}

/// <summary>
/// The environment the engine runs in. <see cref="Real"/> for the real system; in tests every location
/// is redirected under HKCU\Software\TidyTest\Startup and into a test folder.
/// </summary>
public sealed class StartupEnv
{
    public RegLoc UserRun, UserRunOnce, MachineRun, MachineRun32, MachineRunOnce;
    public RegLoc UserApprovedRun, UserApprovedFolder, MachineApprovedRun, MachineApprovedRun32, MachineApprovedFolder;
    public RegLoc Services;
    public string UserStartupFolder, CommonStartupFolder;
    /// <summary>Do the HKLM locations (and the common startup folder) require admin rights?</summary>
    public bool MachineNeedsAdmin = true;
    public bool IncludeRun32 = Environment.Is64BitOperatingSystem;
    public bool IncludeTasks = true, IncludeServices = true;
    /// <summary>File publisher (tests can supply fake values).</summary>
    public Func<string, string> PublisherOf = FileMeta.Publisher;
    public Func<string, string> DescriptionOf = FileMeta.Description;
    /// <summary>Removes a broken shortcut: on the real system it is moved to the Recycle Bin. True on success.</summary>
    public Func<Window, string, bool> Recycler = (owner, path) => SafeDelete.Recycle(owner, new[] { path }).Count == 1;

    public const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string RunOnceKey = @"Software\Microsoft\Windows\CurrentVersion\RunOnce";
    public const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved";
    public const string ServicesKey = @"SYSTEM\CurrentControlSet\Services";

    public static StartupEnv Real()
    {
        var d = RegistryView.Default; var r64 = RegistryView.Registry64;
        return new StartupEnv
        {
            UserRun = new("HKCU", RunKey, d),
            UserRunOnce = new("HKCU", RunOnceKey, d),
            MachineRun = new("HKLM", RunKey, r64),
            MachineRun32 = new("HKLM", RunKey, RegistryView.Registry32),  // = SOFTWARE\WOW6432Node\...\Run
            MachineRunOnce = new("HKLM", RunOnceKey, r64),
            UserApprovedRun = new("HKCU", ApprovedKey + @"\Run", d),
            UserApprovedFolder = new("HKCU", ApprovedKey + @"\StartupFolder", d),
            MachineApprovedRun = new("HKLM", ApprovedKey + @"\Run", r64),
            MachineApprovedRun32 = new("HKLM", ApprovedKey + @"\Run32", r64),
            MachineApprovedFolder = new("HKLM", ApprovedKey + @"\StartupFolder", r64),
            Services = new("HKLM", ServicesKey, r64),
            UserStartupFolder = Environment.GetFolderPath(Environment.SpecialFolder.Startup),
            CommonStartupFolder = Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup),
        };
    }

    /// <summary>Test environment: everything under HKCU\<paramref name="testKey"/> and inside <paramref name="sandbox"/>.</summary>
    public static StartupEnv Test(string testKey, string sandbox)
    {
        var d = RegistryView.Default;
        string U = testKey + @"\HKCU\", M = testKey + @"\HKLM\";
        return new StartupEnv
        {
            UserRun = new("HKCU", U + RunKey, d),
            UserRunOnce = new("HKCU", U + RunOnceKey, d),
            MachineRun = new("HKCU", M + RunKey, d),
            MachineRun32 = new("HKCU", M + @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Run", d),
            MachineRunOnce = new("HKCU", M + RunOnceKey, d),
            UserApprovedRun = new("HKCU", U + ApprovedKey + @"\Run", d),
            UserApprovedFolder = new("HKCU", U + ApprovedKey + @"\StartupFolder", d),
            MachineApprovedRun = new("HKCU", M + ApprovedKey + @"\Run", d),
            MachineApprovedRun32 = new("HKCU", M + ApprovedKey + @"\Run32", d),
            MachineApprovedFolder = new("HKCU", M + ApprovedKey + @"\StartupFolder", d),
            Services = new("HKCU", M + ServicesKey, d),
            // sandbox folder names used by the self-test (the test creates folders with the same names)
            UserStartupFolder = Path.Combine(sandbox, "UserStartup"),
            CommonStartupFolder = Path.Combine(sandbox, "CommonStartup"),
            MachineNeedsAdmin = false,
            IncludeRun32 = true,
            IncludeTasks = false,
        };
    }
}

/// <summary>A startup item shown in the list.</summary>
public sealed class StartupItem
{
    public StartupGroup Group;
    public StartupKind Kind;
    public string Name = "";            // display name
    public string RawName = "";         // registry value / file / task / service name
    public string Publisher = "";
    public string Description = "";
    public string Command = "";         // full command line (environment variables expanded)
    public string RawCommand = "";      // raw form as stored (for re-validation)
    public string Target;               // the file that is run (icon, publisher, "Open location")
    public string SourceLabel = "";     // "Registry: HKCU Run", "Startup folder"…
    public string StateNote = "";       // "Disabled: 12.03.2026", "At logon"…
    public bool Enabled = true;
    public DateTime? DisabledAt;
    /// <summary>The target file definitely doesn't exist (root drive is ready, path is fully qualified).</summary>
    public bool Missing;
    /// <summary>The Run value's command is empty: it runs nothing at startup (counted as broken).</summary>
    public bool EmptyCommand;
    public bool Locked;                 // security software / Windows task: hands off
    public string LockReason = "";
    public bool ReadOnly;               // RunOnce: informational only
    public string ReadOnlyReason = "";
    public bool NeedsAdmin;
    public bool IsWindowsTask;
    /// <summary>The file whose icon is shown and the "Open location" path — found during the scan (in the background) so that
    /// the UI thread doesn't query the disk/network every time the list is drawn.</summary>
    public string IconPath, Location;

    // registry
    public RegLoc RunLoc, ApprovedLoc;
    public string ApprovedName;
    // startup folder
    public string LnkPath, Folder;
    // task
    public string TaskPath;
    // service
    public RegLoc ServiceLoc;
    public int StartValue;
    public bool Delayed;

    public bool CanToggle => !Locked && !ReadOnly;
    /// <summary>"Remove entry" is only for Run values and startup folder shortcuts whose target is missing.</summary>
    public bool CanRemove => Missing && !Locked && !ReadOnly && (Kind == StartupKind.RegistryRun || Kind == StartupKind.StartupFolder);

    public override string ToString() => $"{Name} [{SourceLabel}]";
}

/// <summary>The inspected form of the file chosen for "Add program" (nothing has been written yet).</summary>
public sealed class StartupAddPlan
{
    public string Source = "";      // chosen file (.exe / .lnk / .bat / .cmd)
    public string Target = "";      // file to run (the resolved target if it is a shortcut)
    public string Args = "";        // parameters taken from the shortcut
    public string Name = "";        // suggested name
    public bool IsLink;
    /// <summary>If set, it can't be added; this text is shown to the user.</summary>
    public string Error;
    /// <summary>If set, an orange warning (Downloads, temp folder, removable/network drive).</summary>
    public string Warning;
}

public sealed class StartupResult
{
    public bool Ok, NeedAdmin, Stale;
    public string Message = "";
    public ChangeEntry Entry;
    /// <summary>Add program: name and location of the Run value that was written (to highlight it in the list).</summary>
    public string AddedName;
    public RegLoc AddedLoc;
    public static StartupResult Done(string msg, ChangeEntry e = null) => new() { Ok = true, Message = msg, Entry = e };
    public static StartupResult Fail(string msg) => new() { Message = msg };
    public static StartupResult Admin(string msg = null) => new() { NeedAdmin = true, Message = msg ?? Loc.T("start.eng.admin.default") };
    public static StartupResult Changed() => new() { Stale = true, Message = Loc.T("start.eng.changed") };
}

public static partial class StartupEngine
{
    public const string Module = "Startup";
    public const string TaskUndoKind = "TaskEnabled";

    static StartupEngine()
    {
        // Undo from History: restores the scheduled task's previous enabled/disabled state
        ChangeLog.RegisterUndo(TaskUndoKind, UndoTask);
    }

    // =================================================================
    // StartupApproved binary value
    // =================================================================

    /// <summary>Task Manager format: disabled = 03 00 00 00 + FILETIME(UTC), enabled = 02 + 11 zeros.</summary>
    public static byte[] ApprovedBytes(bool enabled, DateTime utcNow)
    {
        var b = new byte[12];
        if (enabled) { b[0] = 0x02; return b; }
        b[0] = 0x03;
        BitConverter.GetBytes(utcNow.ToFileTimeUtc()).CopyTo(b, 4);
        return b;
    }

    /// <summary>Even first byte (02/06) = enabled, odd (03/07) = disabled; no value = enabled.</summary>
    public static (bool enabled, DateTime? disabledAt) ParseApproved(byte[] b)
    {
        if (b == null || b.Length == 0) return (true, null);
        bool en = (b[0] & 1) == 0;
        DateTime? when = null;
        if (!en && b.Length >= 12)
        {
            long ft = BitConverter.ToInt64(b, 4);
            if (ft > 0) try { when = DateTime.FromFileTimeUtc(ft).ToLocalTime(); } catch { }
        }
        return (en, when);
    }

    static byte[] ReadApproved(RegLoc loc, string name)
    {
        if (loc == null) return null;
        try { using var k = loc.Open(); return k?.GetValue(name) as byte[]; } catch { return null; }
    }

    // =================================================================
    // Classification (pure functions — tested with fake data)
    // =================================================================

    static readonly string[] SecurityWords =
    {
        "Defender", "Windows Security", "SecurityHealth", "Avast", "AVG", "Kaspersky", "ESET", "Bitdefender", "Norton",
        "McAfee", "Malwarebytes", "Sophos", "Trend Micro", "Avira", "Panda", "F-Secure", "Comodo", "Webroot",
    };

    /// <summary>Is it security / antivirus software? (judged by name, publisher or file path)</summary>
    public static bool IsSecurityProduct(params string[] texts)
    {
        foreach (var t in texts)
        {
            if (string.IsNullOrEmpty(t)) continue;
            foreach (var w in SecurityWords)
            {
                int i = t.IndexOf(w, StringComparison.OrdinalIgnoreCase);
                if (i < 0) continue;
                // short words (AVG, ESET) must not match inside another word: "Navigator", "Preset"
                if (w.Length <= 4)
                {
                    bool l = i == 0 || !char.IsLetter(t[i - 1]);
                    bool r = i + w.Length >= t.Length || !char.IsLetter(t[i + w.Length]);
                    if (!(l && r)) continue;
                }
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Is the service listed, and is it locked? Rules: only Win32 services (Type 0x10/0x20; never drivers),
    /// Start=2 (automatic) — or Start=3 if we switched it to manual ourselves —, its file is not in the Windows folder and
    /// its publisher is not Microsoft. Security software is shown but locked.
    /// </summary>
    public static (bool include, bool locked, string reason) ClassifyService(int type, int start, string exe, string name, string display, string publisher, string winDir, bool changedByUs)
    {
        if ((type & 0x30) == 0) return (false, false, "driver");
        if (start != 2 && !(start == 3 && changedByUs)) return (false, false, "not automatic");
        if (!string.IsNullOrEmpty(exe) && !string.IsNullOrEmpty(winDir) && exe.StartsWith(winDir.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
            return (false, false, "Windows component");
        if (FileMeta.IsMicrosoft(publisher ?? "") || (publisher ?? "").Contains("Microsoft", StringComparison.OrdinalIgnoreCase))
            return (false, false, "Microsoft");
        // if the publisher couldn't be read (no file access, no version info), recognize Microsoft by name and path: when in doubt, don't touch it
        if (string.IsNullOrWhiteSpace(publisher)
            && ((display ?? "").StartsWith("Microsoft", StringComparison.OrdinalIgnoreCase) || (name ?? "").StartsWith("Microsoft", StringComparison.OrdinalIgnoreCase)
                || (exe ?? "").Contains(@"\Microsoft", StringComparison.OrdinalIgnoreCase) || (exe ?? "").Contains(@"\Windows Defender", StringComparison.OrdinalIgnoreCase)))
            return (false, false, "Microsoft (publisher unreadable)");
        if (IsSecurityProduct(name, display, publisher, exe))
            return (true, true, Loc.T("start.eng.lock.security_svc"));
        return (true, false, "");
    }

    /// <summary>Is the task listed (triggered at boot / at logon), and is it one of Windows' own tasks?</summary>
    public static (bool include, bool isWindows) ClassifyTask(string path, IEnumerable<int> triggerTypes)
    {
        bool inc = triggerTypes.Any(t => t == 8 || t == 9);
        bool win = (path ?? "").StartsWith(@"\Microsoft\", StringComparison.OrdinalIgnoreCase);
        return (inc, win);
    }

    /// <summary>
    /// Does the target file exist? null = unknown (relative path, drive not ready, network path, access denied…).
    /// Returns "false" only when Windows explicitly says the file/folder does NOT exist: File.Exists also returns false
    /// for a file whose access is denied (e.g. a program in a folder we may not read), so it isn't used.
    /// </summary>
    public static bool? TargetExists(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            path = path.Trim();
            if (!Path.IsPathFullyQualified(path)) return null;
            var root = Path.GetPathRoot(path);
            if (string.IsNullOrEmpty(root) || root.StartsWith(@"\\")) return null;   // network and \\?\ paths: unknown
            var p = Probe(path);
            if (p != false) return p;
            // for 32-bit entries System32 is actually SysWOW64
            var sys = Environment.SystemDirectory;
            if (path.StartsWith(sys + "\\", StringComparison.OrdinalIgnoreCase))
            {
                var wow = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.SystemX86), path[(sys.Length + 1)..]);
                var w = Probe(wow);
                if (w != false) return w;
            }
            if (!new DriveInfo(root).IsReady) return null;
            return false;
        }
        catch { return null; }
    }

    /// <summary>
    /// Is the file the Run command runs definitely missing? For unquoted paths in folders with spaces and dots
    /// ("C:\Program Files\App 2.0\prog -x") CmdLine.ExtractExe doesn't try appending .exe; Windows does. So that we never
    /// wrongly say "not found" and offer a valid entry for removal, we also probe every space-delimited prefix (and its +.exe form).
    /// </summary>
    public static bool RunTargetMissing(string command, string target)
    {
        if (TargetExists(target) != false) return false;
        var cmd = Environment.ExpandEnvironmentVariables(command ?? "").Trim();
        if (cmd.Length == 0) return true;
        if (cmd.StartsWith('"'))
        {
            int e = cmd.IndexOf('"', 1);
            var q = e > 1 ? cmd[1..e] : cmd.Trim('"');
            return !(IsFile(q) || (!Path.HasExtension(q) && IsFile(q + ".exe")));
        }
        var parts = cmd.Split(' ');
        for (int i = parts.Length; i >= 1; i--)
        {
            var cand = string.Join(' ', parts, 0, i).TrimEnd();
            if (!Path.IsPathFullyQualified(cand)) continue;
            if (IsFile(cand) || IsFile(cand + ".exe")) return false;
        }
        return true;
    }

    /// <summary>Does it exist as a file — or can't we tell because access is denied (which also counts as "exists")?</summary>
    static bool IsFile(string p)
    {
        try
        {
            uint a = GetFileAttributesW(p);
            if (a != 0xFFFFFFFF) return (a & 0x10) == 0;
            return Marshal.GetLastWin32Error() == 5;   // ERROR_ACCESS_DENIED: it may exist; when in doubt, "exists"
        }
        catch { return false; }
    }

    /// <summary>Exists = true, definitely missing (file/path not found) = false, any other error (access denied, invalid name…) = null.</summary>
    internal static bool? Probe(string path)
    {
        if (GetFileAttributesW(path) != 0xFFFFFFFF) return true;
        int err = Marshal.GetLastWin32Error();
        return err is 2 or 3 ? false : null;   // ERROR_FILE_NOT_FOUND / ERROR_PATH_NOT_FOUND
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern uint GetFileAttributesW(string lpFileName);

    /// <summary>Finds the actual target in a command line; for rundll32 it returns the DLL being run.</summary>
    static string ResolveTarget(string command)
    {
        var exe = CmdLine.ExtractExe(command);
        if (exe == null) return null;
        if (Path.GetFileName(exe).Equals("rundll32.exe", StringComparison.OrdinalIgnoreCase))
        {
            var cmd = Environment.ExpandEnvironmentVariables(command.Trim());
            int at = cmd.IndexOf("rundll32", StringComparison.OrdinalIgnoreCase);
            if (at >= 0)
            {
                var rest = cmd[(at + 8)..];
                if (rest.StartsWith(".exe", StringComparison.OrdinalIgnoreCase)) rest = rest[4..];
                if (rest.StartsWith('"')) rest = rest[1..];          // closing quote of the rundll32 path
                rest = rest.TrimStart(' ', '\t');
                string dll;
                if (rest.StartsWith('"'))
                {
                    // quoted DLL path: may contain commas/spaces ("C:\Foo, Inc\a.dll",Entry)
                    int end = rest.IndexOf('"', 1);
                    dll = end > 1 ? rest[1..end] : rest.Trim('"');
                }
                else
                {
                    int comma = rest.IndexOf(',');
                    dll = comma > 0 ? rest[..comma] : rest.Split(' ')[0];
                }
                dll = dll.Trim().Trim('"');
                // rundll32 appends .dll to names without an extension
                if (dll.Length > 3 && !Path.HasExtension(dll)) dll += ".dll";
                if (dll.Length > 3 && Path.IsPathFullyQualified(dll)) return dll;
            }
        }
        return exe;
    }

    /// <summary>Resolves indirect strings such as "@%SystemRoot%\x.dll,-100".</summary>
    static string Indirect(string s)
    {
        if (string.IsNullOrEmpty(s)) return s;
        var t = s;
        if (t.StartsWith("$(") && t.EndsWith(")")) t = t[2..^1];
        if (!t.StartsWith("@")) return s;
        try
        {
            var sb = new StringBuilder(512);
            if (SHLoadIndirectString(t, sb, sb.Capacity, IntPtr.Zero) == 0) return sb.ToString();
        }
        catch { }
        return s;
    }

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    static extern int SHLoadIndirectString(string pszSource, StringBuilder pszOutBuf, int cchOutBuf, IntPtr ppvReserved);

    static string NiceName(StartupEnv env, string fallback, string target)
    {
        var d = env.DescriptionOf(target);
        return !string.IsNullOrWhiteSpace(d) && d.Length <= 60 ? d : fallback;
    }

    // =================================================================
    // Reading
    // =================================================================

    public static Task<List<StartupItem>> LoadAsync(StartupEnv env, CancellationToken ct = default)
        => Task.Run(() => Load(env, ct), ct);

    /// <summary>Reads all sources (read-only). If one source can't be read, the others are still returned.</summary>
    public static List<StartupItem> Load(StartupEnv env, CancellationToken ct = default)
    {
        var list = new List<StartupItem>();
        void Safe(Action a) { try { a(); } catch (OperationCanceledException) { throw; } catch { } }

        Safe(() => ReadRun(env, env.UserRun, env.UserApprovedRun, Loc.T("start.eng.src.hkcu_run"), false, false, list));
        Safe(() => ReadRun(env, env.MachineRun, env.MachineApprovedRun, Loc.T("start.eng.src.hklm_run"), env.MachineNeedsAdmin, false, list));
        if (env.IncludeRun32) Safe(() => ReadRun(env, env.MachineRun32, env.MachineApprovedRun32, Loc.T("start.eng.src.hklm_run32"), env.MachineNeedsAdmin, false, list));
        Safe(() => ReadRun(env, env.UserRunOnce, null, Loc.T("start.eng.src.hkcu_runonce"), false, true, list));
        Safe(() => ReadRun(env, env.MachineRunOnce, null, Loc.T("start.eng.src.hklm_runonce"), env.MachineNeedsAdmin, true, list));
        ct.ThrowIfCancellationRequested();
        Safe(() => ReadFolder(env, env.UserStartupFolder, env.UserApprovedFolder, Loc.T("start.eng.src.folder"), false, list));
        Safe(() => ReadFolder(env, env.CommonStartupFolder, env.MachineApprovedFolder, Loc.T("start.eng.src.folder_common"), env.MachineNeedsAdmin, list));
        ct.ThrowIfCancellationRequested();
        if (env.IncludeServices) Safe(() => ReadServices(env, list, ct));
        ct.ThrowIfCancellationRequested();
        if (env.IncludeTasks) Safe(() => ReadTasks(env, list, ct));
        ct.ThrowIfCancellationRequested();
        foreach (var it in list) Safe(() => FindPaths(it));
        return list;
    }

    /// <summary>Icon and "Open location" paths (existing files only).</summary>
    static void FindPaths(StartupItem it)
    {
        bool targetFile = it.Target != null && TargetExists(it.Target) == true && File.Exists(it.Target);
        bool lnkFile = it.LnkPath != null && File.Exists(it.LnkPath);
        it.IconPath = targetFile && !it.Missing ? it.Target : lnkFile && !it.Missing ? it.LnkPath : null;
        if (targetFile) it.Location = it.Target;
        else if (lnkFile) it.Location = it.LnkPath;
        else if (it.Target != null && Path.IsPathFullyQualified(it.Target))
        {
            var dir = Path.GetDirectoryName(it.Target);
            if (dir != null && TargetExists(dir) == true) it.Location = dir;
        }
    }

    static void ReadRun(StartupEnv env, RegLoc loc, RegLoc approved, string label, bool admin, bool readOnly, List<StartupItem> list)
    {
        if (loc == null) return;
        using var k = loc.Open();
        if (k == null) return;
        foreach (var name in k.GetValueNames())
        {
            string raw;
            try { raw = k.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames)?.ToString(); } catch { continue; }
            if (string.IsNullOrWhiteSpace(raw) && string.IsNullOrEmpty(name)) continue;
            raw ??= "";
            var cmd = Environment.ExpandEnvironmentVariables(raw);
            var target = ResolveTarget(cmd);
            var it = new StartupItem
            {
                Group = StartupGroup.App,
                Kind = readOnly ? StartupKind.RunOnce : StartupKind.RegistryRun,
                RawName = name,
                RawCommand = raw,
                Command = cmd,
                Target = target,
                SourceLabel = label,
                NeedsAdmin = admin,
                RunLoc = loc,
                ApprovedLoc = approved,
                ApprovedName = name,
                ReadOnly = readOnly,
                ReadOnlyReason = readOnly ? Loc.T("start.eng.runonce.reason") : "",
            };
            it.Name = NiceName(env, string.IsNullOrEmpty(name) ? Loc.T("start.eng.unnamed") : name, target);
            it.Publisher = env.PublisherOf(target) ?? "";
            it.Description = env.DescriptionOf(target) ?? "";
            it.EmptyCommand = !readOnly && string.IsNullOrWhiteSpace(raw);
            it.Missing = it.EmptyCommand || RunTargetMissing(cmd, target);
            if (!readOnly)
            {
                var (en, when) = ParseApproved(ReadApproved(approved, name));
                it.Enabled = en; it.DisabledAt = when;
            }
            Lock(it);
            list.Add(it);
        }
    }

    static void ReadFolder(StartupEnv env, string folder, RegLoc approved, string label, bool admin, List<StartupItem> list)
    {
        if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) return;
        foreach (var f in Directory.EnumerateFiles(folder))
        {
            var fn = Path.GetFileName(f);
            if (fn.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
            FileAttributes a;
            try { a = File.GetAttributes(f); } catch { continue; }
            if ((a & FileAttributes.ReparsePoint) != 0) continue;   // don't follow links
            bool isLnk = fn.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase);
            string target = f, args = "";
            if (isLnk)
            {
                var (t, ar, _) = ShellLink.Read(f);
                target = string.IsNullOrWhiteSpace(t) ? null : t;   // MSI "advertised" shortcut: target unknown
                args = ar ?? "";
            }
            var it = new StartupItem
            {
                Group = StartupGroup.App,
                Kind = StartupKind.StartupFolder,
                RawName = fn,
                Name = Path.GetFileNameWithoutExtension(fn),
                Target = target,
                Command = target == null ? f : (target.Contains(' ') ? "\"" + target + "\"" : target) + (args.Length > 0 ? " " + args : ""),
                SourceLabel = label,
                NeedsAdmin = admin,
                ApprovedLoc = approved,
                ApprovedName = fn,
                LnkPath = f,
                Folder = folder,
            };
            it.RawCommand = it.Command;
            it.Publisher = env.PublisherOf(target) ?? "";
            it.Description = env.DescriptionOf(target) ?? "";
            it.Missing = isLnk && target != null && TargetExists(target) == false;
            var (en, when) = ParseApproved(ReadApproved(approved, fn));
            it.Enabled = en; it.DisabledAt = when;
            Lock(it);
            list.Add(it);
        }
    }

    /// <summary>Locks security software; notes the date on disabled items.</summary>
    static void Lock(StartupItem it)
    {
        if (IsSecurityProduct(it.RawName, it.Name, it.Publisher, it.Target))
        {
            it.Locked = true;
            it.LockReason = Loc.T("start.eng.lock.security");
        }
        if (!it.Enabled && it.DisabledAt is DateTime d) it.StateNote = DisabledNote(d);
    }

    /// <summary>"Disabled: 12.03.2026" — the date pattern lives in the language file ({0:dd.MM.yyyy}).</summary>
    static string DisabledNote(DateTime d) => Loc.F("start.eng.state.disabled", d);

    /// <summary>Services we switched to "Manual" (and that weren't undone): they stay in the list so they can be re-enabled.</summary>
    static HashSet<string> ServicesChangedByUs()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var e in ChangeLog.All)
                if (e.Module == Module && !e.Undone && e.Data != null && e.Data.TryGetValue("svc", out var s)) set.Add(s);
        }
        catch { }
        return set;
    }

    static string ServiceExe(string img)
    {
        if (string.IsNullOrWhiteSpace(img)) return null;
        img = Environment.ExpandEnvironmentVariables(img.Trim());
        if (img.StartsWith(@"\??\")) img = img[4..];
        var win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (img.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase)) img = Path.Combine(win, img[12..]);
        else if (img.StartsWith(@"system32\", StringComparison.OrdinalIgnoreCase)) img = Path.Combine(win, img);
        return CmdLine.ExtractExe(img);
    }

    /// <summary>Short note in the source column (the switch already shows Automatic/Manual).</summary>
    static string ServiceNote(int start, bool delayed) => start == 2 ? (delayed ? Loc.T("start.eng.svc.delayed") : "") : Loc.T("start.eng.svc.on_demand");

    static void ReadServices(StartupEnv env, List<StartupItem> list, CancellationToken ct)
    {
        var changed = ServicesChangedByUs();
        var win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        using var root = env.Services.Open();
        if (root == null) return;
        foreach (var name in root.GetSubKeyNames())
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var k = root.OpenSubKey(name);
                if (k == null) continue;
                int type = k.GetValue("Type") is int ti ? ti : 0;
                int start = k.GetValue("Start") is int si ? si : -1;
                if ((type & 0x30) == 0 || (start != 2 && start != 3)) continue;   // quick pre-filter
                var img = k.GetValue("ImagePath") as string;
                var exe = ServiceExe(img);
                var display = Indirect(k.GetValue("DisplayName") as string);
                if (string.IsNullOrWhiteSpace(display)) display = name;
                var pub = env.PublisherOf(exe) ?? "";
                var (inc, locked, reason) = ClassifyService(type, start, exe, name, display, pub, win, changed.Contains(name));
                if (!inc) continue;
                bool delayed = k.GetValue("DelayedAutostart") is int dl && dl == 1;
                var it = new StartupItem
                {
                    Group = StartupGroup.Service,
                    Kind = StartupKind.Service,
                    RawName = name,
                    Name = display,
                    Publisher = pub,
                    Description = Indirect(k.GetValue("Description") as string) ?? "",
                    Command = Environment.ExpandEnvironmentVariables(img ?? ""),
                    RawCommand = img ?? "",
                    Target = exe,
                    SourceLabel = Loc.T("start.eng.src.service"),
                    ServiceLoc = env.Services.Sub(name),
                    StartValue = start,
                    Delayed = delayed,
                    Enabled = start == 2,
                    NeedsAdmin = env.MachineNeedsAdmin,
                    Locked = locked,
                    LockReason = reason,
                    Missing = TargetExists(exe) == false,
                };
                it.StateNote = ServiceNote(start, delayed);
                list.Add(it);
            }
            catch (OperationCanceledException) { throw; }
            catch { }
        }
    }

    static void ReadTasks(StartupEnv env, List<StartupItem> list, CancellationToken ct)
    {
        var t = Type.GetTypeFromProgID("Schedule.Service");
        if (t == null) return;
        dynamic svc = Activator.CreateInstance(t);
        if (svc == null) return;
        svc.Connect();
        // COM can return null for some folder/task/trigger objects (broken or inaccessible task):
        // none of them may bring down the whole list, and no item with an empty name/path may appear.
        var stack = new Stack<object>();
        object rootFolder = null;
        try { rootFolder = svc.GetFolder("\\"); } catch { }
        if (rootFolder != null) stack.Push(rootFolder);
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            dynamic folder = stack.Pop();
            try
            {
                dynamic subs = folder.GetFolders(0);
                if (subs != null) foreach (dynamic sub in subs) if (sub != null) stack.Push(sub);
            }
            catch { }
            dynamic tasks = null;
            try { tasks = folder.GetTasks(1); } catch { }   // 1 = include hidden tasks
            if (tasks == null) continue;
            try
            {
                foreach (dynamic task in tasks)
                {
                    if (task == null) continue;
                    try { var it = TaskItem(env, task); if (it != null) list.Add(it); }
                    catch { }
                }
            }
            catch { }
        }
    }

    static StartupItem TaskItem(StartupEnv env, dynamic task)
    {
        string path = (string)task.Path ?? "";
        dynamic def = task.Definition;
        if (def == null) return null;
        var types = new List<int>();
        dynamic triggers = def.Triggers;
        if (triggers != null)
            foreach (dynamic tr in triggers)
            {
                if (tr == null) continue;
                try { types.Add((int)tr.Type); } catch { }
            }
        var (inc, isWin) = ClassifyTask(path, types);
        if (!inc) return null;
        string exe = null, args = ""; bool com = false;
        dynamic actions = def.Actions;
        if (actions != null)
            foreach (dynamic a in actions)
            {
                if (a == null) continue;
                int at;
                try { at = (int)a.Type; } catch { continue; }
                if (at == 0) { exe = (string)a.Path; args = (string)a.Arguments ?? ""; break; }
                if (at == 5) com = true;
            }
        string target = null;
        if (!string.IsNullOrWhiteSpace(exe))
        {
            var e = Environment.ExpandEnvironmentVariables(exe.Trim().Trim('"'));
            target = Path.IsPathFullyQualified(e) ? e : CmdLine.ExtractExe(e);
            if (target != null && Path.GetFileName(target).Equals("rundll32.exe", StringComparison.OrdinalIgnoreCase))
                target = ResolveTarget("rundll32.exe " + Environment.ExpandEnvironmentVariables(args));
        }
        string author = "";
        try { author = Indirect((string)def.RegistrationInfo.Author) ?? ""; } catch { }
        string desc = "";
        try { desc = Indirect((string)def.RegistrationInfo.Description) ?? ""; } catch { }
        string name = null;
        try { name = (string)task.Name; } catch { }
        if (string.IsNullOrWhiteSpace(name)) name = path.Length > 0 ? path.TrimEnd('\\').Split('\\')[^1] : "";
        if (string.IsNullOrWhiteSpace(name)) return null;   // a task with neither a name nor a path can't be shown or changed
        bool enabled = false;
        try { enabled = (bool)task.Enabled; } catch { }
        var it = new StartupItem
        {
            Group = StartupGroup.Task,
            Kind = StartupKind.ScheduledTask,
            RawName = name,
            Name = name,
            TaskPath = path,
            Target = target,
            Command = exe != null ? Environment.ExpandEnvironmentVariables((exe.Contains(' ') && !exe.StartsWith('"') ? "\"" + exe + "\"" : exe) + (args.Length > 0 ? " " + args : "")) : com ? Loc.T("start.eng.task.com") : "",
            SourceLabel = Loc.T("start.eng.src.task"),
            Enabled = enabled,
            IsWindowsTask = isWin,
            Description = desc,
        };
        it.RawCommand = it.Command;
        it.Publisher = env.PublisherOf(target) is string p && p.Length > 0 ? p : (author ?? "").StartsWith("$(") ? "" : author ?? "";
        it.Missing = TargetExists(target) == false;
        bool logon = types.Contains(9), boot = types.Contains(8);
        it.StateNote = logon && boot ? Loc.T("start.eng.task.boot_logon") : logon ? Loc.T("start.eng.task.logon") : Loc.T("start.eng.task.boot");
        if (isWin) { it.Locked = true; it.LockReason = Loc.T("start.eng.lock.windows_task"); }
        else if (IsSecurityProduct(name, path, it.Publisher, target)) { it.Locked = true; it.LockReason = Loc.T("start.eng.lock.security_task"); }
        return it;
    }

    // =================================================================
    // Changing
    // =================================================================

    static bool IsAccessDenied(Exception ex) =>
        ex is UnauthorizedAccessException or SecurityException
        || (ex is COMException c && (uint)c.HResult == 0x80070005)
        || (ex.InnerException != null && IsAccessDenied(ex.InnerException));

    /// <summary>Enables or disables the item at startup. Re-validates first, takes a backup, records it in History.</summary>
    public static StartupResult SetEnabled(StartupEnv env, StartupItem it, bool enable)
    {
        if (it.Locked) return StartupResult.Fail(it.LockReason);
        if (it.ReadOnly) return StartupResult.Fail(it.ReadOnlyReason);
        if (it.Enabled == enable) return StartupResult.Done(Loc.T(enable ? "start.eng.already_on" : "start.eng.already_off"));
        try
        {
            return it.Kind switch
            {
                StartupKind.RegistryRun or StartupKind.StartupFolder => SetApproved(it, enable),
                StartupKind.ScheduledTask => SetTask(it, enable),
                StartupKind.Service => SetService(env, it, enable),
                _ => StartupResult.Fail(Loc.T("start.eng.cant_change")),
            };
        }
        catch (Exception ex) when (IsAccessDenied(ex)) { return StartupResult.Admin(); }
        catch (Exception ex) { return StartupResult.Fail(ex.Message); }
    }

    /// <summary>Is the item still in place, exactly as scanned?</summary>
    static bool StillThere(StartupItem it)
    {
        switch (it.Kind)
        {
            case StartupKind.RegistryRun:
            case StartupKind.RunOnce:
                using (var k = it.RunLoc.Open())
                {
                    var v = k?.GetValue(it.RawName, null, RegistryValueOptions.DoNotExpandEnvironmentNames)?.ToString();
                    return v != null && v == it.RawCommand;
                }
            case StartupKind.StartupFolder:
                try
                {
                    if (!File.Exists(it.LnkPath)) return false;
                    if ((File.GetAttributes(it.LnkPath) & FileAttributes.ReparsePoint) != 0) return false;
                    var dir = Path.GetDirectoryName(Path.GetFullPath(it.LnkPath))?.TrimEnd('\\');
                    return string.Equals(dir, Path.GetFullPath(it.Folder).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
                }
                catch { return false; }
            default: return true;
        }
    }

    static StartupResult SetApproved(StartupItem it, bool enable)
    {
        if (it.ApprovedLoc == null) return StartupResult.Fail(Loc.T("start.eng.no_approved"));
        if (!StillThere(it)) return StartupResult.Changed();
        var loc = it.ApprovedLoc;
        // if the state was changed elsewhere (Task Manager, the program itself), don't touch it; refresh the list
        if (ParseApproved(ReadApproved(loc, it.ApprovedName)).enabled != it.Enabled) return StartupResult.Changed();
        var cap = RegBackup.Capture(loc.Hive, loc.Key, it.ApprovedName, loc.View);
        var bytes = ApprovedBytes(enable, DateTime.UtcNow);
        using (var b = loc.OpenBase())
        using (var k = b.CreateSubKey(loc.Key, true))
            k.SetValue(it.ApprovedName, bytes, RegistryValueKind.Binary);
        cap["item"] = it.Name;
        var e = new ChangeEntry
        {
            Module = Module,
            Title = Loc.F(enable ? "start.eng.log.app_on" : "start.eng.log.app_off", it.Name),
            Detail = $"{it.SourceLabel} · {it.Command}",
            UndoKind = RegBackup.Kind,
            Data = cap,
        };
        ChangeLog.Record(e);
        it.Enabled = enable;
        it.DisabledAt = enable ? null : DateTime.Now;
        it.StateNote = enable ? "" : DisabledNote(DateTime.Now);
        return StartupResult.Done(Loc.F(enable ? "start.eng.app_on.done" : "start.eng.app_off.done", it.Name), e);
    }

    static dynamic TaskService()
    {
        dynamic svc = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service")!);
        svc.Connect();
        return svc;
    }

    static StartupResult SetTask(StartupItem it, bool enable)
    {
        dynamic svc = TaskService();
        dynamic task;
        try { task = svc.GetFolder("\\").GetTask(it.TaskPath); }
        catch (Exception ex) when (IsAccessDenied(ex)) { throw; }
        catch { return StartupResult.Changed(); }
        bool now = task.Enabled;
        if (now != it.Enabled) return StartupResult.Changed();
        task.Enabled = enable;
        var e = new ChangeEntry
        {
            Module = Module,
            Title = Loc.F(enable ? "start.eng.log.task_on" : "start.eng.log.task_off", it.Name),
            Detail = $"{Loc.T("start.eng.src.task")} · {it.TaskPath}",
            UndoKind = TaskUndoKind,
            Data = new() { ["path"] = it.TaskPath, ["enabled"] = now ? "1" : "0" },
        };
        ChangeLog.Record(e);
        it.Enabled = enable;
        return StartupResult.Done(Loc.F(enable ? "start.eng.task_on.done" : "start.eng.task_off.done", it.Name), e);
    }

    static (bool, string) UndoTask(ChangeEntry e)
    {
        try
        {
            dynamic svc = TaskService();
            dynamic task = svc.GetFolder("\\").GetTask(e.Data["path"]);
            task.Enabled = e.Data.GetValueOrDefault("enabled") == "1";
            return (true, Loc.T("start.eng.undo.task_ok"));
        }
        catch (Exception ex) when (IsAccessDenied(ex)) { return (false, Loc.T("start.eng.undo.denied")); }
        catch (Exception ex) { return (false, Loc.F("start.eng.undo.failed", ex.Message)); }
    }

    static StartupResult SetService(StartupEnv env, StartupItem it, bool enable)
    {
        var loc = it.ServiceLoc;
        // re-validate: does the key still exist, is the value as we scanned it, is it still allowed?
        using (var k = loc.Open())
        {
            if (k == null) return StartupResult.Changed();
            int type = k.GetValue("Type") is int ti ? ti : 0;
            int start = k.GetValue("Start") is int si ? si : -1;
            if (start != it.StartValue) return StartupResult.Changed();
            var exe = ServiceExe(k.GetValue("ImagePath") as string);
            var (inc, locked, _) = ClassifyService(type, start, exe, it.RawName, it.Name, env.PublisherOf(exe) ?? "", Environment.GetFolderPath(Environment.SpecialFolder.Windows), true);
            if (!inc || locked) return StartupResult.Fail(Loc.T("start.eng.svc.cant_change"));
        }
        int nv = enable ? 2 : 3;   // only Automatic ↔ Manual; NEVER 4 (disabled)
        var cap = RegBackup.Capture(loc.Hive, loc.Key, "Start", loc.View);
        using (var k = loc.Open(true))
        {
            if (k == null) return StartupResult.Changed();
            k.SetValue("Start", nv, RegistryValueKind.DWord);
        }
        cap["svc"] = it.RawName;
        cap["item"] = it.Name;
        var e = new ChangeEntry
        {
            Module = Module,
            Title = Loc.F(enable ? "start.eng.log.svc_on" : "start.eng.log.svc_off", it.Name),
            Detail = Loc.F("start.eng.log.svc_detail", it.RawName, it.StartValue, nv),
            UndoKind = RegBackup.Kind,
            Data = cap,
        };
        ChangeLog.Record(e);
        it.StartValue = nv;
        it.Enabled = enable;
        it.StateNote = ServiceNote(nv, it.Delayed);
        return StartupResult.Done(Loc.F(enable ? "start.eng.svc_on.done" : "start.eng.svc_off.done", it.Name), e);
    }

    /// <summary>
    /// Removes an entry whose target is missing: a Run value is backed up and deleted (undoable from History), a startup
    /// folder shortcut is moved to the Recycle Bin. No other item can be removed.
    /// </summary>
    public static StartupResult RemoveBroken(StartupEnv env, StartupItem it, Window owner)
    {
        if (!it.CanRemove) return StartupResult.Fail(Loc.T("start.eng.remove.only_missing"));
        try
        {
            if (!StillThere(it)) return StartupResult.Changed();
            bool stillMissing = it.EmptyCommand || (it.Kind == StartupKind.RegistryRun ? RunTargetMissing(it.Command, it.Target) : TargetExists(it.Target) == false);
            if (!stillMissing) return StartupResult.Fail(Loc.T("start.eng.remove.target_back"));
            if (it.Kind == StartupKind.RegistryRun)
            {
                var loc = it.RunLoc;
                var cap = RegBackup.Capture(loc.Hive, loc.Key, it.RawName, loc.View);
                if (cap.GetValueOrDefault("exists") != "1") return StartupResult.Changed();
                using (var k = loc.Open(true))
                {
                    if (k == null) return StartupResult.Changed();
                    k.DeleteValue(it.RawName, false);
                }
                cap["item"] = it.Name;
                var e = new ChangeEntry
                {
                    Module = Module,
                    Title = Loc.F("start.eng.log.removed", it.Name),
                    Detail = $"{it.SourceLabel} · {it.Command}",
                    UndoKind = RegBackup.Kind,
                    Data = cap,
                };
                ChangeLog.Record(e);
                return StartupResult.Done(Loc.F("start.eng.removed.done", it.Name), e);
            }
            // startup folder shortcut: only a .lnk inside that folder, and not in a protected area
            var lnk = Path.GetFullPath(it.LnkPath);
            if (!lnk.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) return StartupResult.Fail(Loc.T("start.eng.remove.only_lnk"));
            if (!SafeDelete.IsInside(lnk, it.Folder) || Protected.MustNotDelete(lnk) || GameLibraries.Contains(lnk))
                return StartupResult.Fail(Loc.T("start.eng.remove.protected"));
            var (t, _, _) = ShellLink.Read(lnk);
            if (string.IsNullOrWhiteSpace(t) || TargetExists(t) != false) return StartupResult.Changed();
            if (!env.Recycler(owner, lnk))
                return File.Exists(lnk) && it.NeedsAdmin ? StartupResult.Admin() : StartupResult.Fail(Loc.T("start.eng.remove.move_failed"));
            var e2 = new ChangeEntry
            {
                Module = Module,
                Title = Loc.F("start.eng.log.lnk_recycled", it.Name),
                Detail = Loc.F("start.eng.log.lnk_detail", lnk),
            };
            ChangeLog.Record(e2);
            return StartupResult.Done(Loc.F("start.eng.lnk_recycled.done", it.Name), e2);
        }
        catch (Exception ex) when (IsAccessDenied(ex)) { return StartupResult.Admin(); }
        catch (Exception ex) { return StartupResult.Fail(ex.Message); }
    }

    // =================================================================
    // Add program: a Run value is written (StartupApproved is left alone: absent = enabled)
    // =================================================================

    static readonly string[] RunnableExts = { ".exe", ".bat", ".cmd", ".com" };
    public const int MaxNameLength = 100;
    /// <summary>Windows may not run Run commands longer than this at startup.</summary>
    public const int MaxCommandLength = 259;

    static bool IsRunnable(string path) => RunnableExts.Contains(Path.GetExtension(path ?? ""), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Inspects the chosen file: resolves a shortcut's target and parameters, suggests a name, and reports risky locations
    /// (Downloads, temp folder, removable/network drive) as a warning. Writes nothing.
    /// </summary>
    public static StartupAddPlan PlanAdd(StartupEnv env, string file)
    {
        var p = new StartupAddPlan { Source = file ?? "" };
        try
        {
            if (string.IsNullOrWhiteSpace(file) || !Path.IsPathFullyQualified(file) || !File.Exists(file))
            {
                p.Error = Loc.T("start.eng.add.not_found");
                return p;
            }
            file = Path.GetFullPath(file);
            p.Source = file;
            var target = file;
            if (file.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
            {
                p.IsLink = true;
                var (t, a, _) = ShellLink.Read(file);
                if (string.IsNullOrWhiteSpace(t))
                {
                    p.Error = Loc.T("start.eng.add.lnk_no_target");
                    return p;
                }
                target = t.Trim().Trim('"');
                p.Args = (a ?? "").Trim();
                if (!Path.IsPathFullyQualified(target))
                {
                    p.Error = Loc.F("start.eng.add.lnk_not_full", target);
                    return p;
                }
                if (Directory.Exists(target))
                {
                    p.Error = Loc.T("start.eng.add.lnk_folder");
                    return p;
                }
                if (!File.Exists(target))
                {
                    p.Error = Loc.F("start.eng.add.lnk_missing", target);
                    return p;
                }
            }
            target = Path.GetFullPath(target);
            p.Target = target;
            if (!IsRunnable(target))
            {
                p.Error = Loc.F("start.eng.add.not_runnable", Path.GetFileName(target));
                return p;
            }
            string name;
            if (p.IsLink) name = Path.GetFileNameWithoutExtension(file);   // the shortcut's name is usually the clearest name
            else
            {
                var d = env.DescriptionOf(target);
                name = !string.IsNullOrWhiteSpace(d) && d.Length <= 60 ? d : Path.GetFileNameWithoutExtension(target);
            }
            p.Name = SanitizeName(name);
            if (p.Name.Length == 0) p.Name = SanitizeName(Path.GetFileNameWithoutExtension(target));
            p.Warning = LocationWarning(target);
        }
        catch (Exception ex) { p.Error = Loc.F("start.eng.add.read_failed", ex.Message); }
        return p;
    }

    /// <summary>Registry value name: backslashes and control characters become spaces, whitespace is collapsed, at most 100 characters.</summary>
    public static string SanitizeName(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var sb = new StringBuilder(s.Length);
        bool space = false;
        foreach (var ch in s)
        {
            bool ws = ch == '\\' || char.IsControl(ch) || char.IsWhiteSpace(ch);
            if (ws) { space = true; continue; }
            if (space && sb.Length > 0) sb.Append(' ');
            space = false;
            sb.Append(ch);
        }
        return Cut(sb.ToString(), MaxNameLength);
    }

    static string Cut(string s, int max)
    {
        if (s.Length <= max) return s.Trim();
        s = s[..max];
        if (char.IsHighSurrogate(s[^1])) s = s[..^1];   // don't leave half an emoji
        return s.Trim();
    }

    /// <summary>Run command: quoted full path + parameters (if any). Same format for .bat/.cmd (Explorer runs them via ShellExecute).</summary>
    public static string BuildCommand(string target, string args)
    {
        args = (args ?? "").Trim();
        return "\"" + target + "\"" + (args.Length > 0 ? " " + args : "");
    }

    /// <summary>Splits a command line into (executable, parameters); environment variables are expanded.</summary>
    internal static (string exe, string args) SplitCommand(string command)
    {
        var cmd = Environment.ExpandEnvironmentVariables(command ?? "").Trim();
        if (cmd.Length == 0) return (null, "");
        if (cmd.StartsWith('"'))
        {
            int e = cmd.IndexOf('"', 1);
            return e < 0 ? (cmd.Trim('"'), "") : (cmd[1..e], cmd[(e + 1)..].Trim());
        }
        var exe = CmdLine.ExtractExe(cmd);
        if (exe == null) return (null, "");
        if (cmd.StartsWith(exe, StringComparison.OrdinalIgnoreCase)) return (exe, cmd[exe.Length..].Trim());
        if (exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && cmd.StartsWith(exe[..^4], StringComparison.OrdinalIgnoreCase))
            return (exe, cmd[(exe.Length - 4)..].Trim());
        int sp = cmd.IndexOf(' ');
        return (exe, sp < 0 ? "" : cmd[(sp + 1)..].Trim());
    }

    static string NormArgs(string a) => string.Join(' ', (a ?? "").Split((char[])null, StringSplitOptions.RemoveEmptyEntries));

    static bool SamePath(string a, string b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
        try { return string.Equals(Path.GetFullPath(a.Trim()).TrimEnd('\\'), Path.GetFullPath(b.Trim()).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase); }
        catch { return string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase); }
    }

    /// <summary>
    /// Is there an entry that starts the same file with the same parameters (HKCU/HKLM Run, 32-bit Run, startup folders)?
    /// If so, returns "“Name” (source)", otherwise null.
    /// </summary>
    public static string FindDuplicate(StartupEnv env, string target, string args)
    {
        // existing entries' parameters are compared with environment variables expanded, so the searched ones must be expanded too
        var want = NormArgs(Environment.ExpandEnvironmentVariables(args ?? ""));
        // if the entry is currently disabled (StartupApproved) the user is told so: don't say "already in the list" and point them to an entry that doesn't run
        static string State(RegLoc approved, string name) =>
            approved != null && !ParseApproved(ReadApproved(approved, name)).enabled ? " — " + Loc.T("start.eng.dup.off") : "";
        var runs = new List<(RegLoc loc, RegLoc approved, string label)> { (env.UserRun, env.UserApprovedRun, Loc.T("start.eng.src.hkcu_run")), (env.MachineRun, env.MachineApprovedRun, Loc.T("start.eng.src.hklm_run")) };
        if (env.IncludeRun32) runs.Add((env.MachineRun32, env.MachineApprovedRun32, Loc.T("start.eng.src.hklm_run32")));
        foreach (var (loc, approved, label) in runs)
        {
            if (loc == null) continue;
            try
            {
                using var k = loc.Open();
                if (k == null) continue;
                foreach (var name in k.GetValueNames())
                {
                    string raw;
                    try { raw = k.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames)?.ToString(); } catch { continue; }
                    var (exe, a) = SplitCommand(raw);
                    if (SamePath(exe, target) && string.Equals(NormArgs(a), want, StringComparison.OrdinalIgnoreCase))
                        return Loc.F("start.eng.dup.entry", name.Length > 0 ? name : Loc.T("start.eng.unnamed"), label, State(approved, name));
                }
            }
            catch { }
        }
        foreach (var (folder, approved, label) in new[] { (env.UserStartupFolder, env.UserApprovedFolder, Loc.T("start.eng.src.folder")), (env.CommonStartupFolder, env.MachineApprovedFolder, Loc.T("start.eng.src.folder_common")) })
        {
            try
            {
                if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) continue;
                foreach (var f in Directory.EnumerateFiles(folder, "*.lnk"))
                {
                    var (t, a, _) = ShellLink.Read(f);
                    if (SamePath(t, target) && string.Equals(NormArgs(Environment.ExpandEnvironmentVariables(a ?? "")), want, StringComparison.OrdinalIgnoreCase))
                        return Loc.F("start.eng.dup.entry", Path.GetFileNameWithoutExtension(f), label, State(approved, Path.GetFileName(f)));
                }
            }
            catch { }
        }
        return null;
    }

    /// <summary>A free value name: " (2)", " (3)"… is appended if taken. Names that still have an old disable record (StartupApproved) also
    /// count as taken; otherwise the newly added program would show up as disabled.</summary>
    static string FreeName(RegLoc run, RegLoc approved, string name)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var loc in new[] { run, approved })
        {
            if (loc == null) continue;
            try { using var k = loc.Open(); if (k != null) foreach (var n in k.GetValueNames()) used.Add(n); } catch { }
        }
        if (!used.Contains(name)) return name;
        for (int i = 2; i < 10000; i++)
        {
            var suffix = $" ({i})";
            var cand = Cut(name, MaxNameLength - suffix.Length) + suffix;
            if (!used.Contains(cand)) return cand;
        }
        return null;
    }

    /// <summary>Is the file somewhere it might not be found at startup? If so, returns a soft warning to show the user.</summary>
    public static string LocationWarning(string path)
    {
        static string W(string key) => Loc.T(key) + " " + Loc.T("start.eng.warn.tail");
        try
        {
            var full = Path.GetFullPath(path);
            foreach (var d in DownloadFolders())
                if (SafeDelete.IsInside(full, d)) return W("start.eng.warn.downloads");
            foreach (var d in TempFolders())
                if (SafeDelete.IsInside(full, d)) return W("start.eng.warn.temp");
            var root = Path.GetPathRoot(full) ?? "";
            if (root.StartsWith(@"\\")) return W("start.eng.warn.network_path");
            if (root.Length > 0)
            {
                var type = new DriveInfo(root).DriveType;
                if (type == DriveType.Removable) return W("start.eng.warn.removable");
                if (type == DriveType.Network) return W("start.eng.warn.network_drive");
            }
        }
        catch { }
        return null;
    }

    static IEnumerable<string> DownloadFolders()
    {
        var list = new List<string>();
        try
        {
            if (SHGetKnownFolderPath(new Guid("374DE290-123F-4565-9164-39C4925E467B"), 0, IntPtr.Zero, out var p) == 0 && p != IntPtr.Zero)
            {
                try { var s = Marshal.PtrToStringUni(p); if (!string.IsNullOrEmpty(s)) list.Add(s); }
                finally { Marshal.FreeCoTaskMem(p); }
            }
        }
        catch { }
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(home))
        {
            list.Add(Path.Combine(home, "Downloads"));
            // the Turkish "Downloads" folder name (matching data in Strings.tr.txt, match.care.startup.downloads)
            foreach (var n in Loc.Turkish("match.care.startup.downloads")) list.Add(Path.Combine(home, n));
        }
        return list;
    }

    static IEnumerable<string> TempFolders()
    {
        var list = new List<string>();
        try { list.Add(Path.GetTempPath()); } catch { }
        var t = Environment.GetEnvironmentVariable("TEMP"); if (!string.IsNullOrEmpty(t)) list.Add(t);
        var t2 = Environment.GetEnvironmentVariable("TMP"); if (!string.IsNullOrEmpty(t2)) list.Add(t2);
        var la = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(la)) list.Add(Path.Combine(la, "Temp"));
        var win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (!string.IsNullOrEmpty(win)) list.Add(Path.Combine(win, "Temp"));
        return list;
    }

    [DllImport("shell32.dll")]
    static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid rfid, uint dwFlags, IntPtr hToken, out IntPtr ppszPath);

    /// <summary>
    /// Adds a program to startup: HKCU Run (this user only) or HKLM Run (everyone, requires admin).
    /// Never overwrites an existing value (if the name is taken, " (2)"…), and adds nothing if an entry already starts
    /// the same file with the same parameters. A backup is taken before writing; undoing from History deletes the value.
    /// </summary>
    public static StartupResult AddProgram(StartupEnv env, string target, string args, string name, bool allUsers)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(target) || !Path.IsPathFullyQualified(target.Trim()) || !File.Exists(target.Trim()))
                return StartupResult.Fail(Loc.T("start.eng.add.missing_file"));
            target = Path.GetFullPath(target.Trim());
            if (!IsRunnable(target)) return StartupResult.Fail(Loc.T("start.eng.add.only_programs"));
            args = (args ?? "").Trim();
            if (args.Any(c => c == '\0' || c == '\r' || c == '\n')) return StartupResult.Fail(Loc.T("start.eng.add.one_line"));
            var command = BuildCommand(target, args);
            // If the parameters contain variables such as %APPDATA% (usually coming from a shortcut), the value is written as REG_EXPAND_SZ;
            // with REG_SZ Windows doesn't expand them at startup and the program would receive the literal text "%APPDATA%".
            // If the path itself contains '%' (a folder name) it stays REG_SZ so it isn't expanded.
            bool expand = Environment.ExpandEnvironmentVariables(args) != args && Environment.ExpandEnvironmentVariables(target) == target;
            var kind = expand ? RegistryValueKind.ExpandString : RegistryValueKind.String;
            if (Math.Max(command.Length, expand ? Environment.ExpandEnvironmentVariables(command).Length : 0) > MaxCommandLength)
                return StartupResult.Fail(Loc.F("start.eng.add.too_long", command.Length, MaxCommandLength));
            var clean = SanitizeName(name);
            if (clean.Length == 0) clean = SanitizeName(Path.GetFileNameWithoutExtension(target));
            if (clean.Length == 0) clean = "Program";

            var dup = FindDuplicate(env, target, args);
            if (dup != null) return StartupResult.Fail(Loc.F(args.Length > 0 ? "start.eng.add.dup_args" : "start.eng.add.dup", dup));

            if (allUsers && env.MachineNeedsAdmin && !FileOps.IsAdmin)
                return StartupResult.Admin(Loc.T("start.eng.add.admin_all"));
            var loc = allUsers ? env.MachineRun : env.UserRun;
            var approved = allUsers ? env.MachineApprovedRun : env.UserApprovedRun;
            var finalName = FreeName(loc, approved, clean);
            if (finalName == null) return StartupResult.Fail(Loc.T("start.eng.add.too_many_names"));

            var cap = RegBackup.Capture(loc.Hive, loc.Key, finalName, loc.View);
            if (cap.GetValueOrDefault("exists") != "0")
                return StartupResult.Fail(Loc.T("start.eng.add.race"));
            using (var b = loc.OpenBase())
            using (var k = b.CreateSubKey(loc.Key, true))
            {
                // one last check: if a value with the same name was written in the meantime, don't overwrite it
                if (k.GetValue(finalName) != null) return StartupResult.Fail(Loc.T("start.eng.add.race"));
                k.SetValue(finalName, command, kind);
            }
            cap["item"] = finalName;
            var e = new ChangeEntry
            {
                Module = Module,
                Title = Loc.F("start.eng.log.added", finalName),
                Detail = command,
                UndoKind = RegBackup.Kind,
                Data = cap,
            };
            ChangeLog.Record(e);
            var r = StartupResult.Done(Loc.F(allUsers ? "start.eng.added.done_all" : "start.eng.added.done", finalName), e);
            r.AddedName = finalName;
            r.AddedLoc = loc;
            return r;
        }
        // If "Only for me" can't be written, restarting as admin is not the fix: an elevated Tidy may run under a different
        // admin account and the program would be added to that account's startup.
        catch (Exception ex) when (IsAccessDenied(ex) && allUsers) { return StartupResult.Admin(Loc.T("start.eng.add.admin")); }
        catch (Exception ex) when (IsAccessDenied(ex)) { return StartupResult.Fail(Loc.T("start.eng.add.no_write")); }
        catch (Exception ex) { return StartupResult.Fail(Loc.F("start.eng.add.failed", ex.Message)); }
    }

}
