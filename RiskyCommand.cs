namespace Tidy;

/// <summary>
/// Commands typed into quick search (Alt+S) that can shut the computer down or destroy data: these ask for confirmation
/// before running. Pure text check, no side effects (tested by --risktest).
/// </summary>
public static class RiskyCommand
{
    // always risky, whatever the arguments
    static readonly HashSet<string> Always = new(StringComparer.OrdinalIgnoreCase)
    {
        "logoff", "format", "diskpart", "bcdedit", "del", "erase", "sdelete", "tsshutdn",
        "restart-computer", "stop-computer", "format-volume", "clear-disk", "remove-partition", "initialize-disk",
    };

    /// <summary>True when the command (with or without the leading '>' console prefix) needs confirmation.</summary>
    public static bool Is(string text)
    {
        var t = (text ?? "").Trim().TrimStart('>', '\'').Trim();
        if (t.Length == 0) return false;
        // every part of a chained command counts: a & b, a && b, a | b, a; b
        foreach (var part in t.Split(new[] { '&', '|', ';', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            if (PartIs(part)) return true;
        return false;
    }

    static bool PartIs(string part)
    {
        var tok = part.Split((char[])null, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim('"')).ToList();
        if (tok.Count == 0) return false;
        // PowerShell cmdlets anywhere ("powershell Restart-Computer", "pwsh -c Stop-Computer")
        if (tok.Any(x => Always.Contains(x) && x.Contains('-'))) return true;
        var cmd = Name(tok[0]);
        var args = tok.Skip(1).Select(a => a.ToLowerInvariant()).ToList();
        bool Flag(params string[] f) => args.Any(a => (a.StartsWith('-') || a.StartsWith('/')) && f.Contains(a[1..].Split(':')[0]));
        switch (cmd)
        {
            case "shutdown": return args.Count > 0 && !Flag("a");          // shutdown -a cancels a pending shutdown
            case "rd": case "rmdir": return Flag("s");
            case "rm": case "remove-item": case "ri": return Flag("r", "recurse", "rf", "fr", "force");
            case "reg": return args.Count > 0 && args[0] == "delete";
            case "taskkill": return Flag("f");
            case "cipher": return Flag("w");
            case "vssadmin": case "wbadmin": return args.Count > 0 && args[0] == "delete";
            case "wmic": return args.Contains("delete");
            case "net": return args.Count > 1 && args[0] == "user" && args.Contains("/delete");
            default: return Always.Contains(cmd);
        }
    }

    /// <summary>"C:\Windows\System32\shutdown.exe" → "shutdown".</summary>
    static string Name(string token)
    {
        var n = token.Replace('/', '\\');
        int s = n.LastIndexOf('\\'); if (s >= 0) n = n[(s + 1)..];
        foreach (var ext in new[] { ".exe", ".com", ".bat", ".cmd" })
            if (n.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) { n = n[..^ext.Length]; break; }
        return n.ToLowerInvariant();
    }
}
