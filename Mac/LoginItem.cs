using System.IO;
using System.Security;

namespace Tidy;

/// <summary>"Start at login": a launch agent in the user's Library, written and removed only by this switch.</summary>
public static class LoginItem
{
    static string File_ => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "LaunchAgents", AppPaths.Id + ".plist");

    /// <summary>Runs from an Applications folder (not from the disk image or Downloads)?</summary>
    public static bool Installed => OperatingSystem.IsMacOS() && AppContext.BaseDirectory.Contains("/Applications/") && !AppContext.BaseDirectory.Contains("/AppTranslocation/");

    public static bool On => OperatingSystem.IsMacOS() && File.Exists(File_);

    public static bool Set(bool on)
    {
        if (!OperatingSystem.IsMacOS()) return false;
        try
        {
            if (!on) { File.Delete(File_); return true; }
            Directory.CreateDirectory(Path.GetDirectoryName(File_));
            File.WriteAllText(File_, $"""
                <?xml version="1.0" encoding="UTF-8"?>
                <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
                <plist version="1.0"><dict>
                  <key>Label</key><string>{AppPaths.Id}</string>
                  <key>ProgramArguments</key><array><string>{SecurityElement.Escape(Environment.ProcessPath)}</string><string>{AppPaths.ArgTray}</string></array>
                  <key>RunAtLoad</key><true/>
                  <key>ProcessType</key><string>Interactive</string>
                </dict></plist>
                """);
            return true;
        }
        catch (Exception e) { App.LogError(e); return false; }
    }
}
