<p align="center"><img src="Assets/Tidy-512.png" width="128" alt="Tidy"></p>

# Tidy

**English** · [Türkçe](#türkçe)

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
- **Quick search (Alt+S)** – a small search bar you can open from anywhere; it also finds and launches installed apps.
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

## License

© 2026 Onur AVCI. All rights reserved. See [LICENSE](LICENSE). If you would like to use this software, please ask for
permission.

---

# Türkçe

[English](#tidy) · **Türkçe**

Tidy disklerini neyin doldurduğunu gösterir, herhangi bir dosyayı anında bulur ve bilgisayarını güvenle toparlamana
yardım eder. Tek bir küçük Windows uygulaması: disk haritası, bütün bilgisayarda arama kutusu (her yerden Alt+S) ve
her zaman önce soran, yaptığını geri alabilen bakım araçları.

![Ana sayfa](docs/tr-1-home.png)

## Özellikler

- **Disk haritası** – bütün sabit diskler arka planda taranır (milyonlarca dosyada bile birkaç saniye). Klasörler
  büyükten küçüğe sıralanır; istersen renkli kutu haritası yerin nereye gittiğini gösterir. Listeden doğrudan silme,
  taşıma, açma, gezginde gösterme. Silme arka planda sürer: bu sırada gezinmeye ve yeni silme komutları vermeye devam edebilirsin.
- **Anında arama** – bütün disklerde yazdıkça ada göre arama: `*.psd`, `>500mb`, `tür:video`, `in:Projeler`,
  `rapor -eski`, yazım hatasına dayanıklı eşleşme. Diskteki değişiklikler canlı izlenir.
- **Hızlı arama (Alt+S)** – her yerden açılan küçük arama çubuğu; yüklü uygulamaları da bulur ve açar.
- **Bakım araçları** – her değişiklik önce sorulur ve *Geçmiş*'e yazılır:
  - *Temizlik*: geçici dosyalar, tarayıcı önbellekleri, çökme dökümleri, güncelleme artıkları – yalnız güvenli kategoriler.
  - *Başlangıç*: Windows'la açılan program, hizmet ve görevleri gör, kapat (silinmez, her zaman geri alınır).
  - *Programlar*: program ve Mağaza uygulamalarını kaldır, geride kalan klasörlere kendin karar ver.
  - *Kopya dosyalar*: aynı fotoğraf, video, müzik ve belgeleri içeriğe göre bul.
  - *Bozuk kısayollar*: hedefi artık olmayan kısayollar.
  - *Güvenlik*: Windows Defender ve güvenlik duvarı durumu tek bakışta, istediğin dosya ya da klasörü tarat.
- **Bildirimler** – silme bitince küçük bir kart ne kadar yer açıldığını sayarak gösterir, silinemeyenleri listeler; senin
  başlattığın yeniden tarama da sonucunu bildirir. Kartlar odağı almaz; tam ekran uygulamalarda, oyunlarda ve Rahatsız
  Etmeyin açıkken sessiz kalır; Ayarlar'dan kapatılabilir.
- **English / Türkçe** – ilk açılışta Windows diline göre seçilir; Ayarlar'dan değiştirilebilir.

![Disk haritası](docs/tr-2-disk-map.png)
![Arama](docs/tr-3-search.png)
![Temizlik](docs/tr-4-cleanup.png)

*Ekran görüntüleri README için hazırlanmış örnek bir klasörü gösterir, gerçek kişisel dosyaları değil.*

## Sistem gereksinimleri

- Windows 10 ya da 11, 64 bit
- .NET 10 Masaüstü Çalışma Zamanı (yoksa kurulum dosyası indirip kurar)
- Bellek, 2 diskli ve ~8,5 milyon dosyalı bir bilgisayarda varsayılan ayarlarla ölçüldü:

  | Durum | Özel bellek | Çalışma kümesi |
  |---|---|---|
  | Tarama bittikten sonra tepside boşta | ~255–275 MB | ~35–100 MB |
  | Tarama bittikten sonra pencere açık, boşta | ~305 MB | ~340 MB |
  | Bütün diskler taranırken en yüksek | **~300 MB** (önceki sürüm: ~405 MB) | ~330 MB |

  Arama anında olsun diye dosya listesi bellekte tutulur. Ayarlar → *Bellek kullanımı* ile küçük dosyaların tek tek
  aranabilirliği bellekle takas edilebilir (her dosya tutulursa ~1,5 GB, en sıkı ayarda ~280 MB).

## Kurulum

1. Sürüm sayfasından `Tidy-0.0.3-Setup.exe` dosyasını indirip çalıştır. Yalnız senin kullanıcın için kurulur
   (`%LOCALAPPDATA%\Programs\Creaps\Tidy`), yönetici izni gerekmez.
2. Kurulum dosyası dijital olarak imzalı değil; Windows SmartScreen *"Windows bilgisayarınızı korudu"* diyebilir.
   **Ek bilgi → Yine de çalıştır**'a tıkla.
3. Kaldırmak için *Ayarlar → Uygulamalar*. Ayarlarının da silinip silinmeyeceğini sen seçersin.
4. Güncellemeler: Tidy günde bir kez GitHub'da yeni sürüm olup olmadığına bakar (Ayarlar → *Güncellemeler*, varsayılan açık) ve
   yenilikleriyle birlikte küçük bir kartta önerir. *Güncelle* yeni sürümü indirir, doğrular, kurar ve Tidy'yi yeniden açar.
   Yalnız sürüm sorgusu gönderilir, başka hiçbir şey gönderilmez.

Tidy normalde yönetici izni olmadan çalışır. **Yönetici** düğmesi, korumalı sistem klasörlerini taramak ya da bütün
kullanıcılar için olan başlangıç öğelerini değiştirmek istediğinde onu yönetici olarak yeniden açar.

## Ayarlar nerede?

- Ayarlar ve değişiklik geçmişi: `%APPDATA%\Creaps\Tidy` (`settings.json`, `changes.json`, temizlik raporları)
- Hata kaydı: `%APPDATA%\Creaps\Tidy\error.log`
- İlk açılışta önceki sürümün ayarları (`%APPDATA%\Toparla`) kopyalanır; eski klasöre dokunulmaz.
- Dosya dizini yalnız bellekte tutulur; dosyaların hakkında diske hiçbir şey yazılmaz.

## Kaynaktan derleme

Gerekenler: .NET 10 SDK; kurulum dosyası için ayrıca Creaps Installer'ın `creaps-pack.exe` aracı (`CREAPS_PACK` ile ya da
CreapsInstaller deposu bu deponun yanında dururken).

- `Build.cmd` – derler, uygulamayı `App\Tidy.exe` olarak koyar (Tidy açıkken de çalışır). Kayıt: `build.log`.
- `Package.cmd` – yayın sürümünü derleyip Creaps Installer ile `Dist\Tidy-0.0.3-Setup.exe` ve `.sha256` dosyasını üretir
  (ayarlar `Installer\manifest.json` içinde). Kayıt: `package.log`.

## Üçüncü parti bileşenler

Tidy yalnız .NET ve Windows bileşenlerini kullanır (WPF, Windows Defender'ın `MpCmdRun.exe` aracı, Görev Zamanlayıcı
ve Windows kabuğu). Kurulum programı Creaps Installer'dır.

## Lisans

© 2026 Onur AVCI. Tüm hakları saklıdır. Bkz. [LICENSE](LICENSE). Kullanmak istersen lütfen izin iste.
