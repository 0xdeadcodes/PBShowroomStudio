using System.Numerics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using PBShowroomStudio.Core;

namespace PBShowroomStudio.Rendering;

public enum PbCameraPreset
{
    Lobby = 0,
    LobbyZoom = 1,
    Shop = 2,
    ShopZoom = 3,
    Clan = 4,
    ClanZoom = 5,
    FreeOrbit = 6
}

public enum ShowroomRenderMode
{
    Textured = 0,
    DiffuseFlat = 1,
    ShadedClay = 2
}

public readonly struct CameraPose
{
    public Point3D Position { get; init; }
    public Vector3D LookDirection { get; init; }
    public double Fov { get; init; }
    public string Label { get; init; }
}

/// <summary>
/// WPF Viewport3D renderer for Point Blank I3R2 Showrooms.
/// Includes exact 6 PB Showroom camera poses from UI_Showroom_V12.i3Pack (FOV 52.6°),
/// smooth preset transitions, tiled ImageBrush caching, and Character 1.75m + Floor Grid overlays.
/// </summary>
public sealed class ShowroomViewport3D
{
    private readonly Viewport3D _viewport;
    private readonly PerspectiveCamera _camera;
    private readonly Model3DGroup _root = new();
    private readonly Model3DGroup _lightsGroup = new();
    private readonly Model3DGroup _sceneGroup = new();
    private readonly Model3DGroup _overlayGridGroup = new();
    private readonly Model3DGroup _overlayCharGroup = new();

    private readonly Dictionary<uint, BitmapSource> _texCache = new();
    private readonly Dictionary<uint, List<GeometryModel3D>> _modelsByAttrSet = new();
    private readonly Dictionary<uint, List<GeometryModel3D>> _modelsByTransform = new();
    private readonly Dictionary<uint, List<GeometryModel3D>> _modelsByGeometry = new();

    private readonly DispatcherTimer _camAnimTimer;
    private Point3D _animFromPos, _animToPos;
    private Vector3D _animFromLook, _animToLook;
    private double _animProgress = 1.0;

    private I3R2ShowroomDocument? _doc;
    private PbCameraPreset _preset = PbCameraPreset.Lobby;
    private ShowroomRenderMode _renderMode = ShowroomRenderMode.Textured;

    // Free-orbit state
    private double _yaw = -0.62;
    private double _pitch = 0.14;
    private double _distance = 5.2;
    private Point3D _target = new(0.0, 1.05, 0.0);
    private Point _lastMouse;
    private bool _dragging;
    private bool _panning;

    public event Action<string>? CameraChanged;

    public bool ShowCharacterDummy { get; set; } = true;
    public bool ShowFloorGrid { get; set; } = true;
    public bool DoubleSided { get; set; } = true;

    public PbCameraPreset ActivePreset => _preset;
    public ShowroomRenderMode RenderMode
    {
        get => _renderMode;
        set { _renderMode = value; RebuildSceneGeometry(); }
    }

    // Exact poses verified from UI_Showroom_V12.i3Pack (Camera_Lobby / Shop / Clan + ZoomIn)
    public static readonly IReadOnlyDictionary<PbCameraPreset, CameraPose> PbPresets = new Dictionary<PbCameraPreset, CameraPose>
    {
        [PbCameraPreset.Lobby] = new()
        {
            Label = "Lobby",
            Position = new Point3D(-2.247, 0.757, 3.758),
            LookDirection = new Vector3D(0.763, 0.087, -0.640),
            Fov = 52.6
        },
        [PbCameraPreset.LobbyZoom] = new()
        {
            Label = "Lobby Zoom",
            Position = new Point3D(-0.693, 1.279, 1.583),
            LookDirection = new Vector3D(0.763, 0.087, -0.640),
            Fov = 52.6
        },
        [PbCameraPreset.Shop] = new()
        {
            Label = "Shop",
            Position = new Point3D(1.145, 0.854, 4.482),
            LookDirection = new Vector3D(0.087, 0.026, -0.996),
            Fov = 52.6
        },
        [PbCameraPreset.ShopZoom] = new()
        {
            Label = "Shop Zoom",
            Position = new Point3D(0.934, 1.446, 1.990),
            LookDirection = new Vector3D(0.000, 0.000, -1.000),
            Fov = 52.6
        },
        [PbCameraPreset.Clan] = new()
        {
            Label = "Clan",
            Position = new Point3D(-3.845, 0.744, 1.158),
            LookDirection = new Vector3D(0.998, 0.052, -0.015),
            Fov = 52.6
        },
        [PbCameraPreset.ClanZoom] = new()
        {
            Label = "Clan Zoom",
            Position = new Point3D(-1.466, 1.440, 0.464),
            LookDirection = new Vector3D(1.000, 0.000, 0.000),
            Fov = 52.6
        }
    };

    public ShowroomViewport3D(Viewport3D viewport)
    {
        _viewport = viewport;
        _camera = new PerspectiveCamera
        {
            FieldOfView = 52.6,
            NearPlaneDistance = 0.05,
            FarPlaneDistance = 1200.0,
            UpDirection = new Vector3D(0, 1, 0)
        };
        _viewport.Camera = _camera;

        SetupLights();
        BuildFloorGrid();
        BuildCharacterDummy();

        _root.Children.Add(_lightsGroup);
        _root.Children.Add(_sceneGroup);
        _root.Children.Add(_overlayGridGroup);
        _root.Children.Add(_overlayCharGroup);

        _viewport.Children.Clear();
        _viewport.Children.Add(new ModelVisual3D { Content = _root });

        _camAnimTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _camAnimTimer.Tick += CamAnimTimer_Tick;

        ApplyCameraPreset(PbCameraPreset.Lobby, animate: false);
    }

