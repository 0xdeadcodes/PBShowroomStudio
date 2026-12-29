# PBShowroomStudio

> **Standalone .NET 8 WPF 3D Showroom Viewer, Binary `I3R2` / `I3IB` Editor, Blender `.glb` Compiler, Kitbash Prop Merger & Camera/WeaponStand Rig Editor for Point Blank (3.123 / 3.126)**

**Stack:** `.NET 8.0 Windows (WPF)` | **NuGet Dependencies:** `0 (Pure C#)` | **License:** [PBShowroomStudio Non-Commercial Source-Available License v1.0](LICENSE)

**PBShowroomStudio** adalah aplikasi desktop Windows mandiri untuk menginspeksi, mengedit, menggabungkan prop, dan membangun ulang lingkungan showroom 3D **Point Blank** (`Gui\Showroom\Background\Showroom_XX_*.i3s`) beserta rig kamera (`Camera_*.I3S`) dan `Weapon_Stand.i3s` dari `Pack\UI_Showroom_V12.i3Pack` tanpa dependensi NuGet eksternal.

---

## Fitur Utama

### 1. Codec Biner `I3R2` & `I3IB` (SHA-256 Round-Trip)
* **Lossless `I3R2` Reader / Writer (`Core/I3R2ShowroomDocument.cs`):**
  * Mempertahankan objek yang tidak diubah (termasuk partikel `i3Particle`, `i3Animation`, dan `i3KeyframeTable`) serta selisih panjang direktori Zepetto (`DirectorySizeDelta` untuk `*MapBindAttr` dan `i3Transform2`).
  * Terverifikasi **14 / 14 showroom resmi** lulus SHA-256 byte-exact round-trip.
* **Dekripsi Indeks `IIA2` & Ekstraktor `.i3Pack` (`Core/Pfn3Cipher.cs`):**
  * Mendekripsi buffer indeks segitiga `IIA2` (`mask16` grup 1..3 sesuai `PointBlank.exe 0x00447190`) memakai `i3pack_keys.bin` sehingga mesh showroom dirender akurat tanpa distorsi.
  * Membaca arsip `PFN3` (`UI_Showroom_V12.i3Pack`) langsung di C# tanpa skrip eksternal.
* **Codec Tekstur `I3IB` Penuh (`Core/I3TextureCodec.cs`):**
  * Decoder untuk 6 format showroom Point Blank: `DXT1` (`0xA0000681` / `0x80000680`), `DXT3` (`0xA0000602`), `DXT5` (`0xA0000604` / `0xA0000605`), dan `BGRA32` (`0x20000406`).
  * Encoder PNG/JPG/BMP ke `I3IB` (DXT1, DXT5, atau BGRA32) dengan auto-deteksi transparansi alpha dan generator mipmap box-filter, termasuk penggantian environment reflection map (`*_Ref.i3i`).

### 2. Viewport 3D + 6 Kamera Asli PB & UI Safe-Zone
* **6 Preset Kamera Exact (`Rendering/ShowroomViewport3D.cs`):** Memuat posisi dan orientasi asli dari `UI_Showroom_V12.i3Pack` (`Lobby`, `Lobby Zoom`, `Shop`, `Shop Zoom`, `Clan`, `Clan Zoom`, `FOV 52.6°`) lengkap dengan transisi kamera halus dan `Free Orbit`.
* **Alat Komposisi Panggung:** Overlay referensi karakter `1.75 m` di origin `(0, 0, 0)`, `Floor Grid`, toggle `2-Sided`, **PB UI Safe-Zone** (area menu atas, panel kiri/kanan, dan chat bar bawah), serta 3 mode render (`Textured`, `Diffuse Flat`, `Shaded Clay`).
* **Shortcut Keyboard:** `1`-`6` (preset kamera PB), `0` (Free Orbit), `R` (Reset kamera), `Ctrl+S` (Simpan `.i3s`), `Esc` (tutup notifikasi).

