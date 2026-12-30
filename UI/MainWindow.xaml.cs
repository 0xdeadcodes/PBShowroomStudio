using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using PBShowroomStudio.Core;
using PBShowroomStudio.Rendering;

namespace PBShowroomStudio.UI;

public partial class MainWindow : Window
{
    private sealed class TextureListVm
    {
        public uint ObjectId { get; init; }
        public string Title { get; init; } = string.Empty;
        public string Detail { get; init; } = string.Empty;
        public ShowroomTextureEntry Entry { get; init; } = null!;
    }

    private sealed class MaterialListVm
    {
        public string Title { get; init; } = string.Empty;
        public string Detail { get; init; } = string.Empty;
        public ShowroomMaterialEntry Entry { get; init; } = null!;
    }

    private sealed class SceneNodeVm
    {
        public uint ObjectId { get; init; }
        public string Label { get; init; } = string.Empty;
        public Brush Brush { get; init; } = Brushes.LightGray;
        public ShowroomSceneNode Node { get; init; } = null!;
    }

    private sealed class ValidationVm
    {
        public string Header { get; init; } = string.Empty;
        public string Message { get; init; } = string.Empty;
        public Brush Brush { get; init; } = Brushes.LightGray;
    }

    private readonly ShowroomViewport3D _viewport;
    private readonly string _backgroundDir = ShowroomLibraryService.DefaultBackgroundDir;

    private List<ShowroomLibraryEntry> _library = new();
    private ShowroomLibraryEntry? _selectedLibEntry;
    private I3R2ShowroomDocument? _doc;
    private ShowroomTextureEntry? _selectedTexture;
    private ShowroomMaterialEntry? _selectedMaterial;
    private ShowroomSceneNode? _selectedNode;

    // Tab 5: Kitbash Prop Merger state
    private I3R2ShowroomDocument? _donorDoc;
    private List<KitbashDonorProp> _donorPropsAll = new();
    private KitbashDonorProp? _selectedDonorProp;

    // Tab 6: Camera & Weapon Stand Rig Editor state
    private List<ShowroomRigCatalogEntry> _rigCatalog = new();
    private CameraRigDocument? _activeRig;
    private TransformSequenceTrack? _activeRigTrack;
    private Quaternion _rigStartRotZUp = Quaternion.Identity;
    private Quaternion _rigEndRotZUp = Quaternion.Identity;

    private bool _suppressUi;
    private bool _dirty;

