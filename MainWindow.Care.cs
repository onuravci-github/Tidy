using System.IO;
using System.Windows;
using Tidy.Care;

namespace Tidy;

/// <summary>The "Care" tab and the main-window services offered to the tools.</summary>
public partial class MainWindow : ICareHost
{
    CareView _care;

    void ShowCareMode(string section)
    {
        SetSection("care");
        HomeView.Visibility = Visibility.Collapsed;
        MapView.Visibility = Visibility.Collapsed;
        SearchView.Visibility = Visibility.Collapsed;
        CareHostBox.Visibility = Visibility.Visible;
        if (TabCare.IsChecked != true) TabCare.IsChecked = true;
        if (_care == null) { _care = new CareView(this); CareHostBox.Child = _care; }
        _care.Show(section ?? _care.Current ?? "Cleaner");
    }

    // ---------- ICareHost ----------

    Window ICareHost.Owner => this;
    bool ICareHost.IsAdmin => FileOps.IsAdmin;

    void ICareHost.RequestAdmin(string reason)
    {
        if (FileOps.IsAdmin) return;
        if (!Dialog.Ask(this, Loc.T("maincare.admin.title"), Loc.F("maincare.admin.text", reason), Loc.T("maincare.admin.ok"), false)) return;
        if (FileOps.RestartAsAdmin(AppPaths.ArgCare + (_care?.Current ?? "Cleaner"))) ExitApp();
    }

    void ICareHost.SetStatus(string text) => Status.Text = text;

    IReadOnlyList<Node> ICareHost.DriveRoots => _drives.Where(d => d.Node != null).Select(d => d.Node).ToList();

    SearchIndex ICareHost.Index => _index;

    bool ICareHost.DrivesScanning => _drives.Any(d => d.Indexed && (d.Scanner != null || d.Node == null));

    void ICareHost.NotifyChanged(IEnumerable<string> paths)
    {
        foreach (var p in paths)
        {
            if (string.IsNullOrEmpty(p)) continue;
            MarkDirty(p.TrimEnd('\\'));                  // sync its parent folder
            if (Directory.Exists(p)) _dirty[p.TrimEnd('\\')] = 0;  // and the folder itself
        }
    }

    void ICareHost.ShowInMap(string path)
    {
        var n = FindNodeAnywhere(Scanner.NormalizeRoot(path));
        if (n != null) ShowInMap(n);
        else OpenPath(Directory.Exists(path) ? path : Path.GetDirectoryName(path));
    }
}
