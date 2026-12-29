using System.IO;
using System.Numerics;
using System.Text;

namespace PBShowroomStudio.Core;

public sealed class ShowroomRigCatalogEntry
{
    public string FileName { get; init; } = string.Empty;
    public bool IsWeaponStand { get; init; }
    public bool HasCustomOverride { get; init; }
    public string CustomPath { get; init; } = string.Empty;
    public string DisplayLine =>
        (IsWeaponStand ? "[STAND] " : "[CAM] ") + FileName + (HasCustomOverride ? "  (Custom\\)" : string.Empty);
}

public sealed class TransformSequenceTrack
{
    public uint ObjectId { get; init; }
    public string Name { get; init; } = string.Empty;
    public int KeyCount { get; init; }
    public float Duration { get; set; }
    public Vector3[] PositionsZUp { get; init; } = Array.Empty<Vector3>();
    public Quaternion[] RotationsZUp { get; init; } = Array.Empty<Quaternion>();
    public Vector3[] Scales { get; init; } = Array.Empty<Vector3>();
    public float[] Times { get; init; } = Array.Empty<float>();
}

public sealed class CameraRigDocument
{
    public string FileName { get; init; } = string.Empty;
    public bool IsFromCustomOverride { get; init; }
    public I3R2ShowroomDocument RawDoc { get; init; } = null!;
    public uint CameraObjId { get; init; }
    public float FovDeg { get; set; } = 52.6f;
    public float NearPlane { get; set; } = 1.0f;
    public float FarPlane { get; set; } = 1000.0f;
    public List<TransformSequenceTrack> Tracks { get; } = new();
}

/// <summary>
/// Reads and edits Point Blank UI_Showroom_V12 Camera_*.I3S and Weapon_Stand.i3s rigs.
/// Reads Custom\Gui\Showroom\<File> first if overridden, otherwise extracts natively from UI_Showroom_V12.i3Pack.
/// Saves non-destructively to Custom\Gui\Showroom\ for immediate ClientProxy [AssetRedirect] testing.
/// </summary>
public static class ShowroomRigEditor
{
    public static string V12PackPath => Path.Combine(ShowroomLibraryService.DefaultGameDir, @"Pack\UI_Showroom_V12.i3Pack");
    public static string CustomShowroomDir => Path.Combine(ShowroomLibraryService.DefaultGameDir, @"Custom\Gui\Showroom");

    private static Dictionary<string, byte[]>? _v12Cache;

    private static Dictionary<string, byte[]> GetV12PackFiles()
    {
        if (_v12Cache != null) return _v12Cache;
        _v12Cache = Pfn3Cipher.ExtractPfn3Pack(V12PackPath);
        return _v12Cache;
    }

