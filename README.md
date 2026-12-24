<p align="center"><img src="Assets/Tidy-512.png" width="128" alt="Tidy"></p>

# Tidy

**English** · [Türkçe](README.tr.md)

Tidy shows what is filling up your disks, finds any file in an instant, and helps you clean up your PC safely.
It is a single small Windows app: a disk map, a whole-computer search box (Alt+S from anywhere) and a set of careful
maintenance tools that always ask first and can undo what they change.

![Home](docs/en-1-home.png)

## Features

- **Disk map** – every fixed disk is scanned in the background (a few seconds even for millions of files). Folders are
  listed largest first; an optional colored box map shows where the space goes. Delete, move, open or reveal files
  right from the list. Deleting runs in the background: you can keep browsing and queue more deletions while it works.
- **Instant search** – search all disks by name as you type: `*.psd`, `>500mb`, `type:video`, `in:Projects`,
  `report -old`, typo-tolerant matching. Changes on disk are picked up live.
- **Quick search (Alt+S)** – a small search bar you can open from anywhere; it also finds and launches installed apps and
  any .exe on your disks. Pin up to 24 apps under the box.
- **Care tools** – every change is asked first and recorded in *History*:
  - *Cleanup*: temporary files, browser caches, crash dumps, update leftovers – only safe categories.
  - *Startup*: see and switch off programs, services and tasks that start with Windows (never deleted, always undoable).
  - *Programs*: uninstall programs and Store apps, then review leftover folders yourself.
  - *Duplicates*: find identical photos, videos, music and documents by content.
  - *Broken shortcuts*: shortcuts whose target no longer exists.
  - *Security*: Windows Defender and firewall status at a glance, scan any file or folder.
- **Notifications** – when deletions finish, a small card counts up how much space was freed and lists anything that
  couldn't be deleted; a rescan you started reports its results too. Cards never take focus, stay quiet during
  full-screen apps, games and Do Not Disturb, and can be turned off in Settings.
- **English / Türkçe** – picked from your Windows language on first start; change it in Settings.

![Disk map](docs/en-2-disk-map.png)
![Search](docs/en-3-search.png)
![Quick search](docs/en-4-quick-search.png)
![Cleanup](docs/en-5-cleanup.png)
![Security](docs/en-6-security.png)

*Screenshots show a sample folder made for the README, not real personal files.*

## System requirements

- Windows 10 or 11, 64-bit
- .NET 10 Desktop Runtime (the installer downloads and installs it if it is missing)
- Memory, measured on a PC with 2 disks and ~8.5 million files (default settings):

  | State | Private memory | Working set |
  |---|---|---|
  | Idle in the tray, after scanning | ~255–275 MB | ~35–100 MB |
  | Window open, idle, after scanning | ~305 MB | ~340 MB |
  | Peak while scanning all disks | **~300 MB** (earlier version: ~405 MB) | ~330 MB |

  The file list stays in memory so search is instant. Settings → *Memory use* trades search coverage of tiny files
  for memory (from ~1.5 GB when every file is kept to ~280 MB).

## Installation

1. Download `Tidy-0.0.3-Setup.exe` from the release page and run it. It installs for your user only
   (`%LOCALAPPDATA%\Programs\Creaps\Tidy`), no administrator rights needed.
2. The installer is not code-signed, so Windows SmartScreen may show *"Windows protected your PC"*.
   Click **More info → Run anyway**.
3. Uninstall from *Settings → Apps*. You choose whether your settings should be deleted too.
4. Updates: Tidy checks GitHub for a new version once a day (Settings → *Updates*, on by default) and offers it in a
   small card with the release notes. *Update* downloads, verifies and installs it, then opens Tidy again.
   Only the version check request is sent; nothing else.

Tidy runs normally without administrator rights. The **Admin** button restarts it elevated when you want protected
system folders scanned or system-wide startup items changed.

## Tidy on a Mac

- Download `Tidy-<version>-Mac-arm64.dmg` (Apple Silicon: M1 and later) or `Tidy-<version>-Mac-x64.dmg` (Intel) from the release page,
  open it and drag Tidy to Applications. Needs macOS 14 or later.
- Tidy has no paid Apple certificate yet, so macOS stops it the first time: choose **Done**, then
  **System Settings → Privacy & Security → Open Anyway**. macOS may ask again after an update.
- To see every folder, allow Tidy under **Privacy & Security → Full Disk Access**. Without it, protected folders are left out.
- Quick search opens with ⌃⌥S from anywhere; set your own shortcut in Settings. Deleted files go to the Trash unless you choose otherwise;
  cleanup tools say so when something is removed for good.
- Care on a Mac: caches and logs, old Xcode device files and simulators, startup items, apps with their leftovers and Dock icon,
  duplicate files, security status, history.
- Settings: `~/Library/Application Support/Creaps/Tidy`. The Mac version is in `Mac/` (Avalonia, .NET 10); `Mac/package.sh` builds it on a Mac.

## Where settings are stored

- Settings and change history: `%APPDATA%\Creaps\Tidy` (`settings.json`, `changes.json`, cleanup reports)
- Error log: `%APPDATA%\Creaps\Tidy\error.log`
- On first start, settings of the earlier version (`%APPDATA%\Toparla`) are copied over; the old folder is left untouched.
- The file index is kept in memory only; nothing about your files is written to disk.

## Building from source

Requirements: .NET 10 SDK; for the installer also `creaps-pack.exe` from the Creaps Installer (set `CREAPS_PACK`, or keep the
CreapsInstaller repo next to this one).

- `Build.cmd` – builds and puts the app into `App\Tidy.exe` (works while Tidy is running). Log: `build.log`.
- `Package.cmd` – builds a release and creates `Dist\Tidy-0.0.3-Setup.exe` and its `.sha256` with the Creaps Installer
  (settings in `Installer\manifest.json`). Log: `package.log`.

Or by hand: `dotnet build Tidy.csproj -c Release`.

## Third-party components

Tidy uses only .NET and Windows components (WPF, Windows Defender's `MpCmdRun.exe`, Windows Task Scheduler and
the shell). The installer is the Creaps Installer.

The Mac version also contains the .NET runtime, Avalonia, SkiaSharp and HarfBuzzSharp (MIT licence) and the font Inter (SIL Open Font License 1.1).

## License

© 2026 Onur AVCI. All rights reserved. See [LICENSE](LICENSE). If you would like to use this software, please ask for
permission.
