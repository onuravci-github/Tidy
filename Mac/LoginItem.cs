using System.IO;
using System.Security;
using System.Xml;
using System.Xml.Linq;
using Tidy.Care;

namespace Tidy;

/// <summary>"Start at login": a launch agent in the user's Library, written and removed only by this switch.</summary>
public static class LoginItem
{
    static string File_ => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "LaunchAgents", AppPaths.Id + ".plist");

    /// <summary>The part of launchd that belongs to the logged-in user.</summary>
    internal static string Domain => "gui/" + MacNative.UserId;

    // AbandonProcessGroup: without it launchd ends the update helper together with Tidy.
    static string Plist => $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
        <plist version="1.0"><dict>
          <key>Label</key><string>{AppPaths.Id}</string>
          <key>ProgramArguments</key><array><string>{SecurityElement.Escape(Environment.ProcessPath)}</string><string>{AppPaths.ArgTray}</string></array>
          <key>RunAtLoad</key><true/>
          <key>AbandonProcessGroup</key><true/>
          <key>AssociatedBundleIdentifiers</key><string>{AppPaths.Id}</string>
          <key>ProcessType</key><string>Interactive</string>
        </dict></plist>
        """;

    /// <summary>Runs from an Applications folder (not from the disk image or Downloads)?</summary>
    public static bool Installed => OperatingSystem.IsMacOS() && AppContext.BaseDirectory.Contains("/Applications/") && !AppContext.BaseDirectory.Contains("/AppTranslocation/");

    /// <summary>The program a launch agent file starts; null if that can't be read.</summary>
    internal static string ProgramIn(string plist)
    {
        try
        {
            using var r = XmlReader.Create(new StringReader(plist), new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore });
            return XDocument.Load(r).Descendants("key").FirstOrDefault(k => k.Value == "ProgramArguments")?.ElementsAfterSelf().FirstOrDefault()?.Element("string")?.Value;
        }
        catch { return null; }
    }

    /// <summary>Does the file start a Tidy that is still there? After Tidy was moved, or opened from a disk image, it may not.</summary>
    static bool Works { get { try { return File.Exists(ProgramIn(File.ReadAllText(File_))); } catch { return false; } } }

    /// <summary>The file is there, its Tidy too, and launchd hasn't been told to ignore it (Care → Startup does that, and it outlives the file).</summary>
    public static bool On => OperatingSystem.IsMacOS() && Works
        && Task.Run(() => MacStartupEngine.Overrides(Domain)).GetAwaiter().GetResult()?.GetValueOrDefault(AppPaths.Id) != true;

    /// <summary>Only an installed Tidy can be switched on: the disk image and Downloads give it a path that is gone tomorrow.</summary>
    public static bool Set(bool on)
    {
        if (!OperatingSystem.IsMacOS() || on && !Installed) return false;
        try
        {
            if (on)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(File_));
                File.WriteAllText(File_, Plist);
                Task.Run(() => Files.Tool("/bin/launchctl", 10_000, "enable", Domain + "/" + AppPaths.Id)).GetAwaiter().GetResult();
            }
            else File.Delete(File_);
            MacState.Now.LoginDefaultDone = true; MacState.Now.Save();
            return !on || On;
        }
        catch (Exception e) { App.LogError(e); return false; }
    }

    /// <summary>
    /// At every start: like on Windows, Tidy is ready after each login until the user says otherwise. This waits for the first start
    /// from Applications, because many people open the app inside the disk image first. An existing file follows Tidy to its new place.
    /// </summary>
    public static void AtStart()
    {
        if (AppPaths.IsOverride || !Installed) return;
        try
        {
            if (!File.Exists(File_)) { if (!MacState.Now.LoginDefaultDone) Set(true); return; }
            if (File.ReadAllText(File_) != Plist) File.WriteAllText(File_, Plist);
            if (!MacState.Now.LoginDefaultDone) { MacState.Now.LoginDefaultDone = true; MacState.Now.Save(); }
        }
        catch (Exception e) { App.LogError(e); }
    }
}
