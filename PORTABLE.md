# Skua — Portable / Registration-Free Build (A′)

Bu belge, Skua'yı **MSI'siz, sistem genelinde Flash kaydı olmadan ve .NET kurulumu
gerektirmeden** çalıştıran taşınabilir paket değişikliklerini açıklar.

## Ne değişti?

| Dosya | Değişiklik |
|---|---|
| `Skua.App.WPF/app.manifest` | Kayıtsız (registration-free) COM tanımı: `Flash\Flash.ocx` + `ShockwaveFlash` CLSID. `regsvr32` / MSI gerekmez. |
| `Skua.App.WPF.Follower/app.manifest` | Aynı reg-free COM tanımı (kendi Flash host'unu çalıştırır). |
| `Skua.App.WPF.Sync/app.manifest` | Aynı reg-free COM tanımı. |
| `Skua.App.WPF/Flash/Flash64.ocx`, `Flash32.ocx` | Gömülü Flash ActiveX (CleanFlash 34.0.0.376). Build sırasında doğru bitness `Flash\Flash.ocx` olarak çıktıya kopyalanır. |
| `Skua.AS3/skua/bin/skua.swf` | Resmî 1.4.5.0 MSI'ından çıkarılan derlenmiş SWF (kaynak ağacında yoktu). |
| `Skua.App.WPF/portable.txt` | Taşınabilir mod işareti. Varsa veriler `%APPDATA%\Skua` yerine `.\Data` altında tutulur. |
| `Skua.Core.Models/ClientFileSources.cs` | `SkuaDIR` artık `portable.txt` veya `SKUA_PORTABLE_DIR` ile belirlenir. |
| `Skua.Core/Utils/FlashTrustManager.cs` | Taşınabilir modda trust dosyası yazmaz (reg-free Flash'ta gerekmiyor). |
| `Skua.WPF/Flash/EoLHook.cs` | IAT hook'u varsayılan olarak **kapalı**. `SKUA_EOL_HOOK=1` ile eski Flash sürümleri için açılabilir. |
| `Skua.WPF/Flash/FlashUtil.cs` | `skua.swf` yolu `AppContext.BaseDirectory`'ye göre; hata mesajı gömülü Flash'a göre güncellendi. |
| `Skua.App.WPF/App.xaml.cs`, `Skua.Manager/App.xaml.cs` | Kullanılmayan `%APPDATA%\Skua` hedef yolu kaldırıldı. |
| `Skua.Core/Services/ClientUpdateService.cs` | Taşınabilir modda MSI/EXE çalıştırmaz; ZIP güncellemesi tercih eder. |
| `Skua.Core/ViewModels/Manager/ManagerOptionsViewModel.cs`, `Skua.Core.Models/SettingsModels.cs` | Varsayılan indirme yolu taşınabilir `Data` klasörü. |
| `Publish-Portable.ps1` | Self-contained portable paket üretir. |
| **`Skua.FlashHost/`** | Flash ActiveX'i ayrı süreçte barındıran `Skua.FlashHost.exe` (reg-free COM + named pipe). |
| **`Skua.WPF/Flash/RemoteFlashSession.cs`** | Host sürecini başlatır, named-pipe üzerinden `CallFunction` gönderir, `FlashCall` olaylarını iletir. |
| **`Skua.WPF/Flash/RemoteFlashSurface.cs`** | Host penceresini `SetParent` ile Skua arayüzüne gömer ve `AttachThreadInput` ile klavye odağını köprüler. |
| **`Skua.WPF/Flash/ProcessHardening.cs`** | Host'u Job Object (`KILL_ON_JOB_CLOSE`) içine alır ve token bütünlüğünü **Low**'a düşürür. |
| **`Skua.Core.Interfaces/Flash/IFlashHostSurface.cs`** | UI ile host yüzeyi arasındaki soyutlama. |
| **`GameContainerUserControl`** | Uzak modda WinForms panel oluşturup host penceresini içine yerleştirir. |
| **`Start-Sandbox.ps1`** | Paketi tek kullanımlık Windows Sandbox içinde çalıştırır (host klasörü salt-okunur eşlenir). |

## Paket üretme

```powershell
# x64, FFDec olmadan (daha küçük)
.\Publish-Portable.ps1 -Platform win-x64

# x64, FFDec (harita item çözümleme) dahil
.\Publish-Portable.ps1 -Platform win-x64 -IncludeFFDec

# 32-bit
.\Publish-Portable.ps1 -Platform win-x86
```

Çıktı: `dist\Skua-Portable-<arch>\`

> Not: `Publish-Portable.ps1` NuGet geri yüklemesinde `api.nuget.org` kaynağını
> açıkça kullanır. Kurumsal/offline makinede önce yerel bir NuGet kaynağı
> tanımlamanız gerekebilir.

## Faz 2 — Ayrı Flash süreci (varsayılan)

`Skua.FlashHost.exe` pakette varsa Flash **otomatik olarak ayrı süreçte** çalışır.
Ana `Skua.exe` içinde Flash ActiveX yüklenmez; yalnızca named-pipe üzerinden
konuşur. Eski davranışa dönmek için:

```powershell
$env:SKUA_FLASH_HOST = "0"
.\Skua.exe
```

Doğrulanan sonuçlar:

- `Skua.exe` sürecinde **hiç Flash modülü yok**.
- `Skua.FlashHost.exe` sürecinde `...\Flash\Flash.ocx` yüklü.
- Host penceresi `SetParent` ile Skua penceresine gömüldü (`944x540`, görünür).
- AQW oyunu host sürecinde yüklendi (host → `104.18.8.46:443` TCP bağlantısı).
- AS3→C# (`FlashCall`) ve C#→AS3 (`CallFunction`) köprüsü pipe üzerinden çalıştı.
- Ana süreç çökse/ kapansa bile host pipe kapanınca kendini kapatır.

> Not: Bu, Flash'ı **süreç düzeyinde** izole eder. Faz 3 ile birlikte host ayrıca
> Job Object içinde ve **Low integrity** token ile çalışır (aşağıya bakın).

## Faz 3 — Kısıtlanmış host (varsayılan)

Host, Flash denetimi oluşturulmadan **önce** sıkılaştırılır. `Skua.FlashHost.exe`
pipe'a bağlandıktan sonra `go` komutunu bekler; ana süreç bu arada:

1. Host'u `KILL_ON_JOB_CLOSE` + tek-süreç limitli **Job Object**'e atar
   (Skua çökse bile host kesin ölür, host'un spawn ettiği süreçler de ölür).
2. Host token'ının bütünlük düzeyini **Low** (`S-1-16-4096`) yapar.
   Böylece bir Flash RCE'si kullanıcının Medium bütünlüğündeki dosya/registry
   nesnelerine **yazamaz**.
3. Ancak ondan sonra `go` gönderilir ve ActiveX denetimi yüklenir.
4. Pipe `CurrentUserOnly` ile açılır (aynı kullanıcı dışındaki süreçler bağlanamaz).

Doğrulanan sonuçlar:

- Host token bütünlüğü: **Low (0x1000)**, Job Object: **içinde**.
- Flash yalnızca host sürecinde; Skua'da Flash modülü yok.
- Pencere gömme, oyun yükleme, AS3↔C# köprüsü düşük bütünlükte de çalışıyor.

Kaçış kapıları (gerekirse):

```powershell
$env:SKUA_FLASH_HOST = "0"            # tamamen in-process (izolasyon yok)
$env:SKUA_FLASH_HOST_INTEGRITY = "medium"  # Low integrity'yi kapat
$env:SKUA_FLASH_HOST_JOB = "0"        # Job Object'i kapat
$env:SKUA_FLASH_HOST_DEBUG = "1"      # %TEMP%\skua-flashhost.log'a tanılama yaz
```

### Klavye odağı (ayrı süreç)

Flash ayrı süreçte olduğu için `SetParent` tek başına klavyeyi oyuna vermez:
Windows'ta odak **thread başına** tutulur ve `SetFocus` yalnızca çağıran thread'in
girdi kuyruğunu etkiler. `RemoteFlashSurface`, host penceresini gömerken ana UI
thread'i ile host thread'inin girdi kuyruklarını `AttachThreadInput` ile birleştirir;
host da `WM_MOUSEACTIVATE` / `WM_SETFOCUS` ve `focus` pipe komutuyla odağı gerçek
`MacromediaFlashPlayerActiveX` penceresine taşır. Sonuç: oyun alanına tıklandığında
klavye Flash'a gider, Skua'daki bir alana tıklandığında geri döner.

> Takas: girdi kuyrukları paylaşıldığı için Flash host'u kilitlenirse ana Skua
> arayüzünün girdi işlemesi de etkilenebilir. Bu durumda `SKUA_FLASH_HOST=0` ile
> in-process moda dönülebilir.

### Low integrity'nin bedeli

- Flash `%APPDATA%\Macromedia\...` altına `.sol` **yazamaz** (Medium bütünlüğünde
  olduğu için). Oyun oturumu çalışır; yalnızca kalıcı Flash ayarları kaydedilmez.
- Low integrity **okumayı engellemez** ve **ağ erişimini kısıtlamaz**. Yani bir
  RCE hâlâ kullanıcı dosyalarını okuyup dışarı sızdırabilir. Gerçek containment
  için AppContainer / Windows Sandbox / VM gerekir.

## Faz 4 — Tam izolasyon: Windows Sandbox (isteğe bağlı)

Windows 10/11 Pro/Enterprise/Education üzerinde paketi **tek kullanımlık bir
sanal makinede** çalıştırmanın en güvenli yolu:

```powershell
.\Start-Sandbox.cmd
# Kalıcı veri (ayarlar/scriptler) için:
.\Start-Sandbox.cmd -DataFolder "D:\SkuaData"
```

Nasıl çalışır:

- Paket klasörü sandbox'a **salt-okunur** eşlenir (`C:\SkuaSource`).
- Açılışta `robocopy` ile `C:\Skua`'ya kopyalanır ve `Skua.exe` başlar.
- Sandbox penceresi kapanınca içindeki her şey (Flash dahil) yok olur.
- Pano paylaşımı kapalıdır.

Ne kazanılır:

- Flash RCE'si gerçek kullanıcı profiline **erişemez** (tek gördüğü klasör
  salt-okunur paket klasörüdür).
- `.sol`, registry, kullanıcı dosyaları vb. hiçbiri host'a yazılamaz.
- Ana makinede Flash/ActiveX kaydı gerekmez (reg-free COM zaten var).

Sınırlar:

- Windows Sandbox özelliği bir kez yönetici ile açılmalıdır; Windows Home'da yoktur.
- Ağ açıktır (AQW için). Sandbox içinden dışarı sızıntı teorik olarak mümkündür,
  ama host dosyalarına erişim yoktur.
- `-DataFolder` verilmezse ayarlar/scriptler oturum kapanınca kaybolur.
- GPU sanallaştırması (`VGpu`) açıktır; yine de performans VM'e göre düşebilir.

## Çalıştırma

```
dist\Skua-Portable-x64\Start.cmd      (Skua.Manager üzerinden)
dist\Skua-Portable-x64\Skua.exe       (doğrudan oyun istemcisi)
```

İlk çalıştırmada `Data\`, `Data\Scripts\` ve `Skua.settings.json` yanında oluşur.

## GitHub Actions ile otomatik build

`.github/workflows/portable-release.yml` şunları yapar:

- 6 saatte bir `auqw/Skua` `master` dalını kontrol eder; yeni commit varsa fork'a merge eder.
- Yeni commit yoksa ve release zaten hazırsa build'i atlar (Actions dakikası harcamaz).
- `Publish-Portable.ps1 -Platform win-x64 -IncludeFFDec` ile paketi üretir.
- Arşiv kökü doğrudan `Skua-Portable-x64/` olacak şekilde zip'ler
  (`Skua-Portable-x64.zip`), SHA-256 üretir.
- `Skua-Portable-x64.zip`, `SHA256SUMS.txt` ve `build-info.txt` dosyalarını
  `portable-latest` adlı **tek bir rolling release**'e yükler (eski asset'i ezer).
- Upstream merge'ini ancak build + release **başarılı olduktan sonra** fork'a
  push eder. Build patlarsa fork son iyi commit'te kalır ve bir sonraki tur
  yeniden dener.

İndirme adresi (bu fork):

```text
https://github.com/Seyfullahkurt9/Skua-Portable-Isolated-Flash/releases/latest/download/Skua-Portable-x64.zip
```

Kurulum: zip'i bir klasöre çıkar, `Skua-Portable-x64\Start.cmd` (Manager) veya
`Skua-Portable-x64\Skua.exe` (doğrudan istemci) çalıştır. Zip içinde `dist\`
gibi ek bir katman yoktur.

Fork: <https://github.com/Seyfullahkurt9/Skua-Portable-Isolated-Flash>

Repo private ise aynı release sayfasından GitHub oturumuyla indirilir.
Actions sekmesinden **Portable isolated build → Run workflow** ile elle de
tetiklenebilir.

Notlar:

- Upstream merge çakışırsa workflow **başarısız olur** ve son çalışan release
  korunur. Çakışmayı yerelde `git fetch upstream && git merge upstream/master`
  ile çözüp push edince yeni build tetiklenir.
- Public repoda `Flash.ocx` ve `skua.swf` herkese açık dağıtılır (lisans/ToS
  riski). Private repo bu riski azaltır ama indirme için oturum gerekir.
- Actions dakikaları: public repoda sınırsız; private repoda aylık ücretsiz kota
  vardır (6 saatlik kontrol + seyrek build bu kotaya rahat sığar).

## Doğrulanan sonuçlar (bu makinede)

- `Flash.ocx`, sistemde **kayıtlı değilken** yalnızca manifest ile yüklendi.
- Yayınlanan `Skua.exe` çalışırken yüklenen modül:
  `...\Skua-Portable-x64\Flash\Flash.ocx` (kendi klasöründen).
- Flash trust klasörü (`%APPDATA%\Macromedia\...\FlashPlayerTrust`) **oluşmadı**.
- AQW oyunu (`Game4000r10.swf`) yüklendi; AS3→C# (`FlashCall`) ve C#→AS3
  (`CallFunction`) köprüsü çift yönlü çalıştı.
- Self-contained publish (~215 MB, x64) .NET kurulumu olmadan açıldı; pencere
  başlığı `Skua - 1.4.6.0`, veriler `dist\...\Data` altında oluştu.
- `EoLHook` devre dışıyken Flash 34.0.0.376 sorunsuz çalıştı.
- Klavye odağı: oyun alanına tıklandığında odak
  `MacromediaFlashPlayerActiveX` penceresine geçti; `GetGUIThreadInfo` ile ana UI
  ve host thread'lerinin aynı odak penceresini gördüğü doğrulandı.

## Bilinen sınırlar

1. **Flash `.sol` dosyalarını yazamaz.** Low integrity host, `%APPDATA%`
   altındaki Medium bütünlüğündeki Macromedia klasörüne yazamaz. Oturum çalışır,
   kalıcı Flash ayarları kaydedilmez. Tam yönlendirme ancak ayrı Windows profili,
   AppContainer veya VM ile mümkündür.
2. **Süreç izolasyonu + kısmi containment var; tam sandbox yok.** Flash ayrı
   süreçte, Job Object içinde ve Low integrity ile çalışır. Ancak Low integrity
   okumayı/ağı kısıtlamaz; kullanıcı dosyalarını okuyup exfiltrate edebilir.
   Tam containment için `Start-Sandbox.cmd` (Windows Sandbox) kullanın; giden
   firewall kuralları yönetici gerektirdiği için taşınabilir kuruluma uygun değildir.
3. **Kullanıcı script'leri (Roslyn) ve plugin'ler (`Assembly.LoadFrom`)** kullanıcı
   yetkisiyle keyfi kod çalıştırır. Paketleme bunu sınırlamaz.
4. **FFDec / JRE** yalnızca `ScriptMap` (harita item çözümleme) için gerekir;
   `-IncludeFFDec` verilmezse bu özellik çalışmaz, uygulamanın geri kalanı çalışır.
5. **Lisans:** Depoda `LICENSE` yok. `Flash.ocx` (CleanFlash türevi) yeniden
   dağıtımı Adobe lisansı açısından hukuken gri; AQW kullanım şartları/hesap banı
   riski ayrıca değerlendirilmelidir.
6. **Klavye odağı girdi kuyruğu paylaşımına dayanır.** Ayrı süreçteki Flash'a
   klavye verebilmek için ana UI thread'i ile host thread'i `AttachThreadInput`
   ile bağlanır. Bu, iki sürecin girdi durumunu paylaşması demektir; host kilitlenirse
   ana arayüzün girdisi de etkilenebilir. `SKUA_FLASH_HOST=0` in-process moda döner.

## Sonraki fazlar

1. ~~`Skua.FlashHost.exe` + named-pipe IPC~~ ✅ tamamlandı.
2. ~~Job Object + Low integrity + `CurrentUserOnly` pipe~~ ✅ tamamlandı.
   Giden firewall yönetici gerektirdiği için taşınabilir pakette uygulanmadı.
3. ~~Windows Sandbox ile tam izolasyon (`Start-Sandbox.cmd`)~~ ✅ tamamlandı.
4. Script/plugin çalıştırmayı ayrı, kısıtlı bir sürece taşı (geniş RPC katmanı
   gerektirir; planlı).
5. AppContainer / VM profili (yönetici gerektirmeyen kurulum için) — araştırma.
