using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace Tidy.Care;

// =====================================================================
// Security: a quick, READ-ONLY front end for Windows Defender and the firewall.
// Tidy never changes any setting here: it does not turn protection off, does not add/remove
// exclusions and does not touch the firewall. All it does is read the status and ask Defender
// to run a scan or a definition update (MpCmdRun.exe). Defender handles any threats it finds
// on its own, as usual (-DisableRemediation is never used).
// =====================================================================

/// <summary>The color (state) of a status card.</summary>
public enum SecState { Ok, Warn, Bad, Unknown, Info }

/// <summary>A single status card shown in the UI.</summary>
public sealed class SecItem
{
    public string Key = "";
    public string Title = "";
    public string Glyph = "";
    public SecState State = SecState.Unknown;
    public string Value = "";
    public string Detail = "";
}

/// <summary>The fields of Get-MpComputerStatus output that we use.</summary>
public sealed class DefenderStatus
{
    /// <summary>Could the status be read? (false if Defender is off/removed or the command is missing)</summary>
    public bool Available;
    public string Error = "";
    public bool? AMServiceEnabled, AntivirusEnabled, RealTimeProtectionEnabled, IsTamperProtected;
    public DateTime? SignatureUpdatedUtc, QuickScanEndUtc, FullScanEndUtc;
    public string SignatureVersion = "", RunningMode = "", ProductVersion = "";

    /// <summary>Is Defender in secondary protection (passive / EDR) mode? Then another program is the main protector.</summary>
    public bool IsPassive => RunningMode.Contains("Passive", StringComparison.OrdinalIgnoreCase) || RunningMode.Contains("EDR", StringComparison.OrdinalIgnoreCase);
}

public sealed class FirewallProfile
{
    public string Name = "";
    public bool Enabled;
    /// <summary>The profile's name in the selected language (the property name is a leftover from the Turkish-only days).</summary>
    public string LocalName => Name switch
    {
        "Domain" => Loc.T("sec.eng.fw.domain"),
        "Private" => Loc.T("sec.eng.fw.private"),
        "Public" => Loc.T("sec.eng.fw.public"),
        _ => Name,
    };
}

/// <summary>An antivirus program registered with Windows Security Center (root/SecurityCenter2).</summary>
public sealed class AvProduct
{
    public string Name = "";
    public int ProductState;
    /// <summary>Second byte of productState: 0x10/0x11 = enabled.</summary>
    public bool Enabled => ((ProductState >> 12) & 0xF) == 1;
    /// <summary>Last byte of productState: 0x00 = definitions up to date, 0x10 = out of date.</summary>
    public bool UpToDate => ((ProductState >> 4) & 0xF) == 0;
    public bool IsDefender => Name.Contains("Defender", StringComparison.OrdinalIgnoreCase);
}

/// <summary>A recently detected threat (Get-MpThreatDetection + name from Get-MpThreat).</summary>
public sealed class ThreatInfo
{
    public string Id = "";
    public string Name = "";
    public int Severity;
    public DateTime? TimeUtc;
    public int Status;
    public string Resources = "";

    /// <summary>
    /// The threat's state: Bad = detected but not neutralized (pending / quarantine-removal failed / abandoned),
    /// Warn = allowed by the user or status unknown (don't raise a red alarm), Ok = cleaned/quarantined/blocked.
    /// </summary>
    public SecState Level => Status switch
    {
        1 or 102 or 103 or 105 or 107 => SecState.Bad,
        0 or 5 or 104 => SecState.Warn,
        _ => SecState.Ok,
    };

    /// <summary>Is this a threat that still needs attention (was not neutralized)?</summary>
    public bool NeedsAttention => Level == SecState.Bad;

    public string StatusText => Status switch
    {
        1 => Loc.T("sec.eng.threat.status.pending"),
        2 => Loc.T("sec.eng.threat.status.cleaned"),
        3 => Loc.T("sec.eng.threat.status.quarantined"),
        4 => Loc.T("sec.eng.threat.status.removed"),
        5 => Loc.T("sec.eng.threat.status.allowed"),
        6 => Loc.T("sec.eng.threat.status.blocked"),
        102 => Loc.T("sec.eng.threat.status.quarantine_failed"),
        103 => Loc.T("sec.eng.threat.status.remove_failed"),
        104 => Loc.T("sec.eng.threat.status.allow_failed"),
        105 => Loc.T("sec.eng.threat.status.abandoned"),
        107 => Loc.T("sec.eng.threat.status.block_failed"),
        _ => Loc.T("sec.eng.threat.status.unknown"),
    };

    public string SeverityText => Severity switch
    {
        1 => Loc.T("sec.eng.severity.low"), 2 => Loc.T("sec.eng.severity.medium"), 4 => Loc.T("sec.eng.severity.high"), 5 => Loc.T("sec.eng.severity.severe"), _ => "",
    };

    /// <summary>The first path where the threat was found (prefixes like "file:_C:\x.exe" are stripped).</summary>
    public string FirstPath
    {
        get
        {
            var first = Resources.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";
            int i = first.IndexOf(":_", StringComparison.Ordinal);
            if (i > 0 && i < 24) first = first[(i + 2)..]; // file:_, containerfile:_, webfile:_, regkey:_ …
            return first;
        }
    }
}