    public static List<ShowroomRigCatalogEntry> ListRigFiles()
    {
        var files = GetV12PackFiles();
        var list = new List<ShowroomRigCatalogEntry>();
        foreach (string name in files.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
        {
            bool isCam = name.StartsWith("Camera_", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".i3s", StringComparison.OrdinalIgnoreCase);
            bool isStand = name.Equals("Weapon_Stand.i3s", StringComparison.OrdinalIgnoreCase);
            if (!isCam && !isStand) continue;

            string customPath = Path.Combine(CustomShowroomDir, name);
            list.Add(new ShowroomRigCatalogEntry
            {
                FileName = name,
                IsWeaponStand = isStand,
                HasCustomOverride = File.Exists(customPath),
                CustomPath = customPath
            });
        }
        return list;
    }

    public static CameraRigDocument LoadRig(string fileName, bool ignoreCustomOverride = false)
    {
        string customPath = Path.Combine(CustomShowroomDir, fileName);
        bool fromCustom = !ignoreCustomOverride && File.Exists(customPath);

        byte[] raw;
        if (fromCustom)
        {
            raw = File.ReadAllBytes(customPath);
        }
        else
        {
            var pack = GetV12PackFiles();
            if (!pack.TryGetValue(fileName, out byte[]? packed))
                throw new FileNotFoundException($"'{fileName}' tidak ditemukan di UI_Showroom_V12.i3Pack.");
            raw = (byte[])packed.Clone();
        }

        var doc = I3R2ShowroomDocument.Parse(raw);
        uint camOid = 0;
        float fovDeg = 52.6f, nearP = 1.0f, farP = 1000.0f;

        var camObj = doc.Objects.FirstOrDefault(o => o.ClassName == "i3Camera");
        if (camObj != null && camObj.Payload.Length >= 37)
        {
            camOid = camObj.ObjectId;
            int nlen = camObj.Payload[0];
            int fOff = 1 + nlen + 16 + 8; // name + INF2(16) + matOid/pad(8) = 25
            if (fOff + 12 <= camObj.Payload.Length)
            {
                fovDeg = BitConverter.ToSingle(camObj.Payload, fOff + 0) * (180f / MathF.PI);
                nearP = BitConverter.ToSingle(camObj.Payload, fOff + 4);
                farP = BitConverter.ToSingle(camObj.Payload, fOff + 8);
            }
        }

        var rig = new CameraRigDocument
        {
            FileName = fileName,
            IsFromCustomOverride = fromCustom,
            RawDoc = doc,
            CameraObjId = camOid,
            FovDeg = fovDeg,
            NearPlane = nearP,
            FarPlane = farP
        };

        foreach (var obj in doc.Objects.Where(o => o.ClassName == "i3TransformSequence"))
        {
            var trk = ParseTransformSequence(obj);
            if (trk != null) rig.Tracks.Add(trk);
        }
        return rig;
    }

    /// <summary>
    /// Updates camera FOV/Near/Far, interpolates start->end pose across all keyframes in the track,
    /// rescales timestamps to the new duration, and syncs the base i3MatrixObject.
    /// </summary>
    public static void ApplyCameraTrackEdits(
        CameraRigDocument rig,
        TransformSequenceTrack track,
        Vector3 startPosZUp,
        Quaternion startRotZUp,
        Vector3 endPosZUp,
        Quaternion endRotZUp,
        float durationSeconds)
    {
        float dur = Math.Clamp(durationSeconds, 0.01f, 30.0f);
        track.Duration = dur;

        int n = track.KeyCount;
        for (int i = 0; i < n; i++)
        {
            float t = n > 1 ? (float)i / (n - 1) : 0f;
            track.PositionsZUp[i] = Vector3.Lerp(startPosZUp, endPosZUp, t);
            track.RotationsZUp[i] = Quaternion.Normalize(Quaternion.Slerp(startRotZUp, endRotZUp, t));
            track.Times[i] = t * dur;
        }

        WriteTransformSequence(rig.RawDoc, track);

        // Sync i3Camera parameters if present
        if (rig.CameraObjId != 0 && rig.RawDoc.ObjectsById.TryGetValue(rig.CameraObjId, out var camObj))
        {
            int nlen = camObj.Payload[0];
            int fOff = 1 + nlen + 16 + 8;
            if (fOff + 12 <= camObj.Payload.Length)
            {
                float fovRad = Math.Clamp(rig.FovDeg, 15f, 120f) * (MathF.PI / 180f);
                BitConverter.GetBytes(fovRad).CopyTo(camObj.Payload, fOff + 0);
                BitConverter.GetBytes(Math.Max(0.01f, rig.NearPlane)).CopyTo(camObj.Payload, fOff + 4);
                BitConverter.GetBytes(Math.Max(10f, rig.FarPlane)).CopyTo(camObj.Payload, fOff + 8);
            }
        }

        // Sync corresponding i3Transform's static i3MatrixObject with frame 0 pose
        var matchingTf = rig.RawDoc.SceneNodes.FirstOrDefault(node =>
            node.ClassName == "i3Transform" && node.Name.Equals(track.Name, StringComparison.OrdinalIgnoreCase));
        if (matchingTf != null && matchingTf.MatrixObjId != 0)
        {
            rig.RawDoc.WriteMatrixObjectTranslation(matchingTf.MatrixObjId, startPosZUp);
        }
    }

    /// <summary>
    /// Translates all keyframes of a Weapon_Stand dummy track (Dummy_Right / Dummy_Left) and updates its scale & duration.
    /// </summary>
    public static void ApplyWeaponStandTrackEdits(
        CameraRigDocument rig,
        TransformSequenceTrack track,
        Vector3 newPosZUp,
        float uniformScale,
        float durationSeconds)
    {
        float dur = Math.Clamp(durationSeconds, 0.1f, 30.0f);
        float sc = Math.Clamp(uniformScale, 0.05f, 10.0f);
        track.Duration = dur;

        int n = track.KeyCount;
        for (int i = 0; i < n; i++)
        {
            float t = n > 1 ? (float)i / (n - 1) : 0f;
            track.PositionsZUp[i] = newPosZUp;
            track.Scales[i] = new Vector3(sc, sc, sc);
            track.Times[i] = t * dur;
        }

        WriteTransformSequence(rig.RawDoc, track);

        var matchingTf = rig.RawDoc.SceneNodes.FirstOrDefault(node =>
            node.ClassName == "i3Transform" && node.Name.Equals(track.Name, StringComparison.OrdinalIgnoreCase));
        if (matchingTf != null && matchingTf.MatrixObjId != 0)
        {
            rig.RawDoc.WriteMatrixObjectTranslation(matchingTf.MatrixObjId, newPosZUp);
        }
    }

    public static string SaveToCustomOverride(CameraRigDocument rig)
    {
        Directory.CreateDirectory(CustomShowroomDir);
        string dest = Path.Combine(CustomShowroomDir, rig.FileName);
        rig.RawDoc.Save(dest, createBackup: true);
        return dest;
    }

    public static bool DeleteCustomOverride(string fileName)
    {
        string path = Path.Combine(CustomShowroomDir, fileName);
        if (!File.Exists(path)) return false;
        File.Delete(path);
        return true;
    }

    // -----------------------------------------------------------------------
    // Coordinate Conversions: PB Z-Up Camera Pose <-> Viewport Y-Up Pose
    // Root matrix maps Z-Up (x, y, z) -> Y-Up (-x, z, y)
    // -----------------------------------------------------------------------
    public static (Vector3 PosYUp, Vector3 LookYUp) CameraPoseToViewportYUp(Vector3 posZUp, Quaternion rotZUp)
    {
        var q = Quaternion.Normalize(rotZUp);
        float x = q.X, y = q.Y, z = q.Z, w = q.W;
        // Row 2 of D3D row-major rotation matrix = local +Z axis; camera looks along local -Z
        Vector3 lookZ = new(
            -(2f * (x * z + y * w)),
            -(2f * (y * z - x * w)),
            -(1f - 2f * (x * x + y * y)));
        Vector3 posY = new(-posZUp.X, posZUp.Z, posZUp.Y);
        Vector3 lookY = Vector3.Normalize(new Vector3(-lookZ.X, lookZ.Z, lookZ.Y));
        return (posY, lookY);
    }

    public static (Vector3 PosZUp, Quaternion RotZUp) ViewportYUpToCameraPose(Vector3 posYUp, Vector3 lookYUp)
    {
        Vector3 posZ = new(-posYUp.X, posYUp.Z, posYUp.Y);
        Vector3 lookY = lookYUp.LengthSquared() > 1e-8f ? Vector3.Normalize(lookYUp) : new Vector3(0, 0, -1);
        Vector3 lookZ = Vector3.Normalize(new Vector3(-lookY.X, lookY.Z, lookY.Y));

        // Build orthonormal basis in Z-Up: local -Z = lookZ => row2 = -lookZ, local +Y near world +Z
        Vector3 zAxis = -lookZ;
        Vector3 worldUp = MathF.Abs(zAxis.Z) < 0.99f ? Vector3.UnitZ : Vector3.UnitY;
        Vector3 xAxis = Vector3.Normalize(Vector3.Cross(worldUp, zAxis));
        Vector3 yAxis = Vector3.Cross(zAxis, xAxis);

        var m = new Matrix4x4(
            xAxis.X, xAxis.Y, xAxis.Z, 0,
            yAxis.X, yAxis.Y, yAxis.Z, 0,
            zAxis.X, zAxis.Y, zAxis.Z, 0,
            0, 0, 0, 1);
        return (posZ, Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(m)));
    }