    public void AttachInputHandlers(UIElement surface)
    {
        surface.MouseDown += (_, e) =>
        {
            _lastMouse = e.GetPosition(surface);
            if (e.LeftButton == MouseButtonState.Pressed || e.RightButton == MouseButtonState.Pressed || e.MiddleButton == MouseButtonState.Pressed)
            {
                if (_preset != PbCameraPreset.FreeOrbit)
                {
                    SyncOrbitFromCurrentCamera();
                    _preset = PbCameraPreset.FreeOrbit;
                }
                _dragging = true;
                _panning = e.RightButton == MouseButtonState.Pressed || e.MiddleButton == MouseButtonState.Pressed || Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
                surface.CaptureMouse();
            }
        };

        surface.MouseUp += (_, _) =>
        {
            if (_dragging)
            {
                _dragging = false;
                _panning = false;
                surface.ReleaseMouseCapture();
            }
        };

        surface.MouseMove += (_, e) =>
        {
            if (!_dragging) return;
            Point cur = e.GetPosition(surface);
            double dx = cur.X - _lastMouse.X;
            double dy = cur.Y - _lastMouse.Y;
            _lastMouse = cur;

            if (_panning || Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
            {
                double panScale = _distance * 0.0018;
                var forward = _camera.LookDirection;
                if (forward.LengthSquared > 1e-8) forward.Normalize();
                var right = Vector3D.CrossProduct(forward, new Vector3D(0, 1, 0));
                if (right.LengthSquared > 1e-8) right.Normalize();
                var up = Vector3D.CrossProduct(right, forward);
                if (up.LengthSquared > 1e-8) up.Normalize();

                _target -= right * (dx * panScale);
                _target += up * (dy * panScale);
                UpdateOrbitCamera();
            }
            else
            {
                _yaw -= dx * 0.007;
                _pitch = Math.Clamp(_pitch + dy * 0.007, -1.40, 1.40);
                UpdateOrbitCamera();
            }
        };

        surface.MouseWheel += (_, e) =>
        {
            if (_preset != PbCameraPreset.FreeOrbit)
            {
                SyncOrbitFromCurrentCamera();
                _preset = PbCameraPreset.FreeOrbit;
            }
            _distance = Math.Clamp(_distance * (e.Delta > 0 ? 0.88 : 1.13), 0.4, 180.0);
            UpdateOrbitCamera();
        };
    }

    public void LoadDocument(I3R2ShowroomDocument? doc, bool resetCamera = true)
    {
        _doc = doc;
        _texCache.Clear();
        if (doc != null)
        {
            foreach (var tex in doc.Textures)
            {
                if (!tex.IsExternal && doc.ObjectsById.TryGetValue(tex.ObjectId, out var obj))
                {
                    var bmp = I3TextureCodec.DecodeToBitmap(obj.Payload);
                    if (bmp != null) _texCache[tex.ObjectId] = bmp;
                }
            }
        }

        RebuildSceneGeometry();
        UpdateOverlays();
        if (resetCamera)
            ApplyCameraPreset(PbCameraPreset.Lobby, animate: false);
    }

    public void InvalidateTexture(uint texObjId)
    {
        if (_doc == null) return;
        _texCache.Remove(texObjId);
        if (_doc.ObjectsById.TryGetValue(texObjId, out var obj) && obj.Payload.Length > 0)
        {
            var bmp = I3TextureCodec.DecodeToBitmap(obj.Payload);
            if (bmp != null) _texCache[texObjId] = bmp;
        }
        RebuildSceneGeometry();
    }

    public void RefreshScene()
    {
        RebuildSceneGeometry();
        UpdateOverlays();
    }

    public void ReloadAllTexturesAndRefresh()
    {
        if (_doc == null) return;
        foreach (var tex in _doc.Textures)
        {
            if (!tex.IsExternal && !_texCache.ContainsKey(tex.ObjectId) &&
                _doc.ObjectsById.TryGetValue(tex.ObjectId, out var obj))
            {
                var bmp = I3TextureCodec.DecodeToBitmap(obj.Payload);
                if (bmp != null) _texCache[tex.ObjectId] = bmp;
            }
        }
        RebuildSceneGeometry();
        UpdateOverlays();
    }

    public (Vector3 PosYUp, Vector3 LookYUp, double FovDeg) GetCurrentCameraPose()
    {
        var p = _camera.Position;
        var l = _camera.LookDirection;
        if (l.LengthSquared > 1e-8) l.Normalize();
        return (new Vector3((float)p.X, (float)p.Y, (float)p.Z),
                new Vector3((float)l.X, (float)l.Y, (float)l.Z),
                _camera.FieldOfView);
    }

    public void SetCustomCameraPose(Vector3 posYUp, Vector3 lookYUp, double fovDeg, string label)
    {
        _camAnimTimer.Stop();
        _animProgress = 1.0;
        _preset = PbCameraPreset.FreeOrbit;
        _camera.FieldOfView = Math.Clamp(fovDeg, 15.0, 120.0);
        _camera.Position = new Point3D(posYUp.X, posYUp.Y, posYUp.Z);
        var l = new Vector3D(lookYUp.X, lookYUp.Y, lookYUp.Z);
        if (l.LengthSquared > 1e-8) l.Normalize();
        _camera.LookDirection = l;
        NotifyCamera(label);
    }

    public void AnimateCameraTransition(Vector3 fromPosYUp, Vector3 fromLookYUp, Vector3 toPosYUp, Vector3 toLookYUp, double fovDeg, string label)
    {
        _preset = PbCameraPreset.FreeOrbit;
        _camera.FieldOfView = Math.Clamp(fovDeg, 15.0, 120.0);
        _animFromPos = new Point3D(fromPosYUp.X, fromPosYUp.Y, fromPosYUp.Z);
        _animFromLook = new Vector3D(fromLookYUp.X, fromLookYUp.Y, fromLookYUp.Z);
        if (_animFromLook.LengthSquared > 1e-8) _animFromLook.Normalize();
        _animToPos = new Point3D(toPosYUp.X, toPosYUp.Y, toPosYUp.Z);
        _animToLook = new Vector3D(toLookYUp.X, toLookYUp.Y, toLookYUp.Z);
        if (_animToLook.LengthSquared > 1e-8) _animToLook.Normalize();
        _animProgress = 0.0;
        _camAnimTimer.Start();
        NotifyCamera(label);
    }

    private Vector3? _standRightMarkerYUp;
    private Vector3? _standLeftMarkerYUp;

    public void SetWeaponStandMarkers(Vector3? rightPosYUp, Vector3? leftPosYUp)
    {
        _standRightMarkerYUp = rightPosYUp;
        _standLeftMarkerYUp = leftPosYUp;
        UpdateOverlays();
    }

    public void UpdateOverlays()
    {
        _overlayGridGroup.Children.Clear();
        if (ShowFloorGrid) BuildFloorGrid();

        _overlayCharGroup.Children.Clear();
        if (ShowCharacterDummy) BuildCharacterDummy();
        if (_standRightMarkerYUp.HasValue)
        {
            var p = _standRightMarkerYUp.Value;
            var matR = new EmissiveMaterial(new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B)));
            AddBox(_overlayCharGroup, new Point3D(p.X, p.Y, p.Z), new Vector3D(0.18, 0.18, 0.18), matR);
        }
        if (_standLeftMarkerYUp.HasValue)
        {
            var p = _standLeftMarkerYUp.Value;
            var matL = new EmissiveMaterial(new SolidColorBrush(Color.FromRgb(0x10, 0xB9, 0x81)));
            AddBox(_overlayCharGroup, new Point3D(p.X, p.Y, p.Z), new Vector3D(0.18, 0.18, 0.18), matL);
        }
    }

    public void ApplyCameraPreset(PbCameraPreset preset, bool animate = true)
    {
        _preset = preset;
        if (preset == PbCameraPreset.FreeOrbit)
        {
            _yaw = -0.58;
            _pitch = 0.22;
            _distance = 6.0;
            _target = new Point3D(0.0, 1.1, 0.0);
            UpdateOrbitCamera();
            return;
        }

        if (!PbPresets.TryGetValue(preset, out var pose)) return;
        _camera.FieldOfView = pose.Fov;

        if (!animate)
        {
            _camAnimTimer.Stop();
            _animProgress = 1.0;
            _camera.Position = pose.Position;
            _camera.LookDirection = pose.LookDirection;
            NotifyCamera(pose.Label);
            return;
        }

        _animFromPos = _camera.Position;
        _animFromLook = _camera.LookDirection;
        if (_animFromLook.LengthSquared > 1e-8) _animFromLook.Normalize();
        _animToPos = pose.Position;
        _animToLook = pose.LookDirection;
        if (_animToLook.LengthSquared > 1e-8) _animToLook.Normalize();
        _animProgress = 0.0;
        _camAnimTimer.Start();
        NotifyCamera(pose.Label);
    }

    private void CamAnimTimer_Tick(object? sender, EventArgs e)
    {
        _animProgress = Math.Min(1.0, _animProgress + 0.055);
        double t = 1.0 - Math.Pow(1.0 - _animProgress, 3.0); // cubic ease-out

        _camera.Position = new Point3D(
            _animFromPos.X + (_animToPos.X - _animFromPos.X) * t,
            _animFromPos.Y + (_animToPos.Y - _animFromPos.Y) * t,
            _animFromPos.Z + (_animToPos.Z - _animFromPos.Z) * t);

        var look = new Vector3D(
            _animFromLook.X + (_animToLook.X - _animFromLook.X) * t,
            _animFromLook.Y + (_animToLook.Y - _animFromLook.Y) * t,
            _animFromLook.Z + (_animToLook.Z - _animFromLook.Z) * t);
        if (look.LengthSquared > 1e-8) look.Normalize();
        _camera.LookDirection = look;

        if (_animProgress >= 1.0)
        {
            _camAnimTimer.Stop();
            NotifyCamera(PbPresets.TryGetValue(_preset, out var p) ? p.Label : "Orbit");
        }
    }

    private void SyncOrbitFromCurrentCamera()
    {
        var dir = _camera.LookDirection;
        if (dir.LengthSquared < 1e-8) dir = new Vector3D(0, 0, -1);
        dir.Normalize();

        _distance = 4.2;
        _target = _camera.Position + dir * _distance;
        Vector3D offset = _camera.Position - _target;
        double horiz = Math.Sqrt(offset.X * offset.X + offset.Z * offset.Z);
        _yaw = Math.Atan2(offset.X, offset.Z);
        _pitch = Math.Atan2(offset.Y, Math.Max(1e-5, horiz));
    }

    private void UpdateOrbitCamera()
    {
        double cp = Math.Cos(_pitch);
        double x = _target.X + _distance * cp * Math.Sin(_yaw);
        double y = _target.Y + _distance * Math.Sin(_pitch);
        double z = _target.Z + _distance * cp * Math.Cos(_yaw);
        _camera.Position = new Point3D(x, y, z);
        _camera.LookDirection = _target - _camera.Position;
        NotifyCamera("Free Orbit");
    }

    private void NotifyCamera(string label)
    {
        var p = _camera.Position;
        CameraChanged?.Invoke($"{label}  |  Pos ({p.X:0.00}, {p.Y:0.00}, {p.Z:0.00})  |  FOV {_camera.FieldOfView:0.0}°");
    }

    private void RebuildSceneGeometry()
    {
        _sceneGroup.Children.Clear();
        _modelsByAttrSet.Clear();
        _modelsByTransform.Clear();
        _modelsByGeometry.Clear();

        if (_doc == null) return;

        var matCache = new Dictionary<(uint texId, uint emisId, uint matId, bool blended, bool additive, ShowroomRenderMode mode), Material>();
        var camPos = new Vector3((float)_camera.Position.X, (float)_camera.Position.Y, (float)_camera.Position.Z);

        // Sort: 0 = opaque, 1 = alpha-tested, 2 = alpha-blended/additive (back-to-front) so WPF never clips behind transparent quads
        var orderedMeshes = _doc.DrawMeshes
            .Where(dm => IsMeshVisible(dm) && dm.Positions.Length > 0 && dm.Indices.Length >= 3)
            .Select(dm =>
            {
                int bucket = dm.IsBlended || dm.IsAdditive ? 2 : (dm.IsAlphaTested ? 1 : 0);
                Vector3 ctr = Vector3.Transform(dm.Positions[0], dm.WorldMatrix);
                float distSq = Vector3.DistanceSquared(ctr, camPos);
                return (dm, bucket, distSq);
            })
            .OrderBy(x => x.bucket)
            .ThenByDescending(x => x.bucket == 2 ? x.distSq : 0f)
            .ToList();

        foreach (var (dm, _, _) in orderedMeshes)
        {
            var mesh = new MeshGeometry3D();
            var world = dm.WorldMatrix;
            for (int i = 0; i < dm.Positions.Length; i++)
            {
                Vector3 wp = Vector3.Transform(dm.Positions[i], world);
                mesh.Positions.Add(new Point3D(wp.X, wp.Y, wp.Z));
                if (i < dm.Normals.Length)
                {
                    Vector3 wn = Vector3.TransformNormal(dm.Normals[i], world);
                    if (wn.LengthSquared() > 1e-6f) wn = Vector3.Normalize(wn);
                    mesh.Normals.Add(new Vector3D(wn.X, wn.Y, wn.Z));
                }
                if (i < dm.Uv0.Length)
                {
                    mesh.TextureCoordinates.Add(new Point(dm.Uv0[i].X, dm.Uv0[i].Y));
                }
            }
            for (int i = 0; i < dm.Indices.Length; i++)
                mesh.TriangleIndices.Add(dm.Indices[i]);
            mesh.Freeze();

            var key = (dm.DiffuseTexId, dm.EmissiveTexId, dm.MaterialAttrId, dm.IsBlended, dm.IsAdditive, _renderMode);
            if (!matCache.TryGetValue(key, out var mat))
            {
                mat = BuildMaterial(dm);
                mat.Freeze();
                matCache[key] = mat;
            }

            var model = new GeometryModel3D(mesh, mat)
            {
                BackMaterial = DoubleSided ? mat : null
            };
            _sceneGroup.Children.Add(model);
        }

        // Render native i3Particle emitters (fireworks, fireplace flames, smoke, snowfall sparkles)
        // as clean radial-alpha camera-facing billboards sorted back-to-front with ZERO black boxes!
        if (_renderMode != ShowroomRenderMode.ShadedClay && _doc.ParticlePreviews.Count > 0)
        {
            RenderParticlePreviews(camPos);
        }
    }

    private void RenderParticlePreviews(Vector3 camPos)
    {
        if (_doc == null) return;
        var camLook = new Vector3((float)_camera.LookDirection.X, (float)_camera.LookDirection.Y, (float)_camera.LookDirection.Z);
        if (camLook.LengthSquared() < 1e-6f) camLook = new Vector3(0, 0, -1);
        camLook = Vector3.Normalize(camLook);
        Vector3 right = Vector3.Normalize(Vector3.Cross(camLook, Vector3.UnitY));
        Vector3 up = Vector3.Normalize(Vector3.Cross(right, camLook));

        var orderedPtcls = _doc.ParticlePreviews
            .OrderByDescending(p => Vector3.DistanceSquared(p.WorldPosYUp, camPos))
            .ToList();

        foreach (var pt in orderedPtcls)
        {
            bool isFw = pt.Name.Contains("FW_", StringComparison.OrdinalIgnoreCase) || pt.Name.Contains("Firework", StringComparison.OrdinalIgnoreCase);
            bool isEmber = pt.Name.Contains("Ember", StringComparison.OrdinalIgnoreCase);
            bool isFireplaceFlame = pt.Name.Contains("Fireplace", StringComparison.OrdinalIgnoreCase) && !isEmber;
            bool isSmallFlame = !isFireplaceFlame && (pt.Name.Contains("Flame", StringComparison.OrdinalIgnoreCase) || pt.Name.Contains("Candle", StringComparison.OrdinalIgnoreCase) || pt.Name.Contains("Lantern", StringComparison.OrdinalIgnoreCase));
            bool isSmoke = pt.Name.Contains("Smoke", StringComparison.OrdinalIgnoreCase);
            bool isSparkle = pt.Name.Contains("2027", StringComparison.OrdinalIgnoreCase) || pt.Name.Contains("Sparkle", StringComparison.OrdinalIgnoreCase);
            bool isSnow = !isFw && !isEmber && !isFireplaceFlame && !isSmallFlame && !isSmoke && !isSparkle;

            if (isFw)
            {
                // Crisp colored multi-ray starburst trails (zero big white blobs!)
                var bmp = CreateAdditiveBurstBitmap(pt.Color, rays: 34, seed: (int)(pt.ParticleId * 37));
                float radius = Math.Clamp(pt.Speed * 0.68f + pt.Scale * 2.1f, 1.8f, 3.6f);
                AddBillboard(_sceneGroup, pt.WorldPosYUp, right, up, radius, bmp, opacity: 0.92);
            }
            else if (isFireplaceFlame)
            {
                // Multi-tongue organic flickering orange-yellow flame (non-boxy, clearly visible from Lobby & Shop!)
                var bmp = CreateOrganicFlameBitmap(pt.Color, seed: (int)(pt.ParticleId * 19));
                float baseR = Math.Clamp(pt.Scale * 1.65f, 0.28f, 0.72f);
                AddBillboard(_sceneGroup, pt.WorldPosYUp + new Vector3(0f, baseR * 0.38f, 0f), right, up, baseR, bmp, opacity: 0.94);
                AddBillboard(_sceneGroup, pt.WorldPosYUp + right * (baseR * 0.38f) + new Vector3(0f, baseR * 0.24f, 0f), right, up, baseR * 0.76f, bmp, opacity: 0.82);
                AddBillboard(_sceneGroup, pt.WorldPosYUp - right * (baseR * 0.36f) + new Vector3(0f, baseR * 0.22f, 0f), right, up, baseR * 0.72f, bmp, opacity: 0.80);
                AddBillboard(_sceneGroup, pt.WorldPosYUp + new Vector3(0f, baseR * 0.62f, 0f), right, up, baseR * 0.54f, bmp, opacity: 0.72);
            }
            else if (isEmber)
            {
                var bmp = CreateSoftGlowBitmap(pt.Color, coreWhite: false);
                var rng = new Random((int)pt.ParticleId + 77);
                for (int s = 0; s < 10; s++)
                {
                    Vector3 sp = pt.WorldPosYUp + new Vector3((float)(rng.NextDouble() - 0.5) * 0.72f, (float)rng.NextDouble() * 0.85f, (float)(rng.NextDouble() - 0.5) * 0.45f);
                    AddBillboard(_sceneGroup, sp, right, up, 0.026f + (float)rng.NextDouble() * 0.022f, bmp, opacity: 0.88);
                }
            }
            else if (isSmallFlame)
            {
                var bmp = CreateSoftGlowBitmap(pt.Color, coreWhite: false);
                float r = Math.Clamp(pt.Scale * 1.2f, 0.08f, 0.24f);
                AddBillboard(_sceneGroup, pt.WorldPosYUp, right, up, r, bmp, opacity: 0.72);
            }
            else if (isSmoke)
            {
                var bmp = CreateSoftGlowBitmap(new Vector4(0.62f, 0.68f, 0.80f, 1f), coreWhite: false);
                for (int s = 0; s < 3; s++)
                {
                    Vector3 sp = pt.WorldPosYUp + new Vector3(MathF.Sin(s * 1.4f) * 0.18f, s * 0.55f, MathF.Cos(s * 1.4f) * 0.14f);
                    AddBillboard(_sceneGroup, sp, right, up, 0.20f + s * 0.10f, bmp, opacity: 0.14 - s * 0.03);
                }
            }
            else if (isSparkle)
            {
                // Subtle delicate golden pinpoint glints around 2027 (zero confetti stars!)
                var bmp = CreateSoftGlowBitmap(new Vector4(1.0f, 0.82f, 0.28f, 1f), coreWhite: false);
                var rng = new Random((int)pt.ParticleId);
                for (int s = 0; s < 6; s++)
                {
                    Vector3 sp = pt.WorldPosYUp + new Vector3((float)(rng.NextDouble() - 0.5) * 5.4f, (float)(rng.NextDouble() - 0.5) * 1.8f, (float)(rng.NextDouble() - 0.5) * 1.0f);
                    AddBillboard(_sceneGroup, sp, right, up, 0.034f + (float)rng.NextDouble() * 0.026f, bmp, opacity: 0.48);
                }
            }
            else if (isSnow && pt.ParticleId % 3 == 0)
            {
                // Soft translucent miniature snow flakes (-40% size vs v3.2, low opacity, ZERO big star blobs!)
                var bmp = CreateSoftGlowBitmap(new Vector4(0.84f, 0.91f, 1.0f, 1f), coreWhite: false);
                var rng = new Random((int)pt.ParticleId + 2027);
                float szMul = Math.Clamp(pt.Scale * 4.5f, 0.24f, 0.48f);
                for (int s = 0; s < 8; s++)
                {
                    Vector3 sp = new((float)(rng.NextDouble() * 26.0 - 7.0), (float)(rng.NextDouble() * 8.5 + 0.6), (float)(rng.NextDouble() * -26.0 + 3.0));
                    AddBillboard(_sceneGroup, sp, right, up, (0.007f + (float)rng.NextDouble() * 0.006f) * szMul, bmp, opacity: 0.22);
                }
            }
        }
    }

    private static void AddBillboard(Model3DGroup g, Vector3 center, Vector3 right, Vector3 up, float halfSize, BitmapSource bmp, double opacity)
    {
        Vector3 p0 = center - right * halfSize - up * halfSize;
        Vector3 p1 = center + right * halfSize - up * halfSize;
        Vector3 p2 = center + right * halfSize + up * halfSize;
        Vector3 p3 = center - right * halfSize + up * halfSize;
        var mesh = new MeshGeometry3D();
        mesh.Positions.Add(new Point3D(p0.X, p0.Y, p0.Z));
        mesh.Positions.Add(new Point3D(p1.X, p1.Y, p1.Z));
        mesh.Positions.Add(new Point3D(p2.X, p2.Y, p2.Z));
        mesh.Positions.Add(new Point3D(p3.X, p3.Y, p3.Z));
        mesh.TextureCoordinates.Add(new Point(0, 1));
        mesh.TextureCoordinates.Add(new Point(1, 1));
        mesh.TextureCoordinates.Add(new Point(1, 0));
        mesh.TextureCoordinates.Add(new Point(0, 0));
        mesh.TriangleIndices.Add(0); mesh.TriangleIndices.Add(1); mesh.TriangleIndices.Add(2);
        mesh.TriangleIndices.Add(0); mesh.TriangleIndices.Add(2); mesh.TriangleIndices.Add(3);
        mesh.Freeze();

        var brush = new ImageBrush(bmp) { Opacity = opacity, Stretch = Stretch.Fill };
        brush.Freeze();
        var mat = new EmissiveMaterial(brush);
        mat.Freeze();
        g.Children.Add(new GeometryModel3D(mesh, mat) { BackMaterial = mat });
    }

    private static BitmapSource CreateSoftGlowBitmap(Vector4 col, bool coreWhite)
    {
        const int sz = 64;
        byte[] px = new byte[sz * sz * 4];
        float half = sz * 0.5f;
        for (int y = 0; y < sz; y++)
        {
            for (int x = 0; x < sz; x++)
            {
                float dx = (x - half + 0.5f) / half;
                float dy = (y - half + 0.5f) / half;
                float r = MathF.Sqrt(dx * dx + dy * dy);
                float a = MathF.Max(0f, 1f - r);
                a = a * a * a;
                float wh = coreWhite ? MathF.Pow(MathF.Max(0f, 1f - r * 1.9f), 2f) : 0f;
                float cr = Math.Clamp(col.X + wh * (1f - col.X), 0f, 1f);
                float cg = Math.Clamp(col.Y + wh * (1f - col.Y), 0f, 1f);
                float cb = Math.Clamp(col.Z + wh * (1f - col.Z), 0f, 1f);
                int o = (y * sz + x) * 4;
                // Premultiplied Pbgra32 for clean zero-black-box WPF alpha
                px[o + 0] = (byte)(cb * a * 255f);
                px[o + 1] = (byte)(cg * a * 255f);
                px[o + 2] = (byte)(cr * a * 255f);
                px[o + 3] = (byte)(a * 255f);
            }
        }
        var bmp = BitmapSource.Create(sz, sz, 96, 96, PixelFormats.Pbgra32, null, px, sz * 4);
        bmp.Freeze();
        return bmp;
    }

    private static BitmapSource CreateAdditiveBurstBitmap(Vector4 col, int rays, int seed)
    {
        const int sz = 128;
        float[] accR = new float[sz * sz];
        float[] accG = new float[sz * sz];
        float[] accB = new float[sz * sz];
        var rng = new Random(seed);
        float cx = sz * 0.5f, cy = sz * 0.5f;

        void Splat(float px, float py, float rad, float r, float g, float b, float strength)
        {
            int x0 = Math.Max(0, (int)(px - rad - 1)), x1 = Math.Min(sz - 1, (int)(px + rad + 1));
            int y0 = Math.Max(0, (int)(py - rad - 1)), y1 = Math.Min(sz - 1, (int)(py + rad + 1));
            for (int y = y0; y <= y1; y++)
            {
                for (int x = x0; x <= x1; x++)
                {
                    float d = MathF.Sqrt((x - px) * (x - px) + (y - py) * (y - py)) / rad;
                    if (d >= 1f) continue;
                    float fall = (1f - d) * (1f - d) * strength;
                    int idx = y * sz + x;
                    accR[idx] += r * fall;
                    accG[idx] += g * fall;
                    accB[idx] += b * fall;
                }
            }
        }

        // Subtle colored center flash (NO giant white core blob!)
        Splat(cx, cy, 8.5f, col.X, col.Y, col.Z, 0.45f);
        Splat(cx, cy, 3.6f, Math.Min(1f, col.X + 0.35f), Math.Min(1f, col.Y + 0.35f), Math.Min(1f, col.Z + 0.35f), 0.72f);

        for (int i = 0; i < rays; i++)
        {
            float ang = (MathF.PI * 2f * i / rays) + (float)(rng.NextDouble() - 0.5) * 0.14f;
            float len = 34f + (float)rng.NextDouble() * 23f;
            float droop = 4f + (float)rng.NextDouble() * 7f;
            for (int s = 2; s <= 14; s++)
            {
                float f = s / 14f;
                float px = cx + MathF.Cos(ang) * len * f;
                float py = cy + MathF.Sin(ang) * len * f + droop * f * f;
                float r = Math.Min(1f, col.X * (0.88f + 0.18f * f));
                float g = Math.Min(1f, col.Y * (0.88f + 0.18f * f));
                float b = Math.Min(1f, col.Z * (0.88f + 0.18f * f));
                Splat(px, py, 1.55f - f * 0.35f, r, g, b, (0.28f + 0.62f * f));
            }
            float tx = cx + MathF.Cos(ang) * len;
            float ty = cy + MathF.Sin(ang) * len + droop;
            Splat(tx, ty, 1.85f, Math.Min(1f, col.X + 0.25f), Math.Min(1f, col.Y + 0.25f), Math.Min(1f, col.Z + 0.25f), 0.95f);
        }

        byte[] outPx = new byte[sz * sz * 4];
        for (int i = 0; i < sz * sz; i++)
        {
            float r = Math.Clamp(accR[i], 0f, 1f);
            float g = Math.Clamp(accG[i], 0f, 1f);
            float b = Math.Clamp(accB[i], 0f, 1f);
            float a = MathF.Max(r, MathF.Max(g, b));
            int o = i * 4;
            outPx[o + 0] = (byte)(b * 255f);
            outPx[o + 1] = (byte)(g * 255f);
            outPx[o + 2] = (byte)(r * 255f);
            outPx[o + 3] = (byte)(a * 255f);
        }
        var bmp = BitmapSource.Create(sz, sz, 96, 96, PixelFormats.Pbgra32, null, outPx, sz * 4);
        bmp.Freeze();
        return bmp;
    }

    private static BitmapSource CreateOrganicFlameBitmap(Vector4 col, int seed)
    {
        const int sz = 64;
        byte[] px = new byte[sz * sz * 4];
        var rng = new Random(seed);
        float lean = (float)(rng.NextDouble() - 0.5) * 0.22f;
        for (int y = 0; y < sz; y++)
        {
            // v=0 at bottom of flame, v=1 at flame tip
            float v = 1f - (y / (float)(sz - 1));
            float halfW = MathF.Pow(MathF.Sin(v * MathF.PI), 0.72f) * (1f - 0.45f * v) * 0.44f;
            float sway = MathF.Sin(v * 6.0f + seed) * 0.08f * v + lean * v;
            for (int x = 0; x < sz; x++)
            {
                float u = (x / (float)(sz - 1)) - 0.5f - sway;
                float normX = halfW > 0.01f ? MathF.Abs(u) / halfW : 2f;
                float edge = MathF.Max(0f, 1f - normX * normX);
                float vert = v < 0.10f ? v / 0.10f : MathF.Pow(MathF.Max(0f, 1f - MathF.Pow(v, 1.55f)), 0.75f);
                float a = Math.Clamp(edge * vert * 1.15f, 0f, 1f);
                float core = Math.Clamp(MathF.Pow(MathF.Max(0f, 1f - normX * 1.55f), 2f) * MathF.Max(0f, 1f - v * 1.35f), 0f, 1f);
                float cr = Math.Clamp(col.X * 0.95f + core * 0.35f, 0f, 1f);
                float cg = Math.Clamp(col.Y * 0.78f + core * 0.55f, 0f, 1f);
                float cb = Math.Clamp(col.Z * 0.55f + core * 0.32f, 0f, 1f);
                int o = (y * sz + x) * 4;
                px[o + 0] = (byte)(cb * a * 255f);
                px[o + 1] = (byte)(cg * a * 255f);
                px[o + 2] = (byte)(cr * a * 255f);
                px[o + 3] = (byte)(a * 255f);
            }
        }
        var bmp = BitmapSource.Create(sz, sz, 96, 96, PixelFormats.Pbgra32, null, px, sz * 4);
        bmp.Freeze();
        return bmp;
    }

    private bool IsMeshVisible(ShowroomDrawMesh dm)
    {
        if (_doc == null) return true;
        if (dm.GeometryId != 0 && _doc.NodesById.TryGetValue(dm.GeometryId, out var gn) && !gn.IsVisible) return false;
        if (dm.AttrSetId != 0 && _doc.NodesById.TryGetValue(dm.AttrSetId, out var an) && !an.IsVisible) return false;
        if (dm.TransformId != 0 && _doc.NodesById.TryGetValue(dm.TransformId, out var tn) && !tn.IsVisible) return false;
        return true;
    }

    private Material BuildMaterial(ShowroomDrawMesh dm)
    {
        if (_renderMode == ShowroomRenderMode.ShadedClay)
        {
            return new DiffuseMaterial(new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8)));
        }

        Color diffColor = Color.FromRgb(0xE2, 0xE8, 0xF0);
        Color emisColor = Colors.Black;
        if (_doc != null && dm.MaterialAttrId != 0 && _doc.TryReadMaterial(dm.MaterialAttrId, out var mv))
        {
            diffColor = Color.FromScRgb(Math.Clamp(mv.Diffuse.W, 0.15f, 1f), Math.Clamp(mv.Diffuse.X, 0f, 1f), Math.Clamp(mv.Diffuse.Y, 0f, 1f), Math.Clamp(mv.Diffuse.Z, 0f, 1f));
            emisColor = Color.FromScRgb(1f, Math.Clamp(mv.Emissive.X, 0f, 1f), Math.Clamp(mv.Emissive.Y, 0f, 1f), Math.Clamp(mv.Emissive.Z, 0f, 1f));
        }

        if (_renderMode == ShowroomRenderMode.DiffuseFlat || dm.DiffuseTexId == 0 || !_texCache.TryGetValue(dm.DiffuseTexId, out var bmp))
        {
            var grpFlat = new MaterialGroup();
            grpFlat.Children.Add(new DiffuseMaterial(new SolidColorBrush(diffColor)));
            if (emisColor.R > 4 || emisColor.G > 4 || emisColor.B > 4)
                grpFlat.Children.Add(new EmissiveMaterial(new SolidColorBrush(emisColor)));
            return grpFlat;
        }

        // For additive meshes in WPF Viewport3D, convert black background -> pure transparent Pbgra32 & render Emissive ONLY (zero black boxes!)
        if (dm.IsAdditive)
        {
            var addBmp = ConvertToAdditivePbgra32(bmp);
            var addBrush = new ImageBrush(addBmp)
            {
                TileMode = TileMode.Tile,
                ViewportUnits = BrushMappingMode.Absolute,
                Viewport = new Rect(0, 0, 1, 1),
                Stretch = Stretch.Fill,
                Opacity = 0.92
            };
            addBrush.Freeze();
            return new EmissiveMaterial(addBrush);
        }

        BitmapSource renderBmp = dm.IsBlended || dm.IsAlphaTested ? EnsurePremultiplied(bmp) : bmp;
        var brush = new ImageBrush(renderBmp)
        {
            TileMode = TileMode.Tile,
            ViewportUnits = BrushMappingMode.Absolute,
            Viewport = new Rect(0, 0, 1, 1),
            Stretch = Stretch.Fill
        };
        brush.Freeze();

        var grp = new MaterialGroup();
        grp.Children.Add(new DiffuseMaterial(brush));
        if (dm.EmissiveTexId != 0 && _texCache.TryGetValue(dm.EmissiveTexId, out var emBmp))
        {
            var emBrush = new ImageBrush(ConvertToAdditivePbgra32(emBmp))
            {
                TileMode = TileMode.Tile,
                ViewportUnits = BrushMappingMode.Absolute,
                Viewport = new Rect(0, 0, 1, 1),
                Stretch = Stretch.Fill,
                Opacity = 0.88
            };
            emBrush.Freeze();
            grp.Children.Add(new EmissiveMaterial(emBrush));
        }
        else if (emisColor.R > 6 || emisColor.G > 6 || emisColor.B > 6)
        {
            grp.Children.Add(new EmissiveMaterial(new SolidColorBrush(emisColor)));
        }
        return grp;
    }

    private static BitmapSource EnsurePremultiplied(BitmapSource src)
    {
        if (src.Format == PixelFormats.Pbgra32) return src;
        var conv = new FormatConvertedBitmap(src, PixelFormats.Pbgra32, null, 0);
        conv.Freeze();
        return conv;
    }

    private static BitmapSource ConvertToAdditivePbgra32(BitmapSource src)
    {
        var bgraSrc = src.Format == PixelFormats.Bgra32 ? src : new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0);
        int w = bgraSrc.PixelWidth, h = bgraSrc.PixelHeight;
        byte[] buf = new byte[w * h * 4];
        bgraSrc.CopyPixels(buf, w * 4, 0);
        for (int i = 0; i < buf.Length; i += 4)
        {
            float aSrc = buf[i + 3] / 255f;
            byte b = (byte)(buf[i + 0] * aSrc);
            byte g = (byte)(buf[i + 1] * aSrc);
            byte r = (byte)(buf[i + 2] * aSrc);
            byte lumA = Math.Max(r, Math.Max(g, b));
            buf[i + 0] = b;
            buf[i + 1] = g;
            buf[i + 2] = r;
            buf[i + 3] = lumA;
        }
        var res = BitmapSource.Create(w, h, 96, 96, PixelFormats.Pbgra32, null, buf, w * 4);
        res.Freeze();
        return res;
    }

    private void SetupLights()
    {
        _lightsGroup.Children.Add(new AmbientLight(Color.FromRgb(0x96, 0xA2, 0xB2)));
        _lightsGroup.Children.Add(new DirectionalLight(Color.FromRgb(0xE8, 0xF0, 0xFA), new Vector3D(-0.45, -0.75, -0.55)));
        _lightsGroup.Children.Add(new DirectionalLight(Color.FromRgb(0x7C, 0xB4, 0xE8), new Vector3D(0.55, -0.25, 0.70)));
    }

    private void BuildFloorGrid()
    {
        var gridMat = new EmissiveMaterial(new SolidColorBrush(Color.FromArgb(0x66, 0x38, 0xBD, 0xF8)));
        var axisXMat = new EmissiveMaterial(new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44)));
        var axisZMat = new EmissiveMaterial(new SolidColorBrush(Color.FromRgb(0x10, 0xB9, 0x81)));

        const int half = 6;
        for (int i = -half; i <= half; i++)
        {
            Material m = i == 0 ? axisZMat : gridMat;
            AddBeam(_overlayGridGroup, new Point3D(i, 0.005, -half), new Point3D(i, 0.005, half), i == 0 ? 0.010 : 0.005, m);
            Material m2 = i == 0 ? axisXMat : gridMat;
            AddBeam(_overlayGridGroup, new Point3D(-half, 0.005, i), new Point3D(half, 0.005, i), i == 0 ? 0.010 : 0.005, m2);
        }
    }

    private void BuildCharacterDummy()
    {
        // Point Blank 1.75m character reference standing at origin (0, 0, 0) + Weapon Stand plinth
        var bodyMat = new DiffuseMaterial(new SolidColorBrush(Color.FromArgb(0xAA, 0x38, 0xBD, 0xF8)));
        var headMat = new DiffuseMaterial(new SolidColorBrush(Color.FromArgb(0xCC, 0x7D, 0xD3, 0xFC)));
        var standMat = new EmissiveMaterial(new SolidColorBrush(Color.FromArgb(0x99, 0xF5, 0x9E, 0x0B)));

        // Pedestal ring at Y=0
        AddBox(_overlayCharGroup, new Point3D(0, 0.015, 0), new Vector3D(0.75, 0.03, 0.75), standMat);
        // Legs (0.03..0.88m)
        AddBox(_overlayCharGroup, new Point3D(-0.11, 0.45, 0), new Vector3D(0.14, 0.84, 0.16), bodyMat);
        AddBox(_overlayCharGroup, new Point3D(0.11, 0.45, 0), new Vector3D(0.14, 0.84, 0.16), bodyMat);
        // Torso (0.88..1.46m)
        AddBox(_overlayCharGroup, new Point3D(0, 1.17, 0), new Vector3D(0.42, 0.58, 0.22), bodyMat);
        // Arms
        AddBox(_overlayCharGroup, new Point3D(-0.28, 1.15, 0.04), new Vector3D(0.11, 0.52, 0.12), bodyMat);
        AddBox(_overlayCharGroup, new Point3D(0.28, 1.15, 0.04), new Vector3D(0.11, 0.52, 0.12), bodyMat);
        // Head (1.48..1.75m)
        AddBox(_overlayCharGroup, new Point3D(0, 1.615, 0), new Vector3D(0.20, 0.25, 0.22), headMat);
    }

    private static void AddBox(Model3DGroup g, Point3D c, Vector3D s, Material mat)
    {
        double hx = s.X * 0.5, hy = s.Y * 0.5, hz = s.Z * 0.5;
        var p = new Point3D[]
        {
            new(c.X - hx, c.Y - hy, c.Z - hz), new(c.X + hx, c.Y - hy, c.Z - hz),
            new(c.X + hx, c.Y + hy, c.Z - hz), new(c.X - hx, c.Y + hy, c.Z - hz),
            new(c.X - hx, c.Y - hy, c.Z + hz), new(c.X + hx, c.Y - hy, c.Z + hz),
            new(c.X + hx, c.Y + hy, c.Z + hz), new(c.X - hx, c.Y + hy, c.Z + hz)
        };
        var mesh = new MeshGeometry3D();
        foreach (var pt in p) mesh.Positions.Add(pt);
        int[] tris = { 0,2,1, 0,3,2, 4,5,6, 4,6,7, 0,1,5, 0,5,4, 2,3,7, 2,7,6, 0,4,7, 0,7,3, 1,2,6, 1,6,5 };
        foreach (int idx in tris) mesh.TriangleIndices.Add(idx);
        mesh.Freeze();
        g.Children.Add(new GeometryModel3D(mesh, mat) { BackMaterial = mat });
    }

    private static void AddBeam(Model3DGroup g, Point3D a, Point3D b, double r, Material mat)
    {
        Vector3D d = b - a;
        double len = d.Length;
        if (len < 1e-5) return;
        d /= len;
        Vector3D up = Math.Abs(d.Y) < 0.9 ? new Vector3D(0, 1, 0) : new Vector3D(1, 0, 0);
        Vector3D u = Vector3D.CrossProduct(d, up); u.Normalize();
        Vector3D v = Vector3D.CrossProduct(d, u); v.Normalize();

        var mesh = new MeshGeometry3D();
        for (int s = 0; s < 4; s++)
        {
            double ang = s * (Math.PI * 0.5);
            Vector3D off = (u * Math.Cos(ang) + v * Math.Sin(ang)) * r;
            mesh.Positions.Add(a + off);
            mesh.Positions.Add(b + off);
        }
        for (int s = 0; s < 4; s++)
        {
            int n = (s + 1) % 4;
            mesh.TriangleIndices.Add(s * 2); mesh.TriangleIndices.Add(n * 2); mesh.TriangleIndices.Add(s * 2 + 1);
            mesh.TriangleIndices.Add(s * 2 + 1); mesh.TriangleIndices.Add(n * 2); mesh.TriangleIndices.Add(n * 2 + 1);
        }
        mesh.Freeze();
        g.Children.Add(new GeometryModel3D(mesh, mat) { BackMaterial = mat });
    }
}