/// <summary>A complete reading: raw data + classified cards.</summary>
public sealed class SecuritySnapshot
{
    public DefenderStatus Defender = new();
    /// <summary>null = the firewall status could not be read.</summary>
    public List<FirewallProfile> Firewall;
    /// <summary>null = Security Center could not be read (e.g. Windows Server).</summary>
    public List<AvProduct> Antivirus;
    /// <summary>null = the threat history could not be read.</summary>
    public List<ThreatInfo> Threats;
    public string FirewallError = "", AntivirusError = "", ThreatsError = "";

    /// <summary>The enabled non-Defender antivirus (if any).</summary>
    public AvProduct ThirdParty;
    /// <summary>Is Windows Defender the main protector?</summary>
    public bool DefenderActive;

    public List<SecItem> Items = new();
    public SecState Overall = SecState.Unknown;
    public string OverallTitle = "", OverallDetail = "";
    /// <summary>OverallDetail without the "Protected by: …" part (the UI shows the protector separately).</summary>
    public string OverallCore = "";
    public string ProtectorName = "";

    public DateTime ReadAt = DateTime.Now;
    public TimeSpan ReadTime;
}

public static partial class SecurityEngine
{
    // -----------------------------------------------------------------
    // Reading the status (PowerShell, parallel, with timeouts)
    // -----------------------------------------------------------------

    const int PsTimeoutMs = 30000;

    // Each query catches its own error and returns {"Error":"..."}; that way a missing command or
    // a Defender disabled by a third-party antivirus can never crash the app.
    const string PsDefender =
        "try { Get-MpComputerStatus -ErrorAction Stop | Select-Object AMServiceEnabled,AntivirusEnabled,RealTimeProtectionEnabled,IsTamperProtected," +
        "AntivirusSignatureLastUpdated,AntivirusSignatureVersion,QuickScanEndTime,FullScanEndTime,AMRunningMode,AMProductVersion | ConvertTo-Json -Compress } " +
        "catch { ConvertTo-Json -Compress -InputObject @{ Error = [string]$_.Exception.Message } }";

    const string PsFirewall =
        "try { ConvertTo-Json -Compress -InputObject @(Get-NetFirewallProfile -ErrorAction Stop | Select-Object Name,@{n='Enabled';e={[string]$_.Enabled}}) } " +
        "catch { ConvertTo-Json -Compress -InputObject @{ Error = [string]$_.Exception.Message } }";

    const string PsAntivirus =
        "try { ConvertTo-Json -Compress -InputObject @(Get-CimInstance -Namespace root/SecurityCenter2 -ClassName AntiVirusProduct -ErrorAction Stop | Select-Object displayName,productState) } " +
        "catch { ConvertTo-Json -Compress -InputObject @{ Error = [string]$_.Exception.Message } }";

    // Threats from the last 30 days; names are mapped from Get-MpThreat. Dates are emitted as ISO-8601 (UTC).
    const string PsThreats =
        "try { $since=(Get-Date).AddDays(-30); $names=@{}; foreach($t in @(Get-MpThreat -ErrorAction SilentlyContinue)){ $names[[string]$t.ThreatID]=$t }; " +
        "$d=@(Get-MpThreatDetection -ErrorAction Stop | Where-Object { $_.InitialDetectionTime -ge $since } | Sort-Object InitialDetectionTime -Descending | Select-Object -First 200 | ForEach-Object { " +
        "$t=$names[[string]$_.ThreatID]; [pscustomobject]@{ Id=[string]$_.ThreatID; Name=$(if($t){[string]$t.ThreatName}else{''}); Severity=$(if($t){[int]$t.SeverityID}else{0}); " +
        "Time=$(if($_.InitialDetectionTime){$_.InitialDetectionTime.ToUniversalTime().ToString('o')}else{$null}); Status=[int]$_.ThreatStatusID; Resources=(@($_.Resources) -join '|') } }); " +
        "ConvertTo-Json -Compress -Depth 3 -InputObject $d } " +
        "catch { ConvertTo-Json -Compress -InputObject @{ Error = [string]$_.Exception.Message } }";

    /// <summary>Reads the whole status with four parallel PowerShell queries and classifies it. Changes nothing.</summary>
    public static async Task<SecuritySnapshot> ReadAsync(CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        async Task<string> Q(string cmd)
        {
            try
            {
                var (exit, output, error) = await Proc.PowerShellAsync(cmd, PsTimeoutMs, ct).ConfigureAwait(false);
                // Proc.RunAsync returns -1 only on timeout (we don't look at the error text: it may be localized)
                if (exit == -1) return JsonSerializer.Serialize(new { Error = Loc.T("sec.eng.err.timeout") });
                return string.IsNullOrWhiteSpace(output) ? JsonSerializer.Serialize(new { Error = string.IsNullOrWhiteSpace(error) ? Loc.T("sec.eng.err.empty") : error.Trim() }) : output;
            }
            catch (Exception ex) { return JsonSerializer.Serialize(new { Error = ex.Message }); }
        }
        var tD = Q(PsDefender); var tF = Q(PsFirewall); var tA = Q(PsAntivirus); var tT = Q(PsThreats);
        await Task.WhenAll(tD, tF, tA, tT).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var snap = Build(tD.Result, tF.Result, tA.Result, tT.Result, DateTime.UtcNow);
        snap.ReadTime = sw.Elapsed;
        return snap;
    }

    /// <summary>Builds a snapshot from the raw JSON outputs (tests call this with fake JSON).</summary>
    public static SecuritySnapshot Build(string defenderJson, string firewallJson, string avJson, string threatsJson, DateTime nowUtc)
    {
        var s = new SecuritySnapshot { Defender = ParseDefender(defenderJson) };
        s.Firewall = ParseFirewall(firewallJson, out s.FirewallError);
        s.Antivirus = ParseAntivirus(avJson, out s.AntivirusError);
        s.Threats = ParseThreats(threatsJson, out s.ThreatsError);
        Classify(s, nowUtc);
        return s;
    }