### 3. Library Manager, Material, Scene Graph & Validator
* **Showroom Library (`Core/ShowroomLibraryService.cs`):** Auto-scan `Gui\Showroom\Background\`, deteksi pairing `*_Ref.i3i`, alokasi slot bebas otomatis (`#18..#99`), pembersih file duplikat ganda `.i3s.i3s`, serta deploy uji non-destruktif **`Uji via Custom\`** (`Custom\Gui\Showroom\Background\` untuk `ClientProxy`).
* **Editor Material & UV Scroll:** Mengubah `i3MaterialAttr` (Diffuse/Emissive/Ambient RGBA + Shininess), flag `Lighting`, `Alpha Test`, `Alpha Blend`, `Additive Glow`, serta kecepatan gulir tekstur `i3TextureMatrixAttr` (`TEX3` U/V).
* **Scene Graph & Validator:** Toggle visibilitas node, ubah translasi `i3MatrixObject`, validasi kompatibilitas engine Point Blank (batas `uint16` `65.535` vertex per `VA30`, dimensi tekstur power-of-two, ukuran file, pola nama `Showroom_XX_Nama.i3s`), dan uji SHA-256 round-trip langsung dari UI.

### 4. Blender Live Bridge (`:9876`) & Compiler `.glb -> .i3s`
* **Jembatan Live Blender (`Core/ShowroomBlenderBridge.cs`):**
  * `Ping :9876` ke addon socket Blender.
  * **Template PB 1-Klik:** Membuat koleksi stage (`01_Static_Opaque`, `02_Alpha_Transparent`, `03_Emissive_Neon`, `04_PB_References`), lantai `Z=0`, dummy karakter `1.75 m`, dan 6 kamera PB (`FOV 52.6°`).
  * **Kirim & Tarik:** Mengekspor showroom aktif ke Blender (OBJ + MTL + PNG) atau menarik panggung buatan sendiri di Blender dan langsung meng-compile-nya ke `.i3s`.
* **Compiler Offline `.glb -> I3R2` (`Core/I3R2ShowroomCompiler.cs`):** Mengonversi glTF 2.0 Binary (`.glb`) ke PB Z-Up + root matrix `(-1,0,0 / 0,0,1 / 0,1,0)`, auto-split mesh `> 60.000` vertex agar aman di bawah batas `IIA2` 16-bit (`mask16 = 0`), serta auto-encode tekstur tertanam menjadi `I3IB` power-of-two (`512` / `1024` / `2048 px`).