    public MainWindow()
    {
        InitializeComponent();

        _viewport = new ShowroomViewport3D(MainViewport);
        _viewport.AttachInputHandlers(ViewportHost);
        _viewport.CameraChanged += msg => TxtHudCamera.Text = msg;

        Loaded += async (_, _) =>
        {
            RefreshLibrary();
            RefreshRigCatalog();
            string[] cliArgs = Environment.GetCommandLineArgs();
            string? openPath = null;
            string? captureDir = null;
            for (int a = 1; a < cliArgs.Length; a++)
            {
                if (cliArgs[a].Equals("--open", StringComparison.OrdinalIgnoreCase) && a + 1 < cliArgs.Length)
                    openPath = cliArgs[++a];
                else if (cliArgs[a].Equals("--capture-dir", StringComparison.OrdinalIgnoreCase) && a + 1 < cliArgs.Length)
                    captureDir = cliArgs[++a];
            }

            if (!string.IsNullOrWhiteSpace(openPath) && File.Exists(openPath))
            {
                int idx = _library.FindIndex(x => x.FullPath.Equals(openPath, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0) LstShowrooms.SelectedIndex = idx;
                else LoadShowroomFileAsync(openPath);
            }
            else
            {
                // Load Showroom_16_2026PBIC by default if present, else first entry
                int idx = _library.FindIndex(x => x.FileName.Contains("2026PBIC", StringComparison.OrdinalIgnoreCase));
                if (idx < 0 && _library.Count > 0) idx = 0;
                if (idx >= 0) LstShowrooms.SelectedIndex = idx;
            }

            if (!string.IsNullOrWhiteSpace(captureDir))
            {
                // Wait for async LoadShowroomFileAsync to complete before rendering camera snapshots
                for (int w = 0; w < 120 && (_doc == null || !IsEnabled); w++)
                    await Task.Delay(50);
                await Task.Delay(350);

                Directory.CreateDirectory(captureDir);
                _viewport.ShowFloorGrid = false;
                _viewport.UpdateOverlays();
                var presets = new (PbCameraPreset Preset, string Name)[]
                {
                    (PbCameraPreset.Lobby, "studio_cam_Lobby.png"),
                    (PbCameraPreset.LobbyZoom, "studio_cam_LobbyZoom.png"),
                    (PbCameraPreset.Shop, "studio_cam_Shop.png"),
                    (PbCameraPreset.Clan, "studio_cam_Clan.png"),
                };
                foreach (var (preset, fname) in presets)
                {
                    _viewport.ApplyCameraPreset(preset, animate: false);
                    _viewport.RefreshScene();
                    await Task.Delay(360);
                    RenderViewportToPng(Path.Combine(captureDir, fname));
                }
                _viewport.ApplyCameraPreset(PbCameraPreset.Lobby, animate: false);
                _viewport.RefreshScene();
            }
        };
    }

    private void RenderViewportToPng(string outPath)
    {
        ViewportHost.UpdateLayout();
        int w = Math.Max(640, (int)Math.Round(ViewportHost.ActualWidth));
        int h = Math.Max(360, (int)Math.Round(ViewportHost.ActualHeight));
        // Render via VisualBrush into (0,0,w,h) so Grid.Row="2" VisualOffset (68px top strip) is completely eliminated!
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            var vb = new VisualBrush(ViewportHost) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top };
            dc.DrawRectangle(vb, null, new Rect(0, 0, w, h));
        }
        var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
        enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
        using var fs = File.Create(outPath);
        enc.Save(fs);
    }

    // -----------------------------------------------------------------------
    // Showroom Library
    // -----------------------------------------------------------------------
    private void RefreshLibrary()
    {
        _library = ShowroomLibraryService.ScanLibrary(_backgroundDir);
        var dupes = ShowroomLibraryService.FindDuplicateDoubleExtFiles(_backgroundDir);

        if (dupes.Count > 0)
        {
            long bytes = dupes.Sum(f => new FileInfo(f).Length);
            TxtDuplicatesNotice.Text = $"Terdeteksi {dupes.Count} file duplikat .i3s.i3s ({bytes / 1048576.0:0.0} MB). Gunakan tombol 'Hapus .i3s.i3s' untuk membersihkan.";
            BannerDuplicates.Visibility = Visibility.Visible;
            BtnCleanDupes.IsEnabled = true;
        }
        else
        {
            BannerDuplicates.Visibility = Visibility.Collapsed;
            BtnCleanDupes.IsEnabled = false;
        }

        _suppressUi = true;
        var prevDonor = CmbDonorShowroom.SelectedItem as ShowroomLibraryEntry;
        CmbDonorShowroom.ItemsSource = _library;
        if (prevDonor != null)
        {
            CmbDonorShowroom.SelectedItem = _library.FirstOrDefault(x => x.FullPath.Equals(prevDonor.FullPath, StringComparison.OrdinalIgnoreCase));
        }
        _suppressUi = false;

        ApplyLibraryFilter();
    }

    private void ApplyLibraryFilter()
    {
        _suppressUi = true;
        string q = TxtSearchLib.Text?.Trim() ?? string.Empty;
        TxtSearchPlaceholder.Visibility = q.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

        var filtered = _library
            .Where(e => q.Length == 0 ||
                        e.FileName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                        e.ThemeName.Contains(q, StringComparison.OrdinalIgnoreCase))
            .ToList();

        LstShowrooms.ItemsSource = filtered;
        TxtLibraryTitle.Text = $"Showroom Library ({_library.Count})";
        TxtEmptyLibrary.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        if (_selectedLibEntry != null)
        {
            var match = filtered.FirstOrDefault(e => e.FullPath.Equals(_selectedLibEntry.FullPath, StringComparison.OrdinalIgnoreCase));
            if (match != null) LstShowrooms.SelectedItem = match;
        }
        _suppressUi = false;
    }

    private async void LoadShowroomFileAsync(string path, ShowroomLibraryEntry? libEntry = null)
    {
        ShowViewportNotice($"Memuat {Path.GetFileName(path)}...");
        IsEnabled = false;
        try
        {
            var loaded = await Task.Run(() => I3R2ShowroomDocument.Load(path));
            _doc = loaded;
            _selectedLibEntry = libEntry;
            _dirty = false;

            _viewport.LoadDocument(_doc, resetCamera: true);
            HighlightCameraButton(PbCameraPreset.Lobby);
            UpdateHeaderAndHud();
            PopulateTexturesTab();
            PopulateMaterialsTab();
            PopulateSceneTab();
            UpdateRefTextureStatus();
            HideViewportNotice();
        }
        catch (Exception ex)
        {
            _doc = null;
            ShowViewportNotice($"Gagal memuat .i3s: {ex.Message}");
        }
        finally
        {
            IsEnabled = true;
        }
    }

    private void UpdateHeaderAndHud()
    {
        if (_doc == null)
        {
            TxtHeaderPath.Text = "Belum ada showroom dimuat";
            TxtHudTitle.Text = "Pilih showroom di kiri";
            TxtHudStats.Text = "Tris: 0 | Verts: 0 | Tex: 0";
            return;
        }

        string mark = _dirty ? " *" : string.Empty;
        TxtHeaderPath.Text = $"{_doc.SourcePath}{mark}  ({_doc.Objects.Count} objek, {_doc.TotalTriangles:N0} tris)";
        TxtHudTitle.Text = Path.GetFileName(_doc.SourcePath);
        TxtHudStats.Text = $"Tris: {_doc.TotalTriangles:N0} | Verts: {_doc.TotalVertices:N0} | Tex: {_doc.Textures.Count} | Partikel: {_doc.ParticleCount}";
    }

    private void MarkDirty()
    {
        if (!_dirty)
        {
            _dirty = true;
            UpdateHeaderAndHud();
        }
    }

    private void ShowViewportNotice(string text)
    {
        TxtViewportNotice.Text = text;
        ViewportNotice.Visibility = Visibility.Visible;
    }

    private void HideViewportNotice() => ViewportNotice.Visibility = Visibility.Collapsed;

    // -----------------------------------------------------------------------
    // Populate Right Tabs
    // -----------------------------------------------------------------------
    private void PopulateTexturesTab()
    {
        LstTextures.Items.Clear();
        _selectedTexture = null;
        ImgTexPreview.Source = null;
        TxtTexPreviewInfo.Visibility = Visibility.Visible;

        if (_doc == null)
        {
            TxtTexHeader.Text = "Embedded I3IB Textures (0)";
            return;
        }

        TxtTexHeader.Text = $"Embedded I3IB Textures ({_doc.Textures.Count})";
        for (int i = 0; i < _doc.Textures.Count; i++)
        {
            var t = _doc.Textures[i];
            string detail = t.IsExternal
                ? $"EXT (sz=0) | oid=0x{t.ObjectId:X}"
                : t.Info != null
                    ? $"{t.Info.Width}x{t.Info.Height} | {t.Info.FormatLabel} | {t.Info.MipCount} mip | {t.PayloadBytes / 1024.0:0.0} KB"
                    : $"RAW | {t.PayloadBytes:N0} B";
            LstTextures.Items.Add(new TextureListVm
            {
                ObjectId = t.ObjectId,
                Title = $"[{i:00}] {t.DisplayName}",
                Detail = detail,
                Entry = t
            });
        }
        if (LstTextures.Items.Count > 0) LstTextures.SelectedIndex = 0;
    }

    private void UpdateRefTextureStatus()
    {
        string refPath = GetActiveRefTexturePath();
        if (File.Exists(refPath))
        {
            var info = I3TextureCodec.ReadHeader(File.ReadAllBytes(refPath));
            TxtRefStatus.Text = info != null
                ? $"_Ref.i3i: {info.Width}x{info.Height} {info.FormatLabel}"
                : $"_Ref.i3i: {Path.GetFileName(refPath)}";
        }
        else
        {
            TxtRefStatus.Text = "_Ref.i3i: Belum ada (opsional)";
        }
    }

    private string GetActiveRefTexturePath()
    {
        if (_selectedLibEntry != null && !string.IsNullOrEmpty(_selectedLibEntry.RefTexturePath))
            return _selectedLibEntry.RefTexturePath;
        if (_doc == null || string.IsNullOrEmpty(_doc.SourcePath)) return string.Empty;
        string dir = Path.GetDirectoryName(_doc.SourcePath) ?? _backgroundDir;
        string stem = Path.GetFileNameWithoutExtension(_doc.SourcePath);
        return Path.Combine(dir, stem + "_Ref.i3i");
    }

    private void PopulateMaterialsTab()
    {
        LstMaterials.Items.Clear();
        _selectedMaterial = null;

        if (_doc == null)
        {
            TxtMatHeader.Text = "Material & AttrSet (0)";
            return;
        }

        TxtMatHeader.Text = $"Material & AttrSet ({_doc.Materials.Count})";
        foreach (var m in _doc.Materials)
        {
            var tags = new List<string>();
            if (m.DiffuseTexId != 0) tags.Add($"Tex:0x{m.DiffuseTexId:X}");
            if (m.LightmapTexId != 0) tags.Add("LM");
            if (m.EmissiveTexId != 0) tags.Add("EMIS");
            if (m.BlendEnableId != 0 && _doc.ReadBoolAttr(m.BlendEnableId))
                tags.Add(_doc.ReadBlendIsAdditive(m.BlendModeId) ? "ADD" : "BLEND");
            if (m.TextureMatrixId != 0) tags.Add("UV-SCROLL");

            LstMaterials.Items.Add(new MaterialListVm
            {
                Title = m.AttrSetName,
                Detail = $"{m.GeometryCount} mesh | {string.Join(" | ", tags)}",
                Entry = m
            });
        }
        if (LstMaterials.Items.Count > 0) LstMaterials.SelectedIndex = 0;
    }

    private void PopulateSceneTab()
    {
        LstSceneNodes.Items.Clear();
        _selectedNode = null;

        if (_doc == null)
        {
            TxtSceneHeader.Text = "Scene Graph (0 nodes)";
            return;
        }

        TxtSceneHeader.Text = $"Scene Graph ({_doc.SceneNodes.Count} nodes)";
        var tfBrush = new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8));
        var asBrush = new SolidColorBrush(Color.FromRgb(0x34, 0xD3, 0x99));
        var gmBrush = new SolidColorBrush(Color.FromRgb(0xE2, 0xE8, 0xF0));
        var dimBrush = new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8B));

        foreach (var n in _doc.SceneNodes)
        {
            string indent = new string(' ', Math.Min(n.Depth, 8) * 2);
            string tag = n.ClassName switch
            {
                "i3Transform" => "[TF]",
                "i3AttrSet" => "[AS]",
                "i3Geometry" => "[GM]",
                _ => "[ND]"
            };
            string vis = n.IsVisible ? "" : " (hidden)";
            string name = string.IsNullOrEmpty(n.Name) ? $"0x{n.ObjectId:X}" : n.Name;
            Brush br = !n.IsVisible ? dimBrush : n.ClassName switch
            {
                "i3Transform" => tfBrush,
                "i3AttrSet" => asBrush,
                _ => gmBrush
            };
            LstSceneNodes.Items.Add(new SceneNodeVm
            {
                ObjectId = n.ObjectId,
                Label = $"{indent}{tag} {name}{vis}",
                Brush = br,
                Node = n
            });
        }
    }

    // -----------------------------------------------------------------------
    // UI Events: Header & Library
    // -----------------------------------------------------------------------
    private void BtnRefreshLib_Click(object sender, RoutedEventArgs e) => RefreshLibrary();

    private void TxtSearchLib_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_suppressUi) ApplyLibraryFilter();
    }

    private void LstShowrooms_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUi || LstShowrooms.SelectedItem is not ShowroomLibraryEntry item) return;
        LoadShowroomFileAsync(item.FullPath, item);
    }

    private void BtnOpenFile_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Buka File Showroom (.i3s)",
            Filter = "Point Blank Scene (*.i3s)|*.i3s|All Files (*.*)|*.*",
            InitialDirectory = Directory.Exists(_backgroundDir) ? _backgroundDir : ShowroomLibraryService.DefaultGameDir
        };
        if (dlg.ShowDialog() == true)
        {
            LoadShowroomFileAsync(dlg.FileName, null);
        }
    }

    private void BtnReload_Click(object sender, RoutedEventArgs e)
    {
        if (_doc == null || string.IsNullOrEmpty(_doc.SourcePath)) return;
        LoadShowroomFileAsync(_doc.SourcePath, _selectedLibEntry);
    }

    private void BtnSave_Click(object sender, RoutedEventArgs e)
    {
        if (_doc == null) return;
        try
        {
            string target = _doc.SourcePath;
            if (string.IsNullOrEmpty(target))
            {
                var dlg = new SaveFileDialog
                {
                    Filter = "Point Blank Scene (*.i3s)|*.i3s",
                    InitialDirectory = _backgroundDir,
                    FileName = $"Showroom_{ShowroomLibraryService.FindNextFreeSlotId(_backgroundDir):00}_Custom.i3s"
                };
                if (dlg.ShowDialog() != true) return;
                target = dlg.FileName;
                _doc.SourcePath = target;
            }
            _doc.Save(target, createBackup: true);
            _dirty = false;
            UpdateHeaderAndHud();
            RefreshLibrary();
            MessageBox.Show($"Showroom tersimpan ke:\n{target}\nBackup .bak dipertahankan otomatis.", "Simpan .i3s", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Gagal menyimpan .i3s:\n{ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void BtnDeployCustom_Click(object sender, RoutedEventArgs e)
    {
        if (_doc == null) return;
        try
        {
            string dest = ShowroomLibraryService.DeployToCustomOverride(_doc);
            RefreshLibrary();
            MessageBox.Show(
                $"Salinan uji non-destruktif tersimpan ke:\n{dest}\n\nFile asli di Gui\\Showroom\\Background tidak diubah. Aktifkan [AssetRedirect] di pbproxy.ini untuk langsung melihat hasilnya di game.",
                "Uji via Custom\\ Proxy", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Gagal deploy ke Custom\\:\n{ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void BtnDuplicateSlot_Click(object sender, RoutedEventArgs e)
    {
        if (_doc == null) return;
        int nextId = ShowroomLibraryService.FindNextFreeSlotId(_backgroundDir);
        string baseStem = _selectedLibEntry?.ThemeName ?? "CustomTheme";
        string suggested = $"Showroom_{nextId:00}_{baseStem}_Custom.i3s";

        var dlg = new SaveFileDialog
        {
            Title = "Duplikat Showroom ke Slot Baru",
            Filter = "Point Blank Scene (*.i3s)|*.i3s",
            InitialDirectory = Directory.Exists(_backgroundDir) ? _backgroundDir : ShowroomLibraryService.DefaultGameDir,
            FileName = suggested
        };
        if (dlg.ShowDialog() != true) return;
        try
        {
            _doc.Save(dlg.FileName, createBackup: false);
            RefreshLibrary();
            var created = _library.FirstOrDefault(x => x.FullPath.Equals(dlg.FileName, StringComparison.OrdinalIgnoreCase));
            LoadShowroomFileAsync(dlg.FileName, created);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Gagal duplikat showroom:\n{ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void BtnCleanDupes_Click(object sender, RoutedEventArgs e)
    {
        var dupes = ShowroomLibraryService.FindDuplicateDoubleExtFiles(_backgroundDir);
        if (dupes.Count == 0)
        {
            MessageBox.Show("Tidak ada file duplikat .i3s.i3s ditemukan.", "Pembersih Duplikat", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        long bytes = dupes.Sum(f => new FileInfo(f).Length);
        string listStr = string.Join("\n", dupes.Select(Path.GetFileName));
        var ans = MessageBox.Show(
            $"Hapus {dupes.Count} file duplikat ekstensi ganda ({bytes / 1048576.0:0.0} MB)?\n\n{listStr}",
            "Konfirmasi Hapus Duplikat .i3s.i3s", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (ans != MessageBoxResult.Yes) return;

        var (deleted, freed) = ShowroomLibraryService.CleanDuplicateDoubleExtFiles(_backgroundDir);
        RefreshLibrary();
        MessageBox.Show($"Berhasil menghapus {deleted} file duplikat (menghemat {freed / 1048576.0:0.0} MB).", "Selesai", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void BtnOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (Directory.Exists(_backgroundDir))
        {
            Process.Start(new ProcessStartInfo("explorer.exe", _backgroundDir) { UseShellExecute = true });
        }
    }

    // -----------------------------------------------------------------------
    // Viewport Cameras & Overlays
    // -----------------------------------------------------------------------
    private void CamPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || !int.TryParse(btn.Tag?.ToString(), out int idx)) return;
        var preset = (PbCameraPreset)idx;
        _viewport.ApplyCameraPreset(preset, animate: true);
        HighlightCameraButton(preset);
    }

    private void HighlightCameraButton(PbCameraPreset preset)
    {
        var active = (Style)FindResource("PrimaryButton");
        var idle = (Style)FindResource("StudioButton");
        Button[] btns = { BtnCamLobby, BtnCamLobbyZoom, BtnCamShop, BtnCamShopZoom, BtnCamClan, BtnCamClanZoom, BtnCamOrbit };
        for (int i = 0; i < btns.Length; i++)
            btns[i].Style = (int)preset == i ? active : idle;
    }

    private void BtnCamReset_Click(object sender, RoutedEventArgs e)
    {
        _viewport.ApplyCameraPreset(_viewport.ActivePreset, animate: false);
    }

    private void ViewportOption_Changed(object sender, RoutedEventArgs e)
    {
        if (_viewport == null) return;
        _viewport.ShowCharacterDummy = ChkCharDummy.IsChecked == true;
        _viewport.ShowFloorGrid = ChkFloorGrid.IsChecked == true;
        bool prevDs = _viewport.DoubleSided;
        _viewport.DoubleSided = ChkDoubleSided.IsChecked == true;
        _viewport.UpdateOverlays();
        if (prevDs != _viewport.DoubleSided && _doc != null)
            _viewport.RefreshScene();
    }

    private void ChkSafeZone_Changed(object sender, RoutedEventArgs e)
    {
        SafeZoneOverlay.Visibility = ChkSafeZone.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private void CmbRenderMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_viewport == null || CmbRenderMode.SelectedIndex < 0) return;
        _viewport.RenderMode = (ShowroomRenderMode)CmbRenderMode.SelectedIndex;
    }

    // -----------------------------------------------------------------------
    // Right Tab Switching
    // -----------------------------------------------------------------------
    private void RightTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || !int.TryParse(btn.Tag?.ToString(), out int tab)) return;
        var active = (Style)FindResource("PrimaryButton");
        var idle = (Style)FindResource("StudioButton");
        Button[] tabs = { TabBtnTextures, TabBtnMaterials, TabBtnScene, TabBtnValidator, TabBtnBlender, TabBtnKitbash, TabBtnRig };
        for (int i = 0; i < tabs.Length; i++)
        {
            tabs[i].Style = i == tab ? active : idle;
            if (i != tab) tabs[i].Background = Brushes.Transparent;
        }

        PanelTextures.Visibility = tab == 0 ? Visibility.Visible : Visibility.Collapsed;
        PanelMaterials.Visibility = tab == 1 ? Visibility.Visible : Visibility.Collapsed;
        PanelScene.Visibility = tab == 2 ? Visibility.Visible : Visibility.Collapsed;
        PanelValidator.Visibility = tab == 3 ? Visibility.Visible : Visibility.Collapsed;
        PanelBlender.Visibility = tab == 4 ? Visibility.Visible : Visibility.Collapsed;
        PanelKitbash.Visibility = tab == 5 ? Visibility.Visible : Visibility.Collapsed;
        PanelRig.Visibility = tab == 6 ? Visibility.Visible : Visibility.Collapsed;

        if (tab != 6) _viewport.SetWeaponStandMarkers(null, null);
    }

    // -----------------------------------------------------------------------
    // Tab 0: Textures (Decode, Preview, Export PNG, Replace PNG -> I3IB)
    // -----------------------------------------------------------------------
    private void LstTextures_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LstTextures.SelectedItem is not TextureListVm vm || _doc == null)
        {
            _selectedTexture = null;
            ImgTexPreview.Source = null;
            TxtTexPreviewInfo.Visibility = Visibility.Visible;
            return;
        }

        _selectedTexture = vm.Entry;
        if (_selectedTexture.IsExternal || !_doc.ObjectsById.TryGetValue(_selectedTexture.ObjectId, out var obj))
        {
            ImgTexPreview.Source = null;
            TxtTexPreviewInfo.Text = "Tekstur eksternal (sz=0)";
            TxtTexPreviewInfo.Visibility = Visibility.Visible;
            return;
        }

        var bmp = I3TextureCodec.DecodeToBitmap(obj.Payload);
        ImgTexPreview.Source = bmp;
        TxtTexPreviewInfo.Visibility = bmp != null ? Visibility.Collapsed : Visibility.Visible;
        if (bmp == null) TxtTexPreviewInfo.Text = "Gagal mendekode I3IB";
    }

    private void BtnExportTex_Click(object sender, RoutedEventArgs e)
    {
        if (_doc == null || _selectedTexture == null || _selectedTexture.IsExternal) return;
        if (!_doc.ObjectsById.TryGetValue(_selectedTexture.ObjectId, out var obj)) return;
        var bmp = I3TextureCodec.DecodeToBitmap(obj.Payload);
        if (bmp == null) return;

        var dlg = new SaveFileDialog
        {
            Title = "Export Tekstur sebagai PNG",
            Filter = "PNG Image (*.png)|*.png",
            FileName = Path.GetFileNameWithoutExtension(_selectedTexture.DisplayName) + ".png"
        };
        if (dlg.ShowDialog() != true) return;
        I3TextureCodec.SaveBitmapAsPng(bmp, dlg.FileName);
    }

    private void BtnBatchExportPng_Click(object sender, RoutedEventArgs e)
    {
        if (_doc == null || _doc.Textures.Count == 0) return;
        string stem = Path.GetFileNameWithoutExtension(_doc.SourcePath);
        string outDir = Path.Combine(ShowroomLibraryService.DefaultGameDir, "_work", "showroom_textures", stem);
        Directory.CreateDirectory(outDir);

        int ok = 0;
        for (int i = 0; i < _doc.Textures.Count; i++)
        {
            var t = _doc.Textures[i];
            if (t.IsExternal || !_doc.ObjectsById.TryGetValue(t.ObjectId, out var obj)) continue;
            var bmp = I3TextureCodec.DecodeToBitmap(obj.Payload);
            if (bmp == null) continue;
            string safe = SanitizeName(Path.GetFileNameWithoutExtension(t.DisplayName));
            I3TextureCodec.SaveBitmapAsPng(bmp, Path.Combine(outDir, $"{i:00}_{safe}.png"));
            ok++;
        }
        MessageBox.Show($"Berhasil mengekspor {ok} tekstur ke:\n{outDir}", "Batch Export PNG", MessageBoxButton.OK, MessageBoxImage.Information);
        Process.Start(new ProcessStartInfo("explorer.exe", outDir) { UseShellExecute = true });
    }

    private void BtnReplaceTex_Click(object sender, RoutedEventArgs e)
    {
        if (_doc == null || _selectedTexture == null || _selectedTexture.IsExternal) return;
        if (!_doc.ObjectsById.TryGetValue(_selectedTexture.ObjectId, out var obj)) return;

        var dlg = new OpenFileDialog
        {
            Title = $"Ganti Tekstur '{_selectedTexture.DisplayName}'",
            Filter = "Image Files (*.png;*.jpg;*.bmp)|*.png;*.jpg;*.jpeg;*.bmp|All Files (*.*)|*.*"
        };
        if (dlg.ShowDialog() != true) return;

        try
        {
            I3PixelFormat? reqFmt = (CmbEncodeFormat.SelectedItem as ComboBoxItem)?.Tag?.ToString() switch
            {
                "DXT1" => I3PixelFormat.Dxt1Alpha,
                "DXT5" => I3PixelFormat.Dxt5,
                "BGRA" => I3PixelFormat.Bgra32,
                _ => null
            };
            int mips = ChkGenMips.IsChecked == true ? 4 : (_selectedTexture.Info?.MipCount ?? 1);
            string internalName = _selectedTexture.Info?.InternalName ?? _selectedTexture.DisplayName;

            byte[] encoded = I3TextureCodec.EncodeImageFileToI3ib(dlg.FileName, internalName, reqFmt, mips, obj.Payload);
            _doc.ReplaceTexturePayload(_selectedTexture.ObjectId, encoded);
            MarkDirty();

            uint selId = _selectedTexture.ObjectId;
            _viewport.InvalidateTexture(selId);
            PopulateTexturesTab();
            for (int i = 0; i < LstTextures.Items.Count; i++)
            {
                if (LstTextures.Items[i] is TextureListVm vm && vm.ObjectId == selId)
                {
                    LstTextures.SelectedIndex = i;
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Gagal meng-encode PNG ke I3IB:\n{ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void BtnReplaceRef_Click(object sender, RoutedEventArgs e)
    {
        string refPath = GetActiveRefTexturePath();
        if (string.IsNullOrEmpty(refPath)) return;

        var dlg = new OpenFileDialog
        {
            Title = "Pilih PNG untuk Environment Reflection Map (_Ref.i3i)",
            Filter = "Image Files (*.png;*.jpg;*.bmp)|*.png;*.jpg;*.jpeg;*.bmp"
        };
        if (dlg.ShowDialog() != true) return;

        try
        {
            byte[]? orig = File.Exists(refPath) ? File.ReadAllBytes(refPath) : null;
            string internalName = orig != null
                ? (I3TextureCodec.ReadHeader(orig)?.InternalName ?? Path.GetFileName(refPath))
                : Path.GetFileName(refPath);

            byte[] encoded = I3TextureCodec.EncodeImageFileToI3ib(dlg.FileName, internalName, I3PixelFormat.Dxt1Alpha, mipCount: 4, orig);
            if (File.Exists(refPath) && !File.Exists(refPath + ".bak"))
                File.Copy(refPath, refPath + ".bak", overwrite: false);
            File.WriteAllBytes(refPath, encoded);
            UpdateRefTextureStatus();
            RefreshLibrary();
            MessageBox.Show($"_Ref.i3i berhasil diperbarui:\n{refPath}", "Ganti _Ref.i3i", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Gagal membuat _Ref.i3i:\n{ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // -----------------------------------------------------------------------
    // Tab 1: Materials & UV Scroll
    // -----------------------------------------------------------------------
    private void LstMaterials_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LstMaterials.SelectedItem is not MaterialListVm vm || _doc == null)
        {
            _selectedMaterial = null;
            return;
        }
        _selectedMaterial = vm.Entry;

        if (_selectedMaterial.MaterialAttrId != 0 && _doc.TryReadMaterial(_selectedMaterial.MaterialAttrId, out var mv))
        {
            TxtDiffR.Text = mv.Diffuse.X.ToString("0.00", CultureInfo.InvariantCulture);
            TxtDiffG.Text = mv.Diffuse.Y.ToString("0.00", CultureInfo.InvariantCulture);
            TxtDiffB.Text = mv.Diffuse.Z.ToString("0.00", CultureInfo.InvariantCulture);
            TxtDiffA.Text = mv.Diffuse.W.ToString("0.00", CultureInfo.InvariantCulture);

            TxtEmisR.Text = mv.Emissive.X.ToString("0.00", CultureInfo.InvariantCulture);
            TxtEmisG.Text = mv.Emissive.Y.ToString("0.00", CultureInfo.InvariantCulture);
            TxtEmisB.Text = mv.Emissive.Z.ToString("0.00", CultureInfo.InvariantCulture);
            TxtEmisA.Text = mv.Emissive.W.ToString("0.00", CultureInfo.InvariantCulture);

            TxtAmbR.Text = mv.Ambient.X.ToString("0.00", CultureInfo.InvariantCulture);
            TxtAmbG.Text = mv.Ambient.Y.ToString("0.00", CultureInfo.InvariantCulture);
            TxtAmbB.Text = mv.Ambient.Z.ToString("0.00", CultureInfo.InvariantCulture);
            TxtShininess.Text = mv.Shininess.ToString("0.0", CultureInfo.InvariantCulture);
        }

        ChkMatLighting.IsEnabled = _selectedMaterial.LightingEnableId != 0;
        ChkMatLighting.IsChecked = _doc.ReadBoolAttr(_selectedMaterial.LightingEnableId, true);

        ChkMatAlphaTest.IsEnabled = _selectedMaterial.AlphaTestEnableId != 0;
        ChkMatAlphaTest.IsChecked = _doc.ReadBoolAttr(_selectedMaterial.AlphaTestEnableId, false);

        ChkMatBlend.IsEnabled = _selectedMaterial.BlendEnableId != 0;
        ChkMatBlend.IsChecked = _doc.ReadBoolAttr(_selectedMaterial.BlendEnableId, false);

        ChkMatAdditive.IsEnabled = _selectedMaterial.BlendModeId != 0;
        ChkMatAdditive.IsChecked = _doc.ReadBlendIsAdditive(_selectedMaterial.BlendModeId);

        if (_selectedMaterial.TextureMatrixId != 0 && _doc.TryReadUvScroll(_selectedMaterial.TextureMatrixId, out var uv))
        {
            BoxUvScroll.IsEnabled = true;
            ChkScrollU.IsChecked = uv.ScrollUEnabled;
            ChkScrollV.IsChecked = uv.ScrollVEnabled;
            TxtScrollSpeedU.Text = uv.SpeedU.ToString("0.000", CultureInfo.InvariantCulture);
            TxtScrollSpeedV.Text = uv.SpeedV.ToString("0.000", CultureInfo.InvariantCulture);
        }
        else
        {
            BoxUvScroll.IsEnabled = false;
            ChkScrollU.IsChecked = false;
            ChkScrollV.IsChecked = false;
            TxtScrollSpeedU.Text = "0.000";
            TxtScrollSpeedV.Text = "0.000";
        }
    }

    private void BtnApplyMaterial_Click(object sender, RoutedEventArgs e)
    {
        if (_doc == null || _selectedMaterial == null) return;

        if (_selectedMaterial.MaterialAttrId != 0 && _doc.TryReadMaterial(_selectedMaterial.MaterialAttrId, out var mv))
        {
            mv.Diffuse = new Vector4(
                ParseF(TxtDiffR.Text, mv.Diffuse.X),
                ParseF(TxtDiffG.Text, mv.Diffuse.Y),
                ParseF(TxtDiffB.Text, mv.Diffuse.Z),
                ParseF(TxtDiffA.Text, mv.Diffuse.W));
            mv.Emissive = new Vector4(
                ParseF(TxtEmisR.Text, mv.Emissive.X),
                ParseF(TxtEmisG.Text, mv.Emissive.Y),
                ParseF(TxtEmisB.Text, mv.Emissive.Z),
                ParseF(TxtEmisA.Text, mv.Emissive.W));
            mv.Ambient = new Vector4(
                ParseF(TxtAmbR.Text, mv.Ambient.X),
                ParseF(TxtAmbG.Text, mv.Ambient.Y),
                ParseF(TxtAmbB.Text, mv.Ambient.Z),
                mv.Ambient.W);
            mv.Shininess = ParseF(TxtShininess.Text, mv.Shininess);
            _doc.WriteMaterial(_selectedMaterial.MaterialAttrId, mv);
        }

        if (_selectedMaterial.LightingEnableId != 0)
            _doc.WriteBoolAttr(_selectedMaterial.LightingEnableId, ChkMatLighting.IsChecked == true);
        if (_selectedMaterial.AlphaTestEnableId != 0)
            _doc.WriteBoolAttr(_selectedMaterial.AlphaTestEnableId, ChkMatAlphaTest.IsChecked == true);
        if (_selectedMaterial.BlendEnableId != 0)
            _doc.WriteBoolAttr(_selectedMaterial.BlendEnableId, ChkMatBlend.IsChecked == true);
        if (_selectedMaterial.BlendModeId != 0)
            _doc.WriteBlendPreset(_selectedMaterial.BlendModeId, ChkMatAdditive.IsChecked == true);

        if (_selectedMaterial.TextureMatrixId != 0 && BoxUvScroll.IsEnabled)
        {
            _doc.WriteUvScroll(_selectedMaterial.TextureMatrixId, new I3UvScrollValues
            {
                ScrollUEnabled = ChkScrollU.IsChecked == true,
                ScrollVEnabled = ChkScrollV.IsChecked == true,
                SpeedU = ParseF(TxtScrollSpeedU.Text, 0f),
                SpeedV = ParseF(TxtScrollSpeedV.Text, 0f)
            });
        }

        MarkDirty();
        _doc.RebuildMetadata();
        _viewport.RefreshScene();
    }

    // -----------------------------------------------------------------------
    // Tab 2: Scene Graph & Transform Editor
    // -----------------------------------------------------------------------
    private void LstSceneNodes_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LstSceneNodes.SelectedItem is not SceneNodeVm vm || _doc == null)
        {
            _selectedNode = null;
            return;
        }
        _selectedNode = vm.Node;
        _suppressUi = true;
        ChkNodeVisible.IsChecked = _selectedNode.IsVisible;

        Matrix4x4 m = Matrix4x4.Identity;
        bool hasMat = _selectedNode.MatrixObjId != 0 && _doc.TryReadMatrixObject(_selectedNode.MatrixObjId, out m);
        TxtNodePosX.IsEnabled = TxtNodePosY.IsEnabled = TxtNodePosZ.IsEnabled = BtnApplyTransform.IsEnabled = hasMat;
        if (hasMat)
        {
            TxtNodePosX.Text = m.M41.ToString("0.000", CultureInfo.InvariantCulture);
            TxtNodePosY.Text = m.M42.ToString("0.000", CultureInfo.InvariantCulture);
            TxtNodePosZ.Text = m.M43.ToString("0.000", CultureInfo.InvariantCulture);
        }
        else
        {
            TxtNodePosX.Text = TxtNodePosY.Text = TxtNodePosZ.Text = "-";
        }
        _suppressUi = false;
    }

    private void ChkNodeVisible_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressUi || _selectedNode == null) return;
        _selectedNode.IsVisible = ChkNodeVisible.IsChecked == true;
        _viewport.RefreshScene();
        PopulateSceneTab();
    }

    private void BtnApplyTransform_Click(object sender, RoutedEventArgs e)
    {
        if (_doc == null || _selectedNode == null || _selectedNode.MatrixObjId == 0) return;
        var pos = new Vector3(
            ParseF(TxtNodePosX.Text, 0f),
            ParseF(TxtNodePosY.Text, 0f),
            ParseF(TxtNodePosZ.Text, 0f));
        _doc.WriteMatrixObjectTranslation(_selectedNode.MatrixObjId, pos);
        MarkDirty();
        _doc.RebuildMetadata();
        _viewport.RefreshScene();
    }

    // -----------------------------------------------------------------------
    // Tab 3: Validator & SHA-256 Round-Trip
    // -----------------------------------------------------------------------
    private void BtnRunValidate_Click(object sender, RoutedEventArgs e)
    {
        LstValidation.Items.Clear();
        if (_doc == null)
        {
            TxtValidatorSummary.Text = "Belum ada file showroom dimuat.";
            return;
        }
        var issues = _doc.Validate();
        int err = issues.Count(i => i.Severity == "ERROR");
        int warn = issues.Count(i => i.Severity == "WARN");
        TxtValidatorSummary.Text = $"Hasil: {err} ERROR, {warn} WARN dari {_doc.Objects.Count} objek ({_doc.TotalTriangles:N0} tris, {_doc.Textures.Count} tekstur).";

        foreach (var iss in issues)
        {
            Brush br = iss.Severity switch
            {
                "ERROR" => new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71)),
                "WARN" => new SolidColorBrush(Color.FromRgb(0xFB, 0xBF, 0x24)),
                "PASS" => new SolidColorBrush(Color.FromRgb(0x34, 0xD3, 0x99)),
                _ => new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8))
            };
            LstValidation.Items.Add(new ValidationVm
            {
                Header = $"[{iss.Severity}] {iss.Target}",
                Message = iss.Message,
                Brush = br
            });
        }
    }

    private void BtnVerifySha_Click(object sender, RoutedEventArgs e)
    {
        if (_doc == null || string.IsNullOrEmpty(_doc.SourcePath) || !File.Exists(_doc.SourcePath))
        {
            TxtValidatorSummary.Text = "Tidak ada file sumber di disk untuk diverifikasi.";
            return;
        }
        try
        {
            var (match, orig, rebuilt, bytes) = I3R2ShowroomDocument.VerifyRoundTrip(_doc.SourcePath);
            TxtValidatorSummary.Text = match
                ? $"PASS ({bytes:N0} B) | SHA-256: {orig[..24]}..."
                : $"DIFF ({bytes:N0} B) | Orig: {orig[..16]}... vs New: {rebuilt[..16]}...";
        }
        catch (Exception ex)
        {
            TxtValidatorSummary.Text = $"Gagal verifikasi: {ex.Message}";
        }
    }

    // -----------------------------------------------------------------------
    // Tab 4: Blender Live Bridge (:9876) & glTF (.glb) -> I3R2 (.i3s) Compiler
    // -----------------------------------------------------------------------
    private int GetBlenderPort() =>
        int.TryParse(TxtBlenderPort.Text?.Trim(), out int p) && p is > 0 and <= 65535 ? p : ShowroomBlenderBridge.DefaultPort;

    private ShowroomCompileOptions ReadCompileOptions(string themeName)
    {
        int maxTex = 1024;
        if (CmbCompileMaxTex.SelectedItem is ComboBoxItem ci && int.TryParse(ci.Tag?.ToString(), out int parsed))
            maxTex = parsed;
        return new ShowroomCompileOptions
        {
            MaxTextureDimension = maxTex,
            MipCount = ChkCompileMips.IsChecked == true ? 4 : 1,
            ThemeName = string.IsNullOrWhiteSpace(themeName) ? "CustomShowroom" : themeName
        };
    }

    private void AppendBlenderLog(string line)
    {
        string stamp = DateTime.Now.ToString("HH:mm:ss");
        TxtBlenderLog.Text = $"[{stamp}] {line}\n{TxtBlenderLog.Text}";
    }

    private async void BtnBlenderPing_Click(object sender, RoutedEventArgs e)
    {
        int port = GetBlenderPort();
        BtnBlenderPing.IsEnabled = false;
        AppendBlenderLog($"Menghubungi Blender 127.0.0.1:{port}...");
        try
        {
            var (ok, resp) = await ShowroomBlenderBridge.PingAsync(port);
            AppendBlenderLog(ok ? $"OK: {resp}" : $"GAGAL: {resp}");
        }
        finally
        {
            BtnBlenderPing.IsEnabled = true;
        }
    }

    private async void BtnBlenderTemplate_Click(object sender, RoutedEventArgs e)
    {
        int port = GetBlenderPort();
        BtnBlenderTemplate.IsEnabled = false;
        AppendBlenderLog("Mengirim Starter Template PB (6 Kamera + Char 1.75m) ke Blender...");
        try
        {
            var (ok, resp) = await ShowroomBlenderBridge.SendStarterTemplateAsync(port);
            AppendBlenderLog(ok ? "Template PB + 6 Kamera berhasil dibuat di Blender." : $"GAGAL: {resp}");
        }
        finally
        {
            BtnBlenderTemplate.IsEnabled = true;
        }
    }

    private async void BtnBlenderSend_Click(object sender, RoutedEventArgs e)
    {
        if (_doc == null)
        {
            AppendBlenderLog("Belum ada showroom dimuat untuk dikirim ke Blender.");
            return;
        }
        int port = GetBlenderPort();
        BtnBlenderSend.IsEnabled = false;
        AppendBlenderLog($"Mengekspor {Path.GetFileName(_doc.SourcePath)} ke Blender...");
        try
        {
            var (ok, msg) = await ShowroomBlenderBridge.SendShowroomToBlenderAsync(_doc, port);
            AppendBlenderLog(ok ? msg : $"GAGAL: {msg}");
        }
        finally
        {
            BtnBlenderSend.IsEnabled = true;
        }
    }

    private async void BtnBlenderPull_Click(object sender, RoutedEventArgs e)
    {
        int nextSlot = ShowroomLibraryService.FindNextFreeSlotId(_backgroundDir);
        var dlg = new SaveFileDialog
        {
            Title = "Simpan Hasil Compile Showroom dari Blender (.i3s)",
            Filter = "Point Blank Scene (*.i3s)|*.i3s",
            InitialDirectory = Directory.Exists(_backgroundDir) ? _backgroundDir : ShowroomLibraryService.DefaultGameDir,
            FileName = $"Showroom_{nextSlot:00}_CustomBlender.i3s"
        };
        if (dlg.ShowDialog() != true) return;

        int port = GetBlenderPort();
        string theme = Path.GetFileNameWithoutExtension(dlg.FileName);
        var opts = ReadCompileOptions(theme);

        BtnBlenderPull.IsEnabled = false;
        AppendBlenderLog($"Menarik scene dari Blender :{port} dan compile ke {Path.GetFileName(dlg.FileName)}...");
        try
        {
            var (ok, _, msg) = await ShowroomBlenderBridge.PullAndCompileFromBlenderAsync(dlg.FileName, opts, port);
            AppendBlenderLog(ok ? msg : $"GAGAL: {msg}");
            if (ok)
            {
                RefreshLibrary();
                var created = _library.FirstOrDefault(x => x.FullPath.Equals(dlg.FileName, StringComparison.OrdinalIgnoreCase));
                LoadShowroomFileAsync(dlg.FileName, created);
            }
        }
        finally
        {
            BtnBlenderPull.IsEnabled = true;
        }
    }

    private async void BtnCompileGlb_Click(object sender, RoutedEventArgs e)
    {
        var openDlg = new OpenFileDialog
        {
            Title = "Pilih File glTF Binary (.glb) dari Blender",
            Filter = "glTF Binary (*.glb)|*.glb|All Files (*.*)|*.*"
        };
        if (openDlg.ShowDialog() != true) return;

        int nextSlot = ShowroomLibraryService.FindNextFreeSlotId(_backgroundDir);
        string stem = SanitizeName(Path.GetFileNameWithoutExtension(openDlg.FileName));
        var saveDlg = new SaveFileDialog
        {
            Title = "Simpan Output Showroom (.i3s)",
            Filter = "Point Blank Scene (*.i3s)|*.i3s",
            InitialDirectory = Directory.Exists(_backgroundDir) ? _backgroundDir : ShowroomLibraryService.DefaultGameDir,
            FileName = $"Showroom_{nextSlot:00}_{stem}.i3s"
        };
        if (saveDlg.ShowDialog() != true) return;

        var opts = ReadCompileOptions(stem);
        BtnCompileGlb.IsEnabled = false;
        AppendBlenderLog($"Compiling {Path.GetFileName(openDlg.FileName)} (max {opts.MaxTextureDimension}px, mips={opts.MipCount})...");
        try
        {
            var res = await Task.Run(() => I3R2ShowroomCompiler.CompileGlbToI3s(openDlg.FileName, opts));
            string? dir = Path.GetDirectoryName(saveDlg.FileName);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            await File.WriteAllBytesAsync(saveDlg.FileName, res.I3sBytes);

            AppendBlenderLog($"SUKSES -> {saveDlg.FileName} ({res.MeshParts} mesh, {res.TotalTriangles:N0} tris, {res.EmbeddedTextures} tex, {res.I3sBytes.Length / 1048576.0:0.00} MB)");
            RefreshLibrary();
            var created = _library.FirstOrDefault(x => x.FullPath.Equals(saveDlg.FileName, StringComparison.OrdinalIgnoreCase));
            LoadShowroomFileAsync(saveDlg.FileName, created);
        }
        catch (Exception ex)
        {
            AppendBlenderLog($"GAGAL compile .glb: {ex.Message}");
            MessageBox.Show($"Gagal compile .glb ke .i3s:\n{ex.Message}", "Error Compiler", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            BtnCompileGlb.IsEnabled = true;
        }
    }

    // -----------------------------------------------------------------------
    // Tab 5: Kitbash Prop Merger
    // -----------------------------------------------------------------------
    private void CmbDonorShowroom_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUi || CmbDonorShowroom.SelectedItem is not ShowroomLibraryEntry entry) return;
        LoadDonorShowroomAsync(entry.FullPath);
    }

    private void BtnOpenDonorFile_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Pilih Showroom Donor (.i3s)",
            Filter = "Point Blank Scene (*.i3s)|*.i3s|All Files (*.*)|*.*",
            InitialDirectory = Directory.Exists(_backgroundDir) ? _backgroundDir : ShowroomLibraryService.DefaultGameDir
        };
        if (dlg.ShowDialog() == true)
        {
            LoadDonorShowroomAsync(dlg.FileName);
        }
    }

    private async void LoadDonorShowroomAsync(string path)
    {
        TxtKitbashStatus.Text = $"Memuat donor {Path.GetFileName(path)}...";
        BtnKitbashMerge.IsEnabled = false;
        try
        {
            var donor = await Task.Run(() => I3R2ShowroomDocument.Load(path));
            _donorDoc = donor;
            _donorPropsAll = ShowroomKitbashMerger.ListMergeableProps(donor);
            _selectedDonorProp = null;
            ApplyKitbashFilter();
            TxtKitbashHeader.Text = $"Kitbash Donor ({_donorPropsAll.Count} props)";
            TxtKitbashStatus.Text = $"Donor siap: {Path.GetFileName(path)} ({_donorPropsAll.Count} subtree ber-mesh). Pilih prop lalu klik Gabung.";
        }
        catch (Exception ex)
        {
            _donorDoc = null;
            _donorPropsAll.Clear();
            LstDonorProps.ItemsSource = null;
            TxtKitbashStatus.Text = $"Gagal memuat donor: {ex.Message}";
        }
        finally
        {
            BtnKitbashMerge.IsEnabled = true;
        }
    }

    private void TxtKitbashSearch_TextChanged(object sender, TextChangedEventArgs e) => ApplyKitbashFilter();

    private void ApplyKitbashFilter()
    {
        string q = TxtKitbashSearch.Text?.Trim() ?? string.Empty;
        var filtered = _donorPropsAll
            .Where(p => q.Length == 0 || p.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
            .ToList();
        LstDonorProps.ItemsSource = filtered;
        if (filtered.Count > 0 && _selectedDonorProp == null)
            LstDonorProps.SelectedIndex = 0;
    }

    private void LstDonorProps_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LstDonorProps.SelectedItem is not KitbashDonorProp prop)
        {
            _selectedDonorProp = null;
            return;
        }
        _selectedDonorProp = prop;
        TxtKbName.Text = "KB_" + SanitizeName(prop.Name);
    }

    private void BtnKitbashMerge_Click(object sender, RoutedEventArgs e)
    {
        if (_doc == null)
        {
            TxtKitbashStatus.Text = "Muat showroom target di kolom kiri terlebih dahulu.";
            return;
        }
        if (_donorDoc == null || _selectedDonorProp == null)
        {
            TxtKitbashStatus.Text = "Pilih showroom donor dan satu prop pada daftar terlebih dahulu.";
            return;
        }

        try
        {
            var opts = new KitbashPlacementOptions
            {
                OffsetZUp = new Vector3(
                    ParseF(TxtKbOffX.Text, 0f),
                    ParseF(TxtKbOffY.Text, 0f),
                    ParseF(TxtKbOffZ.Text, 0f)),
                RotateZDeg = ParseF(TxtKbRotZ.Text, 0f),
                UniformScale = ParseF(TxtKbScale.Text, 1f),
                WrapperName = TxtKbName.Text?.Trim() ?? "KB_Prop"
            };

            var res = ShowroomKitbashMerger.MergePropIntoTarget(_donorDoc, _selectedDonorProp.NodeId, _doc, opts);
            MarkDirty();
            _viewport.ReloadAllTexturesAndRefresh();
            UpdateHeaderAndHud();
            PopulateTexturesTab();
            PopulateMaterialsTab();
            PopulateSceneTab();
            TxtKitbashStatus.Text = res.Summary + " Gunakan 'Uji via Custom\\' atau 'Simpan .i3s'.";
        }
        catch (Exception ex)
        {
            TxtKitbashStatus.Text = $"Gagal merge prop: {ex.Message}";
            MessageBox.Show($"Gagal menggabungkan prop:\n{ex.Message}", "Kitbash Merger", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // -----------------------------------------------------------------------
    // Tab 6: Camera_*.I3S & Weapon_Stand.i3s Rig Editor
    // -----------------------------------------------------------------------
    private void RefreshRigCatalog()
    {
        try
        {
            string? prevName = (LstRigFiles.SelectedItem as ShowroomRigCatalogEntry)?.FileName;
            _rigCatalog = ShowroomRigEditor.ListRigFiles();
            LstRigFiles.ItemsSource = _rigCatalog;
            TxtRigHeader.Text = $"Camera & Weapon Stand Rigs ({_rigCatalog.Count})";

            if (_rigCatalog.Count == 0)
            {
                TxtRigStatus.Text = $"UI_Showroom_V12.i3Pack tidak ditemukan di {ShowroomRigEditor.V12PackPath}.";
                return;
            }

            int idx = prevName != null
                ? _rigCatalog.FindIndex(r => r.FileName.Equals(prevName, StringComparison.OrdinalIgnoreCase))
                : _rigCatalog.FindIndex(r => r.FileName.Equals("Camera_Lobby_To_Shop.I3S", StringComparison.OrdinalIgnoreCase));
            if (idx < 0) idx = 0;
            LstRigFiles.SelectedIndex = idx;
        }
        catch (Exception ex)
        {
            TxtRigStatus.Text = $"Gagal membaca UI_Showroom_V12.i3Pack: {ex.Message}";
        }
    }

    private void BtnRefreshRigs_Click(object sender, RoutedEventArgs e) => RefreshRigCatalog();

    private void LstRigFiles_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LstRigFiles.SelectedItem is not ShowroomRigCatalogEntry entry)
        {
            _activeRig = null;
            return;
        }

        try
        {
            _activeRig = ShowroomRigEditor.LoadRig(entry.FileName);
            _activeRigTrack = null;

            bool isStand = entry.IsWeaponStand;
            PanelRigCamera.Visibility = isStand ? Visibility.Collapsed : Visibility.Visible;
            PanelRigStand.Visibility = isStand ? Visibility.Visible : Visibility.Collapsed;

            _suppressUi = true;
            CmbRigTrack.ItemsSource = _activeRig.Tracks;
            if (_activeRig.Tracks.Count > 0) CmbRigTrack.SelectedIndex = 0;
            _suppressUi = false;

            if (_activeRig.Tracks.Count > 0)
                LoadRigTrackFields(_activeRig.Tracks[0]);

            string srcLabel = _activeRig.IsFromCustomOverride ? "Custom\\Gui\\Showroom\\" : "UI_Showroom_V12.i3Pack (bawaan)";
            TxtRigStatus.Text = $"Dimuat: {entry.FileName} dari {srcLabel} ({_activeRig.Tracks.Count} track).";
        }
        catch (Exception ex)
        {
            _activeRig = null;
            TxtRigStatus.Text = $"Gagal memuat {entry.FileName}: {ex.Message}";
        }
    }

    private void CmbRigTrack_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUi || CmbRigTrack.SelectedItem is not TransformSequenceTrack trk) return;
        LoadRigTrackFields(trk);
    }

    private void LoadRigTrackFields(TransformSequenceTrack trk)
    {
        _activeRigTrack = trk;
        var inv = CultureInfo.InvariantCulture;
        if (_activeRig == null || trk.KeyCount == 0) return;

        bool isStand = _activeRig.FileName.Equals("Weapon_Stand.i3s", StringComparison.OrdinalIgnoreCase);
        if (!isStand)
        {
            Vector3 p0 = trk.PositionsZUp[0];
            Vector3 p1 = trk.PositionsZUp[^1];
            _rigStartRotZUp = trk.RotationsZUp[0];
            _rigEndRotZUp = trk.RotationsZUp[^1];

            TxtRigFov.Text = _activeRig.FovDeg.ToString("0.0", inv);
            TxtRigCamDur.Text = trk.Duration.ToString("0.00", inv);
            TxtRigKeys.Text = trk.KeyCount.ToString(inv);

            TxtCamStartX.Text = p0.X.ToString("0.000", inv);
            TxtCamStartY.Text = p0.Y.ToString("0.000", inv);
            TxtCamStartZ.Text = p0.Z.ToString("0.000", inv);

            TxtCamEndX.Text = p1.X.ToString("0.000", inv);
            TxtCamEndY.Text = p1.Y.ToString("0.000", inv);
            TxtCamEndZ.Text = p1.Z.ToString("0.000", inv);
        }
        else
        {
            Vector3 p0 = trk.PositionsZUp[0];
            Vector3 s0 = trk.Scales[0];
            TxtStandX.Text = p0.X.ToString("0.000", inv);
            TxtStandY.Text = p0.Y.ToString("0.000", inv);
            TxtStandZ.Text = p0.Z.ToString("0.000", inv);
            TxtStandScale.Text = s0.X.ToString("0.00", inv);
            TxtStandDur.Text = trk.Duration.ToString("0.00", inv);
            UpdateWeaponStandViewportMarkers();
        }
    }

    private void BtnCaptureCamStart_Click(object sender, RoutedEventArgs e)
    {
        if (_activeRig == null || _activeRigTrack == null) return;
        var (posY, lookY, fov) = _viewport.GetCurrentCameraPose();
        var (posZ, rotZ) = ShowroomRigEditor.ViewportYUpToCameraPose(posY, lookY);
        _rigStartRotZUp = rotZ;

        var inv = CultureInfo.InvariantCulture;
        TxtCamStartX.Text = posZ.X.ToString("0.000", inv);
        TxtCamStartY.Text = posZ.Y.ToString("0.000", inv);
        TxtCamStartZ.Text = posZ.Z.ToString("0.000", inv);
        TxtRigFov.Text = fov.ToString("0.0", inv);
        TxtRigStatus.Text = $"Start keyframe disalin dari Viewport: Z-Up ({posZ.X:0.00}, {posZ.Y:0.00}, {posZ.Z:0.00}).";
    }

    private void BtnCaptureCamEnd_Click(object sender, RoutedEventArgs e)
    {
        if (_activeRig == null || _activeRigTrack == null) return;
        var (posY, lookY, fov) = _viewport.GetCurrentCameraPose();
        var (posZ, rotZ) = ShowroomRigEditor.ViewportYUpToCameraPose(posY, lookY);
        _rigEndRotZUp = rotZ;

        var inv = CultureInfo.InvariantCulture;
        TxtCamEndX.Text = posZ.X.ToString("0.000", inv);
        TxtCamEndY.Text = posZ.Y.ToString("0.000", inv);
        TxtCamEndZ.Text = posZ.Z.ToString("0.000", inv);
        TxtRigFov.Text = fov.ToString("0.0", inv);
        TxtRigStatus.Text = $"End keyframe disalin dari Viewport: Z-Up ({posZ.X:0.00}, {posZ.Y:0.00}, {posZ.Z:0.00}).";
    }

    private void BtnPreviewRigTransition_Click(object sender, RoutedEventArgs e)
    {
        if (_activeRig == null || _activeRigTrack == null) return;
        Vector3 startZ = new(ParseF(TxtCamStartX.Text, 0f), ParseF(TxtCamStartY.Text, 0f), ParseF(TxtCamStartZ.Text, 0f));
        Vector3 endZ = new(ParseF(TxtCamEndX.Text, 0f), ParseF(TxtCamEndY.Text, 0f), ParseF(TxtCamEndZ.Text, 0f));
        float fov = ParseF(TxtRigFov.Text, _activeRig.FovDeg);

        var (p0Y, l0Y) = ShowroomRigEditor.CameraPoseToViewportYUp(startZ, _rigStartRotZUp);
        var (p1Y, l1Y) = ShowroomRigEditor.CameraPoseToViewportYUp(endZ, _rigEndRotZUp);
        _viewport.AnimateCameraTransition(p0Y, l0Y, p1Y, l1Y, fov, $"Rig: {_activeRig.FileName}");
        TxtRigStatus.Text = $"Memutar pratinjau transisi {_activeRig.FileName} (FOV {fov:0.0} deg).";
    }

    private void BtnShowStandMarkers_Click(object sender, RoutedEventArgs e)
    {
        UpdateWeaponStandViewportMarkers();
        TxtRigStatus.Text = "Marker Weapon_Stand aktif di Viewport (Kuning = Dummy_Right, Hijau = Dummy_Left).";
    }

    private void UpdateWeaponStandViewportMarkers()
    {
        if (_activeRig == null || !_activeRig.FileName.Equals("Weapon_Stand.i3s", StringComparison.OrdinalIgnoreCase))
        {
            _viewport.SetWeaponStandMarkers(null, null);
            return;
        }
        Vector3? rightY = null, leftY = null;
        foreach (var trk in _activeRig.Tracks)
        {
            if (trk.KeyCount == 0) continue;
            Vector3 pZ = trk == _activeRigTrack
                ? new Vector3(ParseF(TxtStandX.Text, trk.PositionsZUp[0].X), ParseF(TxtStandY.Text, trk.PositionsZUp[0].Y), ParseF(TxtStandZ.Text, trk.PositionsZUp[0].Z))
                : trk.PositionsZUp[0];
            Vector3 pY = ShowroomRigEditor.ZUpToYUp(pZ);
            if (trk.Name.Contains("Right", StringComparison.OrdinalIgnoreCase)) rightY = pY;
            else if (trk.Name.Contains("Left", StringComparison.OrdinalIgnoreCase)) leftY = pY;
        }
        _viewport.SetWeaponStandMarkers(rightY, leftY);
    }

    private void BtnSaveRigCustom_Click(object sender, RoutedEventArgs e)
    {
        if (_activeRig == null || _activeRigTrack == null) return;
        try
        {
            bool isStand = _activeRig.FileName.Equals("Weapon_Stand.i3s", StringComparison.OrdinalIgnoreCase);
            if (!isStand)
            {
                _activeRig.FovDeg = ParseF(TxtRigFov.Text, _activeRig.FovDeg);
                float dur = ParseF(TxtRigCamDur.Text, _activeRigTrack.Duration);
                Vector3 startZ = new(ParseF(TxtCamStartX.Text, 0f), ParseF(TxtCamStartY.Text, 0f), ParseF(TxtCamStartZ.Text, 0f));
                Vector3 endZ = new(ParseF(TxtCamEndX.Text, 0f), ParseF(TxtCamEndY.Text, 0f), ParseF(TxtCamEndZ.Text, 0f));
                ShowroomRigEditor.ApplyCameraTrackEdits(_activeRig, _activeRigTrack, startZ, _rigStartRotZUp, endZ, _rigEndRotZUp, dur);
            }
            else
            {
                Vector3 posZ = new(ParseF(TxtStandX.Text, 0f), ParseF(TxtStandY.Text, 0f), ParseF(TxtStandZ.Text, 0f));
                float scale = ParseF(TxtStandScale.Text, 1f);
                float dur = ParseF(TxtStandDur.Text, _activeRigTrack.Duration);
                ShowroomRigEditor.ApplyWeaponStandTrackEdits(_activeRig, _activeRigTrack, posZ, scale, dur);
                UpdateWeaponStandViewportMarkers();
            }

            string dest = ShowroomRigEditor.SaveToCustomOverride(_activeRig);
            RefreshRigCatalog();
            TxtRigStatus.Text = $"Tersimpan non-destruktif ke:\n{dest}\nAktif otomatis via ClientProxy [AssetRedirect].";
        }
        catch (Exception ex)
        {
            TxtRigStatus.Text = $"Gagal menyimpan rig: {ex.Message}";
            MessageBox.Show($"Gagal menyimpan rig ke Custom\\:\n{ex.Message}", "Rig Editor", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void BtnResetRigOverride_Click(object sender, RoutedEventArgs e)
    {
        if (_activeRig == null) return;
        string fname = _activeRig.FileName;
        bool deleted = ShowroomRigEditor.DeleteCustomOverride(fname);
        RefreshRigCatalog();
        TxtRigStatus.Text = deleted
            ? $"Override Custom\\ untuk {fname} dihapus; kembali ke bawaan UI_Showroom_V12.i3Pack."
            : $"{fname} sudah menggunakan bawaan UI_Showroom_V12.i3Pack.";
    }

    // -----------------------------------------------------------------------
    // Keyboard Shortcuts
    // -----------------------------------------------------------------------
    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.FocusedElement is TextBox) return;

        if (e.Key == Key.Escape)
        {
            HideViewportNotice();
            e.Handled = true;
        }
        else if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control)
        {
            BtnSave_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (e.Key == Key.R)
        {
            BtnCamReset_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (e.Key >= Key.D1 && e.Key <= Key.D6)
        {
            var p = (PbCameraPreset)(e.Key - Key.D1);
            _viewport.ApplyCameraPreset(p, animate: true);
            HighlightCameraButton(p);
            e.Handled = true;
        }
        else if (e.Key == Key.D0)
        {
            _viewport.ApplyCameraPreset(PbCameraPreset.FreeOrbit, animate: true);
            HighlightCameraButton(PbCameraPreset.FreeOrbit);
            e.Handled = true;
        }
    }

    private static float ParseF(string? raw, float fallback)
    {
        string s = (raw ?? string.Empty).Trim().Replace(',', '.');
        return float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out float v) ? v : fallback;
    }

    private static string SanitizeName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
    }
}