    // -----------------------------------------------------------------
    // JSON parsing (robust to both PowerShell 5.1 and 7 formats)
    // -----------------------------------------------------------------

    /// <summary>Finds the first JSON value in the output (it may be preceded by a warning line).</summary>
    static JsonDocument Doc(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        int a = json.IndexOfAny(new[] { '{', '[' });
        if (a < 0) return null;
        try { return JsonDocument.Parse(json[a..], new JsonDocumentOptions { AllowTrailingCommas = true }); }
        catch { return null; }
    }

    static string ErrorOf(JsonElement e)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty("Error", out var er) ? (er.ValueKind == JsonValueKind.String ? er.GetString() : er.ToString()) ?? Loc.T("sec.eng.err.unknown") : null;

    static JsonElement? Prop(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object) return null;
        foreach (var p in e.EnumerateObject())
            if (p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return p.Value;
        return null;
    }

    /// <summary>Accepts true/false, 1/0 and "True"/"False". In GpoBoolean, 2 = "not configured" (treated as on).</summary>
    public static bool? ReadBool(JsonElement? v)
    {
        if (v is not JsonElement e) return null;
        switch (e.ValueKind)
        {
            case JsonValueKind.True: return true;
            case JsonValueKind.False: return false;
            case JsonValueKind.Number: return e.TryGetInt32(out var i) ? i != 0 : null;
            case JsonValueKind.String:
                var s = e.GetString()?.Trim() ?? "";
                if (s.Equals("True", StringComparison.OrdinalIgnoreCase) || s == "1") return true;
                if (s.Equals("False", StringComparison.OrdinalIgnoreCase) || s == "0") return false;
                if (s.Equals("NotConfigured", StringComparison.OrdinalIgnoreCase)) return true;
                return null;
            default: return null;
        }
    }

    static int ReadInt(JsonElement? v)
    {
        if (v is not JsonElement e) return 0;
        if (e.ValueKind == JsonValueKind.Number && e.TryGetInt64(out var l)) return (int)l;
        if (e.ValueKind == JsonValueKind.String && int.TryParse(e.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var i)) return i;
        return 0;
    }

    static string ReadString(JsonElement? v)
        => v is JsonElement e ? e.ValueKind switch { JsonValueKind.String => e.GetString() ?? "", JsonValueKind.Null or JsonValueKind.Undefined => "", _ => e.ToString() } : "";

