using System.Diagnostics;
using System.IO;

namespace Tidy;

/// <summary>
/// When Tidy tells you something outside the normal flow (deletions finished, a rescan finished, it went to the tray,
/// the hotkey is taken) it uses its own <see cref="Notice"/> card. Settings → Notifications turns them off.
/// </summary>
public partial class MainWindow
{
    // ---- deletions: one summary for everything deleted while the queue was busy ----
    sealed class DeleteSession
    {
        public Stopwatch Clock = Stopwatch.StartNew();
        public long Freed;
        public int Deleted, Failed;
        public bool Recycled, Permanent;
        public List<string> Problems = new();
    }

    DeleteSession _deleteSession;

    void NoteDeleteQueued(bool recycle)
    {
        _deleteSession ??= new DeleteSession();
        if (recycle) _deleteSession.Recycled = true; else _deleteSession.Permanent = true;
    }

    void NoteDeleteItem(DeleteQueue.Item item, bool ok, string error)
    {
        var s = _deleteSession ??= new DeleteSession();
        if (ok) { s.Freed += item.Size; s.Deleted++; }
        else { s.Failed++; s.Problems.Add(Loc.F("notice.problem", Path.GetFileName(item.Path.TrimEnd('\\')), error)); }
    }

    /// <summary>The queue went idle: show one card for the whole session if it is worth telling.</summary>
    void NoteDeleteIdle()
    {
        var s = _deleteSession;
        _deleteSession = null;
        if (s == null || s.Deleted + s.Failed == 0) return;
        // a quick delete while you're looking at Tidy is already visible in the list: no card for that
        bool worthIt = s.Failed > 0 || s.Clock.Elapsed.TotalSeconds >= 2.5 || !IsActive || !IsVisible;
        if (worthIt) Notify(DeleteNotice(s));
    }

    NoticeContent DeleteNotice(DeleteSession s)
    {
        string how = s.Recycled && s.Permanent ? Loc.T("notice.deleted.mixed") : s.Recycled ? Loc.T("notice.deleted.recycled") : Loc.T("notice.deleted.permanent");
        var c = new NoticeContent
        {
            Kind = s.Failed > 0 && s.Deleted == 0 ? NoticeContent.Look.Warning : NoticeContent.Look.Freed,
            Eyebrow = s.Failed > 0 ? Loc.T("notice.deleted.eyebrow.problems") : Loc.T("notice.deleted.eyebrow"),
            CountTo = s.Freed,
            FormatCount = v => Fmt.Size((long)v),
            CountLabel = Loc.T("notice.deleted.freed"),
            Sub = Loc.P("notice.deleted.sub", s.Deleted, s.Deleted, how),
            Problems = s.Problems,
            ProblemsTotal = s.Problems.Count,
            Seconds = s.Failed > 0 ? 9 : 6,
            Click = () => BringToFront(false),
        };
        c.Actions.Add((Loc.T(s.Failed > 0 ? "notice.action.show" : "notice.action.open"), true, () => BringToFront(false)));
        if (s.Recycled && s.Deleted > 0) c.Actions.Add((Loc.T("notice.action.recyclebin"), false, () => FileOps.OpenFolder("shell:RecycleBinFolder")));
        return c;
    }

    // ---- scans you started yourself (Rescan all, Rescan on a drive) ----
    void NoteScanFinished(IReadOnlyList<DriveCard> cards, TimeSpan took)
    {
        if (cards.Any(c => c.Node != null)) Notify(ScanNotice(cards, took));
    }

    NoticeContent ScanNotice(IReadOnlyList<DriveCard> cards, TimeSpan took)
    {
        cards = cards.Where(c => c.Node != null).ToList();
        long files = cards.Sum(c => (long)c.Node.Files), used = cards.Sum(c => c.Used);
        var c = new NoticeContent
        {
            Kind = NoticeContent.Look.Scanned,
            Eyebrow = Loc.T("notice.scan.eyebrow"),
            CountTo = files,
            FormatCount = v => Fmt.Count((long)v),
            CountLabel = Loc.T("notice.scan.files"),
            Sub = Loc.P("notice.scan.sub", cards.Count, cards.Count, Fmt.Size(used), took.TotalSeconds.ToString("0.0", Loc.Culture)),
            Click = () => BringToFront(false),
        };
        foreach (var d in cards) c.Bars.Add((d.Root.TrimEnd('\\'), d.Total > 0 ? (double)d.Used / d.Total : 0));
        c.Actions.Add((Loc.T("notice.action.open"), true, () => BringToFront(false)));
        c.Actions.Add((Loc.T("notice.action.search"), false, () => BringToFront(true)));
        return c;
    }

    /// <summary>A plain message card (replaces the old tray balloons).</summary>
    void NotifyMessage(string title, string text, bool warning = false) => Notify(MessageNotice(title, text, warning));

    NoticeContent MessageNotice(string title, string text, bool warning)
    {
        var c = new NoticeContent
        {
            Kind = warning ? NoticeContent.Look.Warning : NoticeContent.Look.Info,
            Eyebrow = AppPaths.Name, Title = title, Sub = text, Seconds = 8,
            Click = () => BringToFront(false),
        };
        return c;
    }

    Notice Notify(NoticeContent c) => Notice.Show(c, this, _settings.Notifications);
}