    public static Vector3 ZUpToYUp(Vector3 p) => new(-p.X, p.Z, p.Y);

    private static TransformSequenceTrack? ParseTransformSequence(I3R2ObjectRecord obj)
    {
        byte[] b = obj.Payload;
        if (b.Length < 24) return null;
        int nlen = b[0];
        if (1 + nlen + 22 > b.Length) return null;
        string name = Encoding.ASCII.GetString(b, 1, nlen);
        int p = 1 + nlen;
        int kcnt = (int)BitConverter.ToUInt32(b, p + 10);
        float dur = BitConverter.ToSingle(b, p + 18);
        int tOff = p + 22;
        int rOff = tOff + kcnt * 12;
        int sOff = rOff + kcnt * 16;
        int tmOff = sOff + kcnt * 12;
        if (kcnt <= 0 || tmOff + kcnt * 4 > b.Length) return null;

        var pos = new Vector3[kcnt];
        var rot = new Quaternion[kcnt];
        var scl = new Vector3[kcnt];
        var tms = new float[kcnt];
        for (int i = 0; i < kcnt; i++)
        {
            pos[i] = new Vector3(
                BitConverter.ToSingle(b, tOff + i * 12 + 0),
                BitConverter.ToSingle(b, tOff + i * 12 + 4),
                BitConverter.ToSingle(b, tOff + i * 12 + 8));
            rot[i] = new Quaternion(
                BitConverter.ToSingle(b, rOff + i * 16 + 0),
                BitConverter.ToSingle(b, rOff + i * 16 + 4),
                BitConverter.ToSingle(b, rOff + i * 16 + 8),
                BitConverter.ToSingle(b, rOff + i * 16 + 12));
            scl[i] = new Vector3(
                BitConverter.ToSingle(b, sOff + i * 12 + 0),
                BitConverter.ToSingle(b, sOff + i * 12 + 4),
                BitConverter.ToSingle(b, sOff + i * 12 + 8));
            tms[i] = BitConverter.ToSingle(b, tmOff + i * 4);
        }

        return new TransformSequenceTrack
        {
            ObjectId = obj.ObjectId,
            Name = name,
            KeyCount = kcnt,
            Duration = dur,
            PositionsZUp = pos,
            RotationsZUp = rot,
            Scales = scl,
            Times = tms
        };
    }