    /// <summary>
    /// PowerShell dates: 5.1 gives "/Date(1797554045000)/" (UTC milliseconds), 7 and our own query give ISO-8601.
    /// Dates before 2000 are ignored (Defender may return 1601 for "never").
    /// </summary>
    public static DateTime? ParseDate(JsonElement? v)
    {
        if (v is not JsonElement e) return null;
        DateTime? r = null;
        if (e.ValueKind == JsonValueKind.String)
        {
            var s = e.GetString()?.Trim() ?? "";
            if (s.StartsWith("/Date(", StringComparison.Ordinal))
            {
                var inner = s[6..].TrimEnd(')', '/');
                int cut = inner.IndexOfAny(new[] { '+', '-' }, 1); // "/Date(123+0300)/" format
                if (cut > 0) inner = inner[..cut];
                if (long.TryParse(inner, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ms))
                    r = DateTime.UnixEpoch.AddMilliseconds(ms);
            }
            else if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d))
                r = DateTime.SpecifyKind(d, DateTimeKind.Utc);
        }
        else if (e.ValueKind == JsonValueKind.Object)
        {
            // ConvertTo-Json sometimes writes a DateTime as { value: "/Date(..)/", DateTime: "..." }
            var inner = Prop(e, "value");
            if (inner != null) return ParseDate(inner);
        }
        if (r is DateTime x && x.Year < 2000) return null;
        return r;
    }

    public static DefenderStatus ParseDefender(string json)
    {
        var d = new DefenderStatus();
        using var doc = Doc(json);
        if (doc == null) { d.Error = Loc.T("sec.eng.err.defender"); return d; }
        var e = doc.RootElement;
        if (e.ValueKind == JsonValueKind.Array && e.GetArrayLength() > 0) e = e[0];
        var err = ErrorOf(e);
        if (err != null || e.ValueKind != JsonValueKind.Object) { d.Error = err ?? Loc.T("sec.eng.err.unexpected"); return d; }
        d.Available = true;
        d.AMServiceEnabled = ReadBool(Prop(e, "AMServiceEnabled"));
        d.AntivirusEnabled = ReadBool(Prop(e, "AntivirusEnabled"));
        d.RealTimeProtectionEnabled = ReadBool(Prop(e, "RealTimeProtectionEnabled"));
        d.IsTamperProtected = ReadBool(Prop(e, "IsTamperProtected"));
        d.SignatureUpdatedUtc = ParseDate(Prop(e, "AntivirusSignatureLastUpdated"));
        d.QuickScanEndUtc = ParseDate(Prop(e, "QuickScanEndTime"));
        d.FullScanEndUtc = ParseDate(Prop(e, "FullScanEndTime"));
        d.SignatureVersion = ReadString(Prop(e, "AntivirusSignatureVersion"));
        d.RunningMode = ReadString(Prop(e, "AMRunningMode"));
        d.ProductVersion = ReadString(Prop(e, "AMProductVersion"));
        return d;
    }

    static IEnumerable<JsonElement> Elements(JsonElement e)
    {
        if (e.ValueKind == JsonValueKind.Array) foreach (var x in e.EnumerateArray()) yield return x;
        else if (e.ValueKind == JsonValueKind.Object) yield return e; // a single item may arrive as an object rather than an array
    }

    public static List<FirewallProfile> ParseFirewall(string json, out string error)
    {
        error = "";
        using var doc = Doc(json);
        if (doc == null) { error = Loc.T("sec.eng.err.firewall"); return null; }
        if (ErrorOf(doc.RootElement) is string er) { error = er; return null; }
        var list = new List<FirewallProfile>();
        foreach (var x in Elements(doc.RootElement))
        {
            var name = ReadString(Prop(x, "Name"));
            if (name.Length == 0) continue;
            list.Add(new FirewallProfile { Name = name, Enabled = ReadBool(Prop(x, "Enabled")) ?? false });
        }
        if (list.Count == 0) { error = Loc.T("sec.eng.err.no_profile"); return null; }
        return list;
    }

    public static List<AvProduct> ParseAntivirus(string json, out string error)
    {
        error = "";
        using var doc = Doc(json);
        if (doc == null) { error = Loc.T("sec.eng.err.antivirus"); return null; }
        if (ErrorOf(doc.RootElement) is string er) { error = er; return null; }
        var list = new List<AvProduct>();
        foreach (var x in Elements(doc.RootElement))
        {
            var name = ReadString(Prop(x, "displayName"));
            if (name.Length == 0) continue;
            list.Add(new AvProduct { Name = name, ProductState = ReadInt(Prop(x, "productState")) });
        }
        return list;
    }

    public static List<ThreatInfo> ParseThreats(string json, out string error)
    {
        error = "";
        using var doc = Doc(json);
        if (doc == null) { error = Loc.T("sec.eng.err.threats"); return null; }
        if (ErrorOf(doc.RootElement) is string er) { error = er; return null; }
        var list = new List<ThreatInfo>();
        foreach (var x in Elements(doc.RootElement))
        {
            if (x.ValueKind != JsonValueKind.Object) continue;
            list.Add(new ThreatInfo
            {
                Id = ReadString(Prop(x, "Id")),
                Name = ReadString(Prop(x, "Name")),
                Severity = ReadInt(Prop(x, "Severity")),
                TimeUtc = ParseDate(Prop(x, "Time")),
                Status = ReadInt(Prop(x, "Status")),
                Resources = ReadString(Prop(x, "Resources")),
            });
        }
        return list.OrderByDescending(t => t.TimeUtc ?? DateTime.MinValue).ToList();
    }

    // -----------------------------------------------------------------
    // Classification: green / orange / red cards
    // -----------------------------------------------------------------

    /// <summary>Orange if virus definitions are older than this many days, red if older than the second limit.</summary>
    public const int SigWarnDays = 3, SigBadDays = 14;
    /// <summary>Orange if the last scan is older than this many days.</summary>
    public const int ScanWarnDays = 14;

    static string LocalDate(DateTime utc) => utc.ToLocalTime().ToString("d MMMM yyyy HH:mm", Fmt.Culture);

    /// <summary>"today", "yesterday", "5 days ago", "3 weeks ago"… (in the selected language)</summary>
    public static string AgoText(DateTime utc, DateTime nowUtc)
    {
        var local = utc.ToLocalTime().Date;
        var today = nowUtc.ToLocalTime().Date;
        int days = (int)Math.Round((today - local).TotalDays);
        if (days <= 0) return Loc.F("sec.eng.ago.today", utc.ToLocalTime().ToString("HH:mm", Fmt.Culture));
        if (days == 1) return Loc.F("sec.eng.ago.yesterday", utc.ToLocalTime().ToString("HH:mm", Fmt.Culture));
        if (days < 14) return Loc.P("sec.eng.ago.days", days, days);
        if (days < 60) return Loc.P("sec.eng.ago.weeks", days / 7, days / 7);
        if (days < 730) return Loc.P("sec.eng.ago.months", days / 30, days / 30);
        return Loc.P("sec.eng.ago.years", days / 365, days / 365);
    }

    /// <summary>"a", "a and b", "a, b and c" (in the selected language).</summary>
    public static string JoinList(IList<string> items)
    {
        if (items == null || items.Count == 0) return "";
        if (items.Count == 1) return items[0];
        return Loc.F("sec.eng.list.and", string.Join(", ", items.Take(items.Count - 1)), items[^1]);
    }

    public static void Classify(SecuritySnapshot s, DateTime nowUtc)
    {
        var d = s.Defender;
        s.ThirdParty = s.Antivirus?.FirstOrDefault(a => !a.IsDefender && a.Enabled);
        s.DefenderActive = d.Available && d.AntivirusEnabled != false && d.AMServiceEnabled != false && !d.IsPassive;
        s.ProtectorName = s.DefenderActive ? "Microsoft Defender" : s.ThirdParty?.Name ?? "";
        bool third = s.ThirdParty != null && !s.DefenderActive;
        string tp = s.ThirdParty?.Name ?? "";
        s.Items.Clear();

        // 1) Real-time protection
        var rt = new SecItem { Key = "realtime", Title = Loc.T("sec.eng.realtime.title"), Glyph = "\uEA18" };
        if (third)
        { rt.State = SecState.Ok; rt.Value = Loc.T("sec.eng.on"); rt.Detail = Loc.F("sec.eng.realtime.third", tp); }
        else if (!d.Available)
        { rt.State = SecState.Unknown; rt.Value = Loc.T("sec.eng.unreadable"); rt.Detail = Loc.T("sec.eng.realtime.unavailable"); }
        else if (d.IsPassive && s.ThirdParty == null)
        { rt.State = SecState.Warn; rt.Value = Loc.T("sec.eng.standby"); rt.Detail = Loc.T("sec.eng.realtime.passive"); }
        else if (d.RealTimeProtectionEnabled == true && d.AntivirusEnabled != false)
        { rt.State = SecState.Ok; rt.Value = Loc.T("sec.eng.on"); rt.Detail = Loc.T("sec.eng.realtime.on"); }
        else if (d.RealTimeProtectionEnabled == null && d.AntivirusEnabled != false)
        { rt.State = SecState.Unknown; rt.Value = Loc.T("sec.eng.unknown"); rt.Detail = Loc.T("sec.eng.realtime.unknown"); }
        else
        { rt.State = SecState.Bad; rt.Value = Loc.T("sec.eng.off"); rt.Detail = Loc.T("sec.eng.realtime.off"); }
        s.Items.Add(rt);

        // 2) Virus definitions
        var sig = new SecItem { Key = "signatures", Title = Loc.T("sec.eng.sig.title"), Glyph = "\uE895" };
        if (third)
        {
            sig.State = s.ThirdParty.UpToDate ? SecState.Ok : SecState.Warn;
            sig.Value = s.ThirdParty.UpToDate ? Loc.T("sec.eng.sig.current") : Loc.T("sec.eng.sig.old");
            sig.Detail = Loc.F("sec.eng.sig.third", tp);
        }
        else if (d.SignatureUpdatedUtc is DateTime su)
        {
            double age = (nowUtc - su).TotalDays;
            sig.State = age > SigBadDays ? SecState.Bad : age > SigWarnDays ? SecState.Warn : SecState.Ok;
            sig.Value = age < 1 ? Loc.T("sec.eng.sig.current") : Loc.P("sec.eng.sig.updated_days", (int)age, (int)age);
            sig.Detail = (d.SignatureVersion.Length > 0 ? Loc.F("sec.eng.sig.version", d.SignatureVersion) + " · " : "") + LocalDate(su)
                + (sig.State == SecState.Ok ? "" : Loc.F("sec.eng.sig.hint", Loc.T("sec.update")));
        }
        else
        { sig.State = SecState.Unknown; sig.Value = Loc.T("sec.eng.unknown"); sig.Detail = Loc.T("sec.eng.sig.no_date"); }
        s.Items.Add(sig);

        // 3) Last scan
        var sc = new SecItem { Key = "lastscan", Title = Loc.T("sec.eng.scan.title"), Glyph = "\uE721" };
        if (third)
        { sc.State = SecState.Info; sc.Value = Loc.T("sec.eng.other_program"); sc.Detail = Loc.F("sec.eng.scan.third", tp); }
        else if (!d.Available)
        { sc.State = SecState.Unknown; sc.Value = Loc.T("sec.eng.unknown"); sc.Detail = Loc.T("sec.eng.scan.no_history"); }
        else
        {
            var q = d.QuickScanEndUtc; var f = d.FullScanEndUtc;
            DateTime? last = q is null ? f : f is null ? q : (q > f ? q : f);
            if (last is DateTime l)
            {
                bool isFull = f == last;
                double age = (nowUtc - l).TotalDays;
                sc.State = age > ScanWarnDays ? SecState.Warn : SecState.Ok;
                sc.Value = Loc.Cap(AgoText(l, nowUtc));
                sc.Detail = (isFull ? Loc.T("sec.eng.scan.full") : Loc.T("sec.eng.scan.quick")) + " · " + LocalDate(l)
                    + (isFull ? "" : f is DateTime ff ? Loc.F("sec.eng.scan.last_full", AgoText(ff, nowUtc)) : Loc.T("sec.eng.scan.never_full"));
            }
            else { sc.State = SecState.Warn; sc.Value = Loc.T("sec.eng.scan.never"); sc.Detail = Loc.T("sec.eng.scan.never_detail"); }
        }
        s.Items.Add(sc);

        // 4) Firewall
        var fw = new SecItem { Key = "firewall", Title = Loc.T("sec.eng.fw.title"), Glyph = "\uE968" };
        if (s.Firewall == null)
        { fw.State = SecState.Unknown; fw.Value = Loc.T("sec.eng.unreadable"); fw.Detail = Loc.T("sec.eng.fw.unreadable"); }
        else
        {
            var off = s.Firewall.Where(p => !p.Enabled).ToList();
            if (off.Count == 0)
            {
                fw.State = SecState.Ok; fw.Value = Loc.T("sec.eng.on");
                var names = s.Firewall.Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                fw.Detail = names.SetEquals(new[] { "Domain", "Private", "Public" })
                    ? Loc.T("sec.eng.fw.all_on")
                    : Loc.F("sec.eng.fw.on_for", JoinList(s.Firewall.Select(p => p.LocalName).ToList()));
            }
            else if (off.Count == s.Firewall.Count)
            { fw.State = SecState.Bad; fw.Value = Loc.T("sec.eng.off"); fw.Detail = Loc.T("sec.eng.fw.all_off"); }
            else
            { fw.State = SecState.Warn; fw.Value = Loc.T("sec.eng.fw.partly"); fw.Detail = Loc.F("sec.eng.fw.off_for", JoinList(off.Select(p => p.LocalName).ToList())); }
        }
        s.Items.Add(fw);

        // 5) Tamper protection
        var tm = new SecItem { Key = "tamper", Title = Loc.T("sec.eng.tamper.title"), Glyph = "\uE72E" };
        if (third)
        { tm.State = SecState.Info; tm.Value = Loc.T("sec.eng.not_used"); tm.Detail = Loc.T("sec.eng.tamper.third"); }
        else if (d.IsTamperProtected == true)
        { tm.State = SecState.Ok; tm.Value = Loc.T("sec.eng.on"); tm.Detail = Loc.T("sec.eng.tamper.on"); }
        else if (d.IsTamperProtected == false)
        { tm.State = SecState.Warn; tm.Value = Loc.T("sec.eng.off"); tm.Detail = Loc.T("sec.eng.tamper.off"); }
        else
        { tm.State = SecState.Unknown; tm.Value = Loc.T("sec.eng.unknown"); tm.Detail = Loc.T("sec.eng.tamper.unknown"); }
        s.Items.Add(tm);

        // 6) Recently detected threats
        var th = new SecItem { Key = "threats", Title = Loc.T("sec.eng.threats.title"), Glyph = "\uE7BA" };
        if (s.Threats == null)
        {
            th.State = third ? SecState.Info : SecState.Unknown; th.Value = third ? Loc.T("sec.eng.other_program") : Loc.T("sec.eng.unreadable");
            th.Detail = third ? Loc.F("sec.eng.threats.third", tp) : Loc.T("sec.eng.err.threats");
        }
        else
        {
            int open = s.Threats.Count(t => t.Level == SecState.Bad);
            int look = s.Threats.Count(t => t.Level == SecState.Warn);
            if (s.Threats.Count == 0) { th.State = SecState.Ok; th.Value = Loc.T("sec.eng.none"); th.Detail = Loc.T("sec.eng.threats.none"); }
            else if (open > 0) { th.State = SecState.Bad; th.Value = Loc.P("sec.eng.threats.pending", open, open); th.Detail = Loc.T("sec.eng.threats.pending_detail"); }
            else if (look > 0) { th.State = SecState.Warn; th.Value = Loc.P("sec.eng.threats.check", look, look); th.Detail = Loc.T("sec.eng.threats.check_detail"); }
            else { th.State = SecState.Ok; th.Value = Loc.P("sec.eng.threats.cleaned", s.Threats.Count, s.Threats.Count); th.Detail = Loc.T("sec.eng.threats.cleaned_detail"); }
        }
        s.Items.Add(th);

        // Overall state: the worst card decides (Unknown counts as milder than Orange)
        int Rank(SecState x) => x switch { SecState.Bad => 3, SecState.Warn => 2, SecState.Unknown => 1, _ => 0 };
        var worst = s.Items.Max(i => Rank(i.State));
        if (!d.Available && s.ThirdParty == null)
        {
            s.Overall = SecState.Unknown;
            s.OverallTitle = Loc.T("sec.eng.sum.unknown_title");
            s.OverallDetail = s.OverallCore = Loc.T("sec.eng.sum.unknown_detail");
            return;
        }
        // Card titles go into the sentence in lower case ("a, b and c")
        List<string> Titles(SecState st) => s.Items.Where(i => i.State == st).Select(i => Loc.Lower(i.Title)).ToList();
        var bad = Titles(SecState.Bad);
        var warn = Titles(SecState.Warn);
        string who = s.ProtectorName.Length > 0 ? Loc.F("sec.eng.sum.who", s.ProtectorName) : "";
        if (worst == 3)
        {
            s.Overall = SecState.Bad;
            s.OverallTitle = Loc.T("sec.eng.sum.bad_title");
            s.OverallCore = warn.Count > 0 ? Loc.F("sec.eng.sum.bad_warn", JoinList(bad), JoinList(warn)) : Loc.F("sec.eng.sum.bad", JoinList(bad));
            s.OverallDetail = s.OverallCore;
        }
        else if (worst == 2)
        {
            s.Overall = SecState.Warn;
            s.OverallTitle = warn.Count == 1 ? Loc.T("sec.eng.sum.warn_title_one") : Loc.F("sec.eng.sum.warn_title", warn.Count);
            s.OverallCore = Loc.F("sec.eng.sum.warn", JoinList(warn));
            s.OverallDetail = (s.OverallCore + " " + who).Trim();
        }
        else
        {
            s.Overall = SecState.Ok;
            s.OverallTitle = Loc.T("sec.eng.sum.ok_title");
            var unknown = Titles(SecState.Unknown);
            if (unknown.Count > 0)
            {
                s.OverallCore = Loc.F("sec.eng.sum.unreadable", JoinList(unknown));
                s.OverallDetail = (s.OverallCore + " " + who).Trim();
            }
            else
            {
                s.OverallCore = Loc.T("sec.eng.sum.all_good");
                s.OverallDetail = (who + " " + s.OverallCore).Trim();
            }
        }
    }

    // -----------------------------------------------------------------
    // MpCmdRun.exe: scanning and definition updates
    // -----------------------------------------------------------------

    /// <summary>Finds MpCmdRun.exe in the newest Defender platform folder; otherwise checks the legacy location in Program Files.</summary>
    public static string FindMpCmdRun()
        => FindMpCmdRun(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));

    /// <summary>Testable overload: the root folders are passed in.</summary>
    public static string FindMpCmdRun(string programData, string programFiles)
    {
        try
        {
            var platform = Path.Combine(programData ?? "", "Microsoft", "Windows Defender", "Platform");
            if (Directory.Exists(platform))
            {
                // Folder names look like "4.18.26110.10-0": sort by version, then by the part after the dash
                var best = Directory.EnumerateDirectories(platform)
                    .Select(dir =>
                    {
                        var name = Path.GetFileName(dir);
                        var parts = name.Split('-');
                        Version.TryParse(parts[0], out var v);
                        int.TryParse(parts.Length > 1 ? parts[1] : "0", out var suffix);
                        return (dir, v, suffix, exe: Path.Combine(dir, "MpCmdRun.exe"));
                    })
                    .Where(x => x.v != null && File.Exists(x.exe))
                    .OrderByDescending(x => x.v).ThenByDescending(x => x.suffix)
                    .FirstOrDefault();
                if (best.exe != null) return best.exe;
            }
        }
        catch { }
        try
        {
            var legacy = Path.Combine(programFiles ?? "", "Windows Defender", "MpCmdRun.exe");
            if (File.Exists(legacy)) return legacy;
        }
        catch { }
        return null;
    }

    /// <summary>MpCmdRun's exit code and output.</summary>
    public sealed class MpResult
    {
        public int ExitCode;
        public string Output = "";
        public bool Cancelled, TimedOut, NeedsAdmin, NotFound;
        public TimeSpan Elapsed;
    }

    // MpCmdRun processes currently running that WE started (so they are not orphaned when the app closes).
    static readonly HashSet<Process> _running = new();

    /// <summary>
    /// Called when the app shuts down: terminates only the MpCmdRun processes that Tidy itself started.
    /// Never touches any other process.
    /// </summary>
    public static void StopOwnScans()
    {
        Process[] list;
        lock (_running) list = _running.ToArray();
        foreach (var p in list) { try { if (!p.HasExited) p.Kill(); } catch { } }
    }

    /// <summary>Runs MpCmdRun hidden. On cancel, ONLY the MpCmdRun process we started is terminated.</summary>
    static async Task<MpResult> RunMpCmdAsync(IEnumerable<string> args, TimeSpan timeout, CancellationToken ct)
    {
        var r = new MpResult();
        var exe = FindMpCmdRun();
        if (exe == null) { r.NotFound = true; r.ExitCode = -2; return r; }
        if (ct.IsCancellationRequested) { r.Cancelled = true; r.ExitCode = -1; return r; }
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a); // .NET handles escaping of quotes and trailing backslashes
        var sb = new StringBuilder();
        var sw = Stopwatch.StartNew();
        using var p = new Process { StartInfo = psi };
        p.OutputDataReceived += (s, e) => { if (e.Data != null) lock (sb) sb.AppendLine(e.Data); };
        p.ErrorDataReceived += (s, e) => { if (e.Data != null) lock (sb) sb.AppendLine(e.Data); };
        try { p.Start(); }
        catch (Exception ex) { r.ExitCode = -3; r.Output = ex.Message; r.NeedsAdmin = IsAccessDenied(ex.Message, 0); return r; }
        lock (_running) _running.Add(p);
        try
        {
            p.BeginOutputReadLine(); p.BeginErrorReadLine();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            try { await p.WaitForExitAsync(cts.Token).ConfigureAwait(false); r.ExitCode = p.ExitCode; }
            catch (OperationCanceledException)
            {
                // only the MpCmdRun we started ourselves (a single process, not the tree)
                try { p.Kill(); } catch { }
                r.Cancelled = ct.IsCancellationRequested;
                r.TimedOut = !r.Cancelled;
                r.ExitCode = -1;
            }
        }
        finally { lock (_running) _running.Remove(p); }
        r.Elapsed = sw.Elapsed;
        lock (sb) r.Output = sb.ToString();
        // "access denied" only matters if the operation FAILED (a clean scan must not warn because of a single locked file)
        r.NeedsAdmin = r.ExitCode is not (0 or 2) && !r.Cancelled && !r.TimedOut && IsAccessDenied(r.Output, r.ExitCode);
        return r;
    }

    static bool IsAccessDenied(string text, int code)
        => code == unchecked((int)0x80070005)
           || (text ?? "").Contains("0x80070005", StringComparison.OrdinalIgnoreCase)
           || (text ?? "").Contains("access is denied", StringComparison.OrdinalIgnoreCase)
           // MpCmdRun's "access is denied" message on Turkish Windows (matching data in Strings.tr.txt, match.care.security.denied)
           || Loc.Turkish("match.care.security.denied").Any(w => (text ?? "").Contains(w, StringComparison.OrdinalIgnoreCase));

    static string Hex(int code) => "0x" + unchecked((uint)code).ToString("X8", CultureInfo.InvariantCulture);

    static string LastUsefulLine(string output)
        => output.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith("Scan starting", StringComparison.OrdinalIgnoreCase)).LastOrDefault() ?? "";

    // Tidy's own internal codes (when MpCmdRun was never started)
    const int CodeStartFailed = -3, CodeBadPath = -4, CodeInternal = -5;

    /// <summary>The Defender service is off/not running (e.g. another antivirus or group policy).</summary>
    static bool ServiceOff(MpResult r)
        => r.ExitCode == unchecked((int)0x800106BA) || (r.Output ?? "").Contains("0x800106ba", StringComparison.OrdinalIgnoreCase);

    /// <summary>Turns a scan result into a plain sentence (in the selected language).</summary>
    public static string DescribeScan(MpResult r, string what)
    {
        if (r.NotFound) return Loc.T("sec.eng.scanres.not_found");
        if (r.Cancelled) return Loc.T("sec.eng.scanres.cancelled");
        if (r.TimedOut) return Loc.T("sec.eng.scanres.timeout");
        return r.ExitCode switch
        {
            0 => Loc.F("sec.eng.scanres.clean", what),
            2 => Loc.F("sec.eng.scanres.threats", what),
            CodeBadPath => Loc.T("sec.eng.scanres.bad_path"),
            CodeStartFailed when !r.NeedsAdmin => Loc.T("sec.eng.scanres.start_failed") + " " + LastUsefulLine(r.Output),
            CodeInternal => Loc.T("sec.eng.scanres.internal") + " " + LastUsefulLine(r.Output),
            _ when r.NeedsAdmin => Loc.T("sec.eng.scanres.admin"),
            _ when ServiceOff(r) => Loc.T("sec.eng.scanres.service_off"),
            _ => Loc.F("sec.eng.scanres.failed", Hex(r.ExitCode)) + " " + LastUsefulLine(r.Output),
        };
    }

    /// <summary>Turns a definition-update result into a plain sentence (in the selected language).</summary>
    public static string DescribeUpdate(MpResult r)
    {
        if (r.NotFound) return Loc.T("sec.eng.updres.not_found");
        if (r.Cancelled) return Loc.T("sec.eng.updres.cancelled");
        if (r.TimedOut) return Loc.T("sec.eng.updres.timeout");
        if (r.ExitCode == 0) return Loc.T("sec.eng.updres.done");
        if (r.NeedsAdmin) return Loc.T("sec.eng.updres.admin");
        if (ServiceOff(r)) return Loc.T("sec.eng.updres.service_off");
        if (r.ExitCode is CodeStartFailed or CodeInternal) return Loc.T("sec.eng.updres.start_failed") + " " + LastUsefulLine(r.Output);
        var line = LastUsefulLine(r.Output);
        bool Has(string code) => Hex(r.ExitCode).Equals(code, StringComparison.OrdinalIgnoreCase) || (r.Output ?? "").Contains(code, StringComparison.OrdinalIgnoreCase);
        if (Has("0x8024402c") || Has("0x80072ee2") || Has("0x80072efd") || Has("0x80072ee7"))
            return Loc.T("sec.eng.updres.network");
        return Loc.F("sec.eng.updres.failed", Hex(r.ExitCode)) + " " + line;
    }

    /// <summary>
    /// Has Windows Defender scan a file or folder (MpCmdRun -Scan -ScanType 3 -File). Defender handles any
    /// threats it finds on its own, as usual. Returns: (0 = clean, 2 = threats found, other = error/cancelled; summary).
    /// The main window can use this for a "Scan for viruses" right-click menu item.
    /// </summary>
    public static async Task<(int exitCode, string summary)> ScanPathAsync(string path, CancellationToken ct)
    {
        var r = await ScanPathDetailedAsync(path, ct).ConfigureAwait(false);
        return (r.ExitCode, DescribeScan(r, DisplayName(path)));
    }

    /// <summary>The detailed result of ScanPathAsync (elapsed time, admin requirement…).</summary>
    public static Task<MpResult> ScanPathDetailedAsync(string path, CancellationToken ct)
    {
        string full;
        // Fully qualified (rooted) paths only: a relative path would resolve against the app's working folder and scan the wrong place.
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            return Task.FromResult(new MpResult { ExitCode = CodeBadPath, Output = "Invalid path: " + path });
        try { full = Path.GetFullPath(path); }
        catch { return Task.FromResult(new MpResult { ExitCode = CodeBadPath, Output = "Invalid path: " + path }); }
        if (!File.Exists(full) && !Directory.Exists(full))
            return Task.FromResult(new MpResult { ExitCode = CodeBadPath, Output = "Not found: " + full });
        return RunMpCmdAsync(new[] { "-Scan", "-ScanType", "3", "-File", full }, TimeSpan.FromHours(6), ct);
    }

    /// <summary>Quick scan (MpCmdRun -Scan -ScanType 1).</summary>
    public static Task<MpResult> QuickScanAsync(CancellationToken ct)
        => RunMpCmdAsync(new[] { "-Scan", "-ScanType", "1" }, TimeSpan.FromHours(2), ct);

    /// <summary>Updates virus definitions (MpCmdRun -SignatureUpdate). Defender does the network work.</summary>
    public static Task<MpResult> UpdateSignaturesAsync(CancellationToken ct)
        => RunMpCmdAsync(new[] { "-SignatureUpdate" }, TimeSpan.FromMinutes(15), ct);

    /// <summary>Short name to show the user, e.g. "the “Docs” folder", "“setup.exe”", "drive D:" (in the selected language).</summary>
    public static string DisplayName(string path)
    {
        try
        {
            var full = Path.GetFullPath(path).TrimEnd('\\');
            if (full.Length <= 2) return Loc.F("sec.eng.name.drive", full);
            var name = Path.GetFileName(full);
            return Directory.Exists(full) ? Loc.F("sec.eng.name.folder", name) : Loc.F("sec.eng.name.file", name);
        }
        catch { return Loc.T("sec.eng.name.selected"); }
    }

    /// <summary>Opens the "Windows Security" app (the user changes settings there themselves).</summary>
    public static bool OpenWindowsSecurity()
    {
        try { Process.Start(new ProcessStartInfo("windowsdefender:") { UseShellExecute = true }); return true; }
        catch { return false; }
    }

}
