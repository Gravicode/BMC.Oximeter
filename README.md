# BMC.Oximeter

Firmware oximeter (pengukur saturasi oksigen/SpO2 dan denyut nadi) berbasis **GHI Electronics SC20100** dengan **TinyCLR OS 3.0**. Hasil pengukuran ditampilkan di LCD ST7735 dan LED matrix WS2812.

> ⚠️ Ini proyek edukasi/eksperimen, **bukan alat medis**. Jangan dipakai untuk diagnosis.

## Fitur

- **Pembacaan akurat**
  - Pembacaan dengan sinyal lemah atau nilai tidak masuk akal dibuang.
  - Nilai yang tampil adalah median dari 7 detak terakhir.
  - Ada waktu pemanasan 5 detik setelah jari masuk.
  - Hasil baru ditampilkan setelah nilainya stabil.
- **Status SpO2**
  - Normal (≥95)
  - Agak rendah (91–94)
  - Rendah (86–90)
  - Sangat rendah (≤85, dengan saran mencari bantuan medis)
- **Peringatan nadi:** nadi lambat (<60) atau cepat (>100).
- **LCD 160×128**
  - Splash screen.
  - Layar idle dengan animasi riak.
  - Angka besar bergaya seven-segment yang bergulir halus.
  - Grafik gelombang denyut (plethysmogram) gaya monitor rumah sakit.
  - Hati yang berdenyut tiap detak, bar sinyal, dan banner status berwarna.
- **LED matrix 32×8**
  - Idle: teks pelangi berjalan.
  - Saat mengukur: lampu scanner dengan progress bar.
  - Hasil: SpO2 dan BPM tampil bergantian, plus hati berdenyut. Kecerahan dibatasi supaya hemat arus.
- **Deteksi sensor:** jari dimasukkan/dilepas, dan sensor terputus.
- **Hasil terakhir** tetap ditampilkan setelah jari dilepas.

## Hardware

| Komponen | Koneksi (SC20100) |
|---|---|
| Modul pulse oximeter (protokol BCI, eks Gadgeteer) | UART3, 4800 baud 8E1 |
| LCD ST7735 160×128 | SPI3 — CS `PD10`, RS `PC4`, RESET `PE15`, backlight `PE5` |
| LED matrix WS2812 32×8 (serpentine) | Data `PA8` |
| LED status (berkedip tiap detak) | `PE11` |
| Pin `PA1`, `PA2` | Di-set HIGH saat start |

## Kebutuhan

- Board SC20100 dengan firmware **TinyCLR 3.0.4.3000**, di-update lewat TinyCLR Config.
- **TinyCLR Config** terinstall. TinyFlash memakai library dari sini.
- **.NET SDK** 8 atau lebih baru. Visual Studio tidak wajib.

## Build & flash dengan TinyFlash

`tools/TinyFlash` adalah tool kecil untuk build, flash dan debug dari command line. Tool ini memakai library yang sama dengan TinyCLR Config yang terinstall (`%LOCALAPPDATA%\GHI Electronics\TinyCLR Config`):

- `GHIElectronics.TinyCLR.Debugger.dll` untuk komunikasi USB/wire protocol,
- dependency resolver dari `GHIElectronics.TinyCLR.Config.exe`,
- `GHIElectronics.TinyCLR.MetadataProcessor.exe` untuk mengubah DLL menjadi `.pe`.

```bat
:: sekali saja: build tool-nya
dotnet build tools\TinyFlash\TinyFlash.csproj -c Release
set TF=tools\TinyFlash\bin\Release\net48\TinyFlash.exe

:: build + flash + lihat output Debug.WriteLine (Ctrl+C untuk berhenti)
%TF% run
```

| Perintah | Fungsi |
|---|---|
| `ports` | Daftar board TinyCLR yang terhubung |
| `info` | Versi firmware dan assembly yang terpasang |
| `restore` | Unduh paket NuGet dari `packages.config` |
| `build` | Restore, compile, lalu hasilkan file `.pe` di `bin\Debug\pe` |
| `deploy` | Build, flash, lalu reboot (`--no-build` untuk flash `.pe` yang sudah ada) |
| `run` | `deploy` lalu langsung `monitor` |
| `monitor` | Tampilkan `Debug.WriteLine` dari board. Board yang berhenti merespons juga dilaporkan |
| `reboot [--cold]` | Restart aplikasi (`--cold` untuk reboot hardware penuh) |
| `pause` / `resume` | Hentikan atau lanjutkan aplikasi |
| `erase --yes` | Hapus aplikasi dari board |

Opsi:
- `--port:<nama>` memilih board.
- `--config:Release` memilih konfigurasi build.
- `--for:<detik>` menghentikan monitor otomatis.
- `--verbose` menampilkan output MSBuild dan MetadataProcessor.
- `--wait[:detik]` terus mencoba konek. Pakai ini kalau board tidak merespons: jalankan perintahnya, lalu tekan **RESET** di board.

Tanpa argumen project, TinyFlash otomatis mencari `.csproj` TinyCLR di folder saat ini.

Contoh output `monitor`:

```
[boot] splash done, entering main loop
[status] lcd 10 fps, matrix 20 fps, state Ready, signal 8, spo2 96, bpm 75
```

### Alternatif: Visual Studio

Buka `src\BMC.Oximeter.sln` dengan extension TinyCLR v3, restore NuGet, lalu tekan F5. Proyek ini di-upgrade langsung dari v2 dan masih memakai project type lama. Kalau Visual Studio menolak membukanya, buat proyek *TinyCLR Application* baru, lalu tambahkan file `.cs` dan `Resources\` lewat *Add → Existing Item*.

## Struktur kode

| File | Isi |
|---|---|
| `PulseOximeter.cs` | Driver UART untuk sensor: parsing frame 5 byte, deteksi jari dan sensor |
| `VitalSignsMonitor.cs` | Filter dan akurasi (median, stabilitas, pemanasan), state machine, klasifikasi |
| `LcdUi.cs` | Semua layar dan animasi LCD |
| `LedMatrix.cs`, `MatrixUi.cs` | Driver dan animasi LED matrix |
| `Program.cs` | Inisialisasi hardware, loop LCD (~10 fps) dan matrix (~20 fps), LED status |

Semua library `GHIElectronics.TinyCLR.*` dikunci di versi **3.0.4.1000**, pasangan firmware 3.0.4.3000. Versi library dan firmware harus selalu cocok.