    private static void WriteTransformSequence(I3R2ShowroomDocument doc, TransformSequenceTrack track)
    {
        if (!doc.ObjectsById.TryGetValue(track.ObjectId, out var obj)) return;
        byte[] b = obj.Payload;
        int nlen = b[0];
        int p = 1 + nlen;
        int kcnt = track.KeyCount;
        int tOff = p + 22;
        int rOff = tOff + kcnt * 12;
        int sOff = rOff + kcnt * 16;
        int tmOff = sOff + kcnt * 12;
        if (tmOff + kcnt * 4 > b.Length) return;

        BitConverter.GetBytes(track.Duration).CopyTo(b, p + 18);
        for (int i = 0; i < kcnt; i++)
        {
            BitConverter.GetBytes(track.PositionsZUp[i].X).CopyTo(b, tOff + i * 12 + 0);
            BitConverter.GetBytes(track.PositionsZUp[i].Y).CopyTo(b, tOff + i * 12 + 4);
            BitConverter.GetBytes(track.PositionsZUp[i].Z).CopyTo(b, tOff + i * 12 + 8);

            BitConverter.GetBytes(track.RotationsZUp[i].X).CopyTo(b, rOff + i * 16 + 0);
            BitConverter.GetBytes(track.RotationsZUp[i].Y).CopyTo(b, rOff + i * 16 + 4);
            BitConverter.GetBytes(track.RotationsZUp[i].Z).CopyTo(b, rOff + i * 16 + 8);
            BitConverter.GetBytes(track.RotationsZUp[i].W).CopyTo(b, rOff + i * 16 + 12);

            BitConverter.GetBytes(track.Scales[i].X).CopyTo(b, sOff + i * 12 + 0);
            BitConverter.GetBytes(track.Scales[i].Y).CopyTo(b, sOff + i * 12 + 4);
            BitConverter.GetBytes(track.Scales[i].Z).CopyTo(b, sOff + i * 12 + 8);

            BitConverter.GetBytes(track.Times[i]).CopyTo(b, tmOff + i * 4);
        }
    }
}