### 5. Kitbash Prop Merger & Camera / WeaponStand Rig Editor
* **Kitbash Prop Merger (`Core/ShowroomKitbashMerger.cs`):** Mengambil subtree prop (`i3Transform` / `i3AttrSet` / `i3Geometry`) beserta seluruh tekstur, material, `VA30`, dan `IIA2` dari showroom donor lalu menggabungkannya ke showroom target dengan remap `ObjectId` dan transform penempatan (`Offset X/Y/Z`, `Rot Z`, `Scale`).
* **Camera & WeaponStand Rig Editor (`Core/ShowroomRigEditor.cs`):** Membaca dan mengedit 19 file `Camera_*.I3S` (`FOV`, durasi transisi, keyframe `Start`/`End` dengan tombol ambil langsung dari viewport + pratinjau animasi) dan `Weapon_Stand.i3s` (`Dummy_Right` & `Dummy_Left` beserta marker 3D di viewport), lalu menyimpan override non-destruktif ke `Custom\Gui\Showroom\`.

---

## Struktur Proyek

```text
PBShowroomStudio/
├── App.xaml                              # Resource dan tema gelap studio WPF
├── App.xaml.cs                           # Entry point WPF
├── PBShowroomStudio.csproj               # Proyek .NET 8.0 Windows WPF (0 NuGet eksternal)
├── .gitignore
├── LICENSE                               # Lisensi non-komersial v1.0
├── README.md
├── Core/
│   ├── I3R2ShowroomCompiler.cs           # Compiler glTF 2.0 Binary (.glb) -> I3R2 (.i3s)
│   ├── I3R2ShowroomDocument.cs           # Codec biner I3R2 lossless, scene graph, validator, SHA-256 RT
│   ├── I3TextureCodec.cs                 # Codec I3IB penuh (decode & encode DXT1/DXT3/DXT5/BGRA32)
│   ├── Pfn3Cipher.cs                     # Dekripsi IIA2 dan ekstraktor arsip PFN3 (.i3Pack)
│   ├── ShowroomBlenderBridge.cs          # Klien TCP JSON Blender Live (:9876) & template 6 kamera PB
│   ├── ShowroomKitbashMerger.cs          # Penggabung prop antar showroom dengan remap ObjectId
│   ├── ShowroomLibraryService.cs         # Scanner Gui\Showroom\Background, slot allocator, Custom\ deploy
│   └── ShowroomRigEditor.cs              # Editor Camera_*.I3S & Weapon_Stand.i3s dari UI_Showroom_V12
├── Rendering/
│   └── ShowroomViewport3D.cs             # Viewport 3D WPF, 6 kamera PB, overlay Char 1.75m & marker stand
└── UI/
    ├── MainWindow.xaml                   # Layout 3-kolom (Library, 3D Viewport, 7 Tab dalam 2 baris)
    └── MainWindow.xaml.cs                # Handler seluruh 7 tab (Textures, Materials, Scene, Validator, Blender, Kitbash, Cam & Stand)
```

---

## Persyaratan & Cara Build

* **OS:** Windows 10 / Windows 11 (x64)
* **SDK:** [.NET 8.0 SDK](https://dotnet.microsoft.com/) (`net8.0-windows`)
* **Opsional (untuk aset klien & fitur penuh):**
  * Folder klien Point Blank berisi `Gui\Showroom\Background\Showroom_*.i3s` dan `Pack\UI_Showroom_V12.i3Pack`.
  * File `i3pack_keys.bin` (12.288 byte) di `Resources\i3pack_keys.bin` atau `D:\PointBlank Lotus\Tools\I3PackStringTool\Resources\i3pack_keys.bin` untuk dekripsi indeks `IIA2` dan ekstraksi `UI_Showroom_V12.i3Pack`.
  * `ClientProxy` (`dinput8.dll`) dengan `[AssetRedirect]` aktif untuk menguji hasil dari folder `Custom\Gui\Showroom\` secara non-destruktif.
  * Addon socket Blender aktif di `127.0.0.1:9876` untuk fitur Live Bridge.

```bash
git clone <url-repo-PBShowroomStudio>
cd PBShowroomStudio
dotnet build -c Release
```

Output executable:

```text
bin/Release/net8.0-windows/PBShowroomStudio.exe
```

---

## Catatan Teknis

* **Backup Otomatis:** Penyimpanan `.i3s`, `*_Ref.i3i`, dan override rig di `Custom\Gui\Showroom\` selalu membuat salinan `.bak` jika file target sudah ada.
* **Custom Showroom tanpa Enkripsi Indeks:** Compiler `.glb -> .i3s` menulis `IIA2` dengan `mask16 = 0` sehingga klien Point Blank memuat buffer indeks `uint16` secara langsung tanpa memerlukan enkripsi tambahan.

---

## Kredit & Disclaimer

* **Repository:** `PBShowroomStudio` (`0xdeadcodes`)
* **Ekosistem Terkait:** `PBAnimInspect-Studio` dan `PBEmote-CustomTools` (`0xdeadcodes`).
* **Disclaimer:** *Point Blank* dan *i3Engine* adalah merek dagang milik Zepetto Co. Repository ini tidak menyertakan file aset berhak cipta milik game.
