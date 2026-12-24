<p align="center"><img src="Assets/Tidy-512.png" width="128" alt="Tidy"></p>

# Tidy

[English](README.md) · **Türkçe**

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
- **Hızlı arama (Alt+S)** – her yerden açılan küçük arama çubuğu; yüklü uygulamaları ve disklerindeki
  her .exe'yi de bulur ve açar. Kutunun altına 24 uygulamaya kadar sabitleyebilirsin.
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

## Mac'te Tidy

- Sürüm sayfasından `Tidy-<sürüm>-Mac-arm64.dmg` (Apple Silicon: M1 ve sonrası) ya da `Tidy-<sürüm>-Mac-x64.dmg` (Intel) dosyasını indir,
  aç ve Tidy'yi Uygulamalar'a sürükle. macOS 14 veya sonrası gerekir.
- Tidy'nin henüz ücretli Apple sertifikası yok, bu yüzden macOS ilk açılışta durdurur: **Bitti**'yi seç, sonra
  **Sistem Ayarları → Gizlilik ve Güvenlik → Yine de Aç**. macOS güncellemeden sonra yeniden sorabilir.
- Bütün klasörleri görmesi için **Gizlilik ve Güvenlik → Tam Disk Erişimi** bölümünde Tidy'ye izin ver. İzin yoksa korunan klasörler listede olmaz.
- Hızlı arama her yerden ⌃⌥S ile açılır; Ayarlar'dan kendi kısayolunu verebilirsin. Sildiğin dosyalar, başka türlü seçmezsen Çöp Sepeti'ne gider;
  temizlik araçları kalıcı silinen bir şey olduğunda bunu yazar.
- Mac'te bakım: önbellekler ve kayıtlar, eski Xcode cihaz dosyaları ve simülatörler, açılışta çalışanlar, uygulamalar (kalıntıları ve Dock simgesiyle),
  kopya dosyalar, güvenlik durumu, geçmiş.
- Ayarlar: `~/Library/Application Support/Creaps/Tidy`. Mac sürümü `Mac/` klasöründe (Avalonia, .NET 10); `Mac/package.sh` onu Mac'te paketler.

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

Mac sürümünde ayrıca .NET çalışma ortamı, Avalonia, SkiaSharp ve HarfBuzzSharp (MIT lisansı) ile Inter yazı tipi (SIL Open Font License 1.1) bulunur.

## Lisans

© 2026 Onur AVCI. Tüm hakları saklıdır. Bkz. [LICENSE](LICENSE). Kullanmak istersen lütfen izin iste.
