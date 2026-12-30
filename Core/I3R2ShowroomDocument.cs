using System.IO;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace PBShowroomStudio.Core;

public sealed class I3R2ObjectRecord
{
    public int Index { get; set; }
    public uint TypeIndex { get; set; }
    public uint ObjectId { get; set; }
    public uint Pad { get; set; }
    public ulong OriginalOffset { get; set; }
    /// <summary>
    /// Difference between directory-reported size and actual stream advance
    /// (e.g. +4 for i3LuxMapBindAttr/i3EmissiveMapBindAttr, -24 for i3Transform2).
    /// Preserving this guarantees byte-exact SHA-256 round-trip fidelity with Zepetto i3Engine.
    /// </summary>
    public long DirectorySizeDelta { get; set; }
    public string ClassName { get; set; } = string.Empty;
    public byte[] Payload { get; set; } = Array.Empty<byte>();
}

public sealed class ShowroomTextureEntry
{
    public uint ObjectId { get; init; }
    public int ObjectIndex { get; init; }
    public bool IsExternal { get; init; }
    public I3ImageInfo? Info { get; set; }
    public string DisplayName { get; set; } = string.Empty;
    public int PayloadBytes { get; set; }
}

public sealed class ShowroomMaterialEntry
{
    public uint AttrSetId { get; init; }
    public string AttrSetName { get; init; } = string.Empty;
    public uint MaterialAttrId { get; set; }
    public uint SpecAttrId { get; set; }
    public uint DiffuseTexId { get; set; }
    public uint LightmapTexId { get; set; }
    public uint EmissiveTexId { get; set; }
    public uint BlendEnableId { get; set; }
    public uint BlendModeId { get; set; }
    public uint AlphaTestEnableId { get; set; }
    public uint LightingEnableId { get; set; }
    public uint TextureMatrixId { get; set; }
    public int GeometryCount { get; set; }
}

public struct I3MaterialValues
{
    public Vector4 Emissive;
    public Vector4 Diffuse;
    public Vector4 Ambient;
    public Vector4 Specular;
    public float Shininess;
}

public struct I3UvScrollValues
{
    public bool ScrollUEnabled;
    public bool ScrollVEnabled;
    public float SpeedU;
    public float SpeedV;
}

public sealed class ShowroomSceneNode
{
    public uint ObjectId { get; init; }
    public string ClassName { get; init; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public uint ParentId { get; set; }
    public int Depth { get; set; }
    public uint MatrixObjId { get; set; }
    public List<uint> ChildIds { get; } = new();
    public List<uint> AttrIds { get; } = new();
    public List<uint> GeomAttrIds { get; } = new();
    public bool IsVisible { get; set; } = true;
}

public sealed class ShowroomDrawMesh
{
    public uint GeometryId { get; init; }
    public uint AttrSetId { get; init; }
    public uint TransformId { get; init; }
    public string Name { get; init; } = string.Empty;
    public Vector3[] Positions { get; init; } = Array.Empty<Vector3>();
    public Vector3[] Normals { get; init; } = Array.Empty<Vector3>();
    public Vector2[] Uv0 { get; init; } = Array.Empty<Vector2>();
    public Vector2[] Uv1 { get; init; } = Array.Empty<Vector2>();
    public bool HasUv1 { get; init; }
    public int[] Indices { get; init; } = Array.Empty<int>();
    public Matrix4x4 WorldMatrix { get; init; } = Matrix4x4.Identity;
    public uint DiffuseTexId { get; init; }
    public uint LightmapTexId { get; init; }
    public uint EmissiveTexId { get; init; }
    public uint MaterialAttrId { get; init; }
    public bool IsBlended { get; init; }
    public bool IsAdditive { get; init; }
    public bool IsAlphaTested { get; init; }
}

public sealed class ShowroomParticlePreview
{
    public uint ParticleId { get; init; }
    public string Name { get; init; } = string.Empty;
    public Vector3 WorldPosYUp { get; init; }
    public uint TextureId { get; init; }
    public float Scale { get; init; } = 0.5f;
    public float Speed { get; init; } = 1.0f;
    public Vector4 Color { get; init; } = Vector4.One;
    public bool IsAdditive { get; init; } = true;
}

public sealed class ShowroomValidationIssue
{
    public string Severity { get; init; } = "INFO";
    public string Target { get; init; } = string.Empty;
    public string Message { get; init; } = string.Empty;
}

/// <summary>
/// Lossless binary codec for Point Blank I3R2 (.i3s) Showroom scenes.
/// Preserves untouched objects (particles, animations, keyframes) byte-for-byte for SHA-256 round-trip fidelity
/// while enabling live editing of textures (I3IB), materials, blend/alpha/lighting flags, UV scroll, and transforms.
/// </summary>
public sealed class I3R2ShowroomDocument
{
    public const int HeaderSize = 0xB8;
    public const int ObjectEntrySize = 28;

    public string SourcePath { get; set; } = string.Empty;
    public byte[] HeaderBytes { get; private set; } = new byte[HeaderSize];
    public byte[] RawStringTable { get; private set; } = Array.Empty<byte>();
    public string[] Strings { get; private set; } = Array.Empty<string>();
    public List<I3R2ObjectRecord> Objects { get; } = new();
    public Dictionary<uint, I3R2ObjectRecord> ObjectsById { get; } = new();

    public List<ShowroomTextureEntry> Textures { get; } = new();
    public List<ShowroomMaterialEntry> Materials { get; } = new();
    public List<ShowroomSceneNode> SceneNodes { get; } = new();
    public Dictionary<uint, ShowroomSceneNode> NodesById { get; } = new();
    public List<ShowroomDrawMesh> DrawMeshes { get; } = new();
    public List<ShowroomParticlePreview> ParticlePreviews { get; } = new();

    public int TotalVertices { get; private set; }
    public int TotalTriangles { get; private set; }
    public int ParticleCount { get; private set; }
    public bool HasAnimations { get; private set; }
    public Vector3 BoundsMin { get; private set; } = new(-10, -10, -2);
    public Vector3 BoundsMax { get; private set; } = new(10, 10, 8);

    public static I3R2ShowroomDocument Load(string path)
    {
        byte[] raw = File.ReadAllBytes(path);
        var doc = Parse(raw);
        doc.SourcePath = path;
        return doc;
    }

    public static I3R2ShowroomDocument Parse(byte[] bytes)
    {
        if (bytes.Length < HeaderSize)
            throw new InvalidDataException("File terlalu kecil untuk header I3R2.");
        if (bytes[0] != 'I' || bytes[1] != '3' || bytes[2] != 'R' || bytes[3] != '2')
            throw new InvalidDataException("Header magic bukan I3R2.");

        var doc = new I3R2ShowroomDocument();
        Buffer.BlockCopy(bytes, 0, doc.HeaderBytes, 0, HeaderSize);

        ulong strOff = BitConverter.ToUInt64(bytes, 16);
        ulong strSz = BitConverter.ToUInt64(bytes, 24);
        uint objCnt = BitConverter.ToUInt32(bytes, 32);
        ulong objOff = BitConverter.ToUInt64(bytes, 36);

        if (strOff + strSz > (ulong)bytes.Length)
            throw new InvalidDataException("String table melampaui ukuran file.");
        if (objOff + (ulong)objCnt * ObjectEntrySize > (ulong)bytes.Length)
            throw new InvalidDataException("Object directory melampaui ukuran file.");

        doc.RawStringTable = new byte[strSz];
        Buffer.BlockCopy(bytes, (int)strOff, doc.RawStringTable, 0, (int)strSz);

        string strText = Encoding.ASCII.GetString(doc.RawStringTable);
        doc.Strings = strText.Contains("\r\n")
            ? strText.Split("\r\n")
            : strText.Split('\n');

        var rawEntries = new (uint tidx, uint oid, uint pad, ulong off, ulong sz)[objCnt];
        bool monotonic = true;
        for (int i = 0; i < objCnt; i++)
        {
            int eo = (int)objOff + i * ObjectEntrySize;
            uint tidx = BitConverter.ToUInt32(bytes, eo + 0);
            uint oid = BitConverter.ToUInt32(bytes, eo + 4);
            uint pad = BitConverter.ToUInt32(bytes, eo + 8);
            ulong off = BitConverter.ToUInt64(bytes, eo + 12);
            ulong sz = BitConverter.ToUInt64(bytes, eo + 20);
            rawEntries[i] = (tidx, oid, pad, off, sz);
            if (i > 0 && off < rawEntries[i - 1].off) monotonic = false;
        }

        for (int i = 0; i < objCnt; i++)
        {
            var e = rawEntries[i];
            string cn = (e.tidx < doc.Strings.Length ? doc.Strings[e.tidx] : $"#{e.tidx}").TrimEnd('\0');

            ulong actualSpan;
            if (monotonic)
            {
                ulong nextOff = (i + 1 < objCnt) ? rawEntries[i + 1].off : (ulong)bytes.Length;
                actualSpan = nextOff >= e.off ? (nextOff - e.off) : e.sz;
            }
            else
            {
                actualSpan = e.sz;
            }

            long sizeDelta = (long)e.sz - (long)actualSpan;
            byte[] payload = Array.Empty<byte>();
            if (actualSpan > 0)
            {
                if (e.off + actualSpan > (ulong)bytes.Length)
                    throw new InvalidDataException($"Objek 0x{e.oid:X} ({cn}) melampaui ukuran file.");
                payload = new byte[actualSpan];
                Buffer.BlockCopy(bytes, (int)e.off, payload, 0, (int)actualSpan);
            }

            var rec = new I3R2ObjectRecord
            {
                Index = i,
                TypeIndex = e.tidx,
                ObjectId = e.oid,
                Pad = e.pad,
                OriginalOffset = e.off,
                DirectorySizeDelta = sizeDelta,
                ClassName = cn,
                Payload = payload
            };
            doc.Objects.Add(rec);
            doc.ObjectsById[e.oid] = rec;
        }

        doc.RebuildMetadata();
        return doc;
    }

    public byte[] Serialize()
    {
        uint objCnt = (uint)Objects.Count;
        ulong strOff = HeaderSize;
        ulong strSz = (ulong)RawStringTable.Length;
        ulong objOff = strOff + strSz;
        ulong objDirSz = (ulong)objCnt * ObjectEntrySize;
        ulong dataCursor = objOff + objDirSz;

        long totalSize = (long)dataCursor;
        foreach (var obj in Objects) totalSize += obj.Payload.Length;

        byte[] outBuf = new byte[totalSize];
        Buffer.BlockCopy(HeaderBytes, 0, outBuf, 0, HeaderSize);

        BitConverter.GetBytes(strOff).CopyTo(outBuf, 16);
        BitConverter.GetBytes(strSz).CopyTo(outBuf, 24);
        BitConverter.GetBytes(objCnt).CopyTo(outBuf, 32);
        BitConverter.GetBytes(objOff).CopyTo(outBuf, 36);
        BitConverter.GetBytes(objDirSz).CopyTo(outBuf, 44);
        var sgiRec = Objects.FirstOrDefault(o => o.ClassName == "i3SceneGraphInfo");
        uint rootObjIdHeader = sgiRec != null ? sgiRec.ObjectId : objCnt;
        BitConverter.GetBytes(rootObjIdHeader).CopyTo(outBuf, 52);

        Buffer.BlockCopy(RawStringTable, 0, outBuf, (int)strOff, RawStringTable.Length);

        ulong cursor = dataCursor;
        for (int i = 0; i < Objects.Count; i++)
        {
            var obj = Objects[i];
            int eo = (int)objOff + i * ObjectEntrySize;
            long dirSz = (long)obj.Payload.Length + obj.DirectorySizeDelta;
            if (dirSz < 0) dirSz = obj.Payload.Length;

            BitConverter.GetBytes(obj.TypeIndex).CopyTo(outBuf, eo + 0);
            BitConverter.GetBytes(obj.ObjectId).CopyTo(outBuf, eo + 4);
            BitConverter.GetBytes(obj.Pad).CopyTo(outBuf, eo + 8);
            BitConverter.GetBytes(cursor).CopyTo(outBuf, eo + 12);
            BitConverter.GetBytes((ulong)dirSz).CopyTo(outBuf, eo + 20);

            if (obj.Payload.Length > 0)
            {
                Buffer.BlockCopy(obj.Payload, 0, outBuf, (int)cursor, obj.Payload.Length);
                cursor += (ulong)obj.Payload.Length;
            }
        }
        return outBuf;
    }

    public void UpdateStringTable(byte[] newRawTable)
    {
        RawStringTable = newRawTable;
        string strText = Encoding.ASCII.GetString(RawStringTable);
        Strings = strText.Contains("\r\n")
            ? strText.Split("\r\n")
            : strText.Split('\n');
        BitConverter.GetBytes((uint)Strings.Length).CopyTo(HeaderBytes, 12);
    }

    public void Save(string path, bool createBackup = true)
    {
        byte[] data = Serialize();
        if (createBackup && File.Exists(path))
        {
            string bak = path + ".bak";
            if (!File.Exists(bak)) File.Copy(path, bak, overwrite: false);
        }
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllBytes(path, data);
    }

    public static (bool Match, string OrigSha256, string RebuiltSha256, long ByteCount) VerifyRoundTrip(string path)
    {
        byte[] orig = File.ReadAllBytes(path);
        var doc = Parse(orig);
        byte[] rebuilt = doc.Serialize();
        string h1 = Convert.ToHexString(SHA256.HashData(orig));
        string h2 = Convert.ToHexString(SHA256.HashData(rebuilt));
        return (h1 == h2 && orig.Length == rebuilt.Length, h1, h2, rebuilt.Length);
    }

    public void RebuildMetadata()
    {
        Textures.Clear();
        Materials.Clear();
        SceneNodes.Clear();
        NodesById.Clear();
        DrawMeshes.Clear();
        ParticlePreviews.Clear();

        TotalVertices = 0;
        TotalTriangles = 0;
        ParticleCount = 0;
        HasAnimations = false;

        foreach (var obj in Objects)
        {
            if (obj.ClassName is "i3Texture" or "i3TextureCube")
            {
                var info = obj.Payload.Length > 0 ? I3TextureCodec.ReadHeader(obj.Payload) : null;
                string shortName = info != null && !string.IsNullOrEmpty(info.InternalName)
                    ? Path.GetFileName(info.InternalName.Replace('\\', '/'))
                    : $"Tex_0x{obj.ObjectId:X}";
                Textures.Add(new ShowroomTextureEntry
                {
                    ObjectId = obj.ObjectId,
                    ObjectIndex = obj.Index,
                    IsExternal = obj.Payload.Length == 0,
                    Info = info,
                    DisplayName = shortName,
                    PayloadBytes = obj.Payload.Length
                });
            }
            else if (obj.ClassName == "i3Particle")
            {
                ParticleCount++;
            }
            else if (obj.ClassName == "i3Animation" || obj.ClassName == "i3TransformSequence")
            {
                HasAnimations = true;
            }
            else if (obj.ClassName == "i3VertexArray" && obj.Payload.Length >= 40 &&
                     Encoding.ASCII.GetString(obj.Payload, 0, 4) == "VA30")
            {
                TotalVertices += (int)BitConverter.ToUInt32(obj.Payload, 8);
            }
            else if (obj.ClassName == "i3GeometryAttr" && obj.Payload.Length >= 21 && obj.Payload[4] == 4)
            {
                TotalTriangles += (int)BitConverter.ToUInt32(obj.Payload, 5);
            }
        }

        // Parse scene graph nodes (i3Transform, i3AttrSet, i3Geometry, i3Node)
        foreach (var obj in Objects)
        {
            if (obj.ClassName is "i3Transform" or "i3AttrSet" or "i3Geometry" or "i3Node")
            {
                var node = ParseSceneNode(obj);
                if (node != null) NodesById[node.ObjectId] = node;
            }
        }

        // Link parent pointers and find root from i3SceneGraphInfo
        uint rootId = 0;
        var sgi = Objects.FirstOrDefault(o => o.ClassName == "i3SceneGraphInfo");
        if (sgi != null && sgi.Payload.Length >= 21)
        {
            int sgiPos = FindAscii(sgi.Payload, "SGI1", 0);
            if (sgiPos >= 0 && sgiPos + 20 <= sgi.Payload.Length)
                rootId = BitConverter.ToUInt32(sgi.Payload, sgiPos + 16);
        }
        if (rootId == 0 || !NodesById.ContainsKey(rootId))
            rootId = NodesById.Keys.OrderBy(k => k).FirstOrDefault();

        // Traverse scene graph to build ordered SceneNodes, Materials, and DrawMeshes
        var visited = new HashSet<uint>();
        var matByAttrSet = new Dictionary<uint, ShowroomMaterialEntry>();
        Vector3 bmin = new(1e9f, 1e9f, 1e9f);
        Vector3 bmax = new(-1e9f, -1e9f, -1e9f);
        bool hasBounds = false;

        if (rootId != 0 && NodesById.ContainsKey(rootId))
        {
            var initialCtx = new TraverseContext();
            TraverseNode(rootId, 0, 0, Matrix4x4.Identity, initialCtx, visited, matByAttrSet, ref bmin, ref bmax, ref hasBounds);
        }

        foreach (var m in matByAttrSet.Values)
            Materials.Add(m);

        if (hasBounds)
        {
            BoundsMin = bmin;
            BoundsMax = bmax;
        }
    }

    private struct TraverseContext
    {
        public uint ActiveTransformId;
        public uint ActiveAttrSetId;
        public uint DiffuseTexId;
        public uint LightmapTexId;
        public uint EmissiveTexId;
        public uint MaterialAttrId;
        public bool IsBlended;
        public bool IsAdditive;
        public bool IsAlphaTested;
    }

    private void TraverseNode(
        uint nodeId,
        uint parentId,
        int depth,
        Matrix4x4 parentWorld,
        TraverseContext ctx,
        HashSet<uint> visited,
        Dictionary<uint, ShowroomMaterialEntry> matByAttrSet,
        ref Vector3 bmin,
        ref Vector3 bmax,
        ref bool hasBounds)
    {
        if (!visited.Add(nodeId) || !NodesById.TryGetValue(nodeId, out var node)) return;
        node.ParentId = parentId;
        node.Depth = depth;
        SceneNodes.Add(node);

        Matrix4x4 world = parentWorld;
        if (node.ClassName == "i3Transform")
        {
            ctx.ActiveTransformId = node.ObjectId;
            if (node.MatrixObjId != 0 && TryReadMatrixObject(node.MatrixObjId, out Matrix4x4 local))
            {
                world = local * parentWorld;
            }
        }
        else if (node.ClassName == "i3AttrSet")
        {
            ctx.ActiveAttrSetId = node.ObjectId;
            var matEntry = new ShowroomMaterialEntry
            {
                AttrSetId = node.ObjectId,
                AttrSetName = string.IsNullOrEmpty(node.Name) ? $"AttrSet_0x{node.ObjectId:X}" : node.Name
            };
            bool hasInterestingAttr = false;

            foreach (uint aid in node.AttrIds)
            {
                if (!ObjectsById.TryGetValue(aid, out var attr)) continue;
                switch (attr.ClassName)
                {
                    case "i3TextureBindAttr":
                        if (attr.Payload.Length >= 4)
                        {
                            uint tid = BitConverter.ToUInt32(attr.Payload, 0);
                            ctx.DiffuseTexId = tid;
                            matEntry.DiffuseTexId = tid;
                            hasInterestingAttr = true;
                        }
                        break;
                    case "i3LuxMapBindAttr":
                        if (attr.Payload.Length >= 4)
                        {
                            uint tid = BitConverter.ToUInt32(attr.Payload, 0);
                            ctx.LightmapTexId = tid;
                            matEntry.LightmapTexId = tid;
                            hasInterestingAttr = true;
                        }
                        break;
                    case "i3EmissiveMapBindAttr":
                        if (attr.Payload.Length >= 4)
                        {
                            uint tid = BitConverter.ToUInt32(attr.Payload, 0);
                            ctx.EmissiveTexId = tid;
                            matEntry.EmissiveTexId = tid;
                            hasInterestingAttr = true;
                        }
                        break;
                    case "i3MaterialAttr":
                        ctx.MaterialAttrId = aid;
                        matEntry.MaterialAttrId = aid;
                        hasInterestingAttr = true;
                        break;
                    case "i3SpecHighlightsAttr":
                        matEntry.SpecAttrId = aid;
                        break;
                    case "i3BlendEnableAttr":
                        matEntry.BlendEnableId = aid;
                        if (attr.Payload.Length >= 1) ctx.IsBlended = attr.Payload[0] != 0;
                        hasInterestingAttr = true;
                        break;
                    case "i3BlendModeAttr":
                        matEntry.BlendModeId = aid;
                        if (attr.Payload.Length >= 2)
                        {
                            // D3DBLEND_ONE = 2 (dest factor == 2 => Additive)
                            ctx.IsAdditive = attr.Payload[1] == 2;
                        }
                        break;
                    case "i3AlphaTestEnableAttr":
                        matEntry.AlphaTestEnableId = aid;
                        if (attr.Payload.Length >= 1) ctx.IsAlphaTested = attr.Payload[0] != 0;
                        break;
                    case "i3LightingEnableAttr":
                        matEntry.LightingEnableId = aid;
                        break;
                    case "i3TextureMatrixAttr":
                        matEntry.TextureMatrixId = aid;
                        hasInterestingAttr = true;
                        break;
                }
            }

            if (hasInterestingAttr && !matByAttrSet.ContainsKey(node.ObjectId))
            {
                matByAttrSet[node.ObjectId] = matEntry;
            }
        }
        else if (node.ClassName == "i3Geometry")
        {
            if (matByAttrSet.TryGetValue(ctx.ActiveAttrSetId, out var me))
                me.GeometryCount++;

            foreach (uint gaid in node.GeomAttrIds)
            {
                var dm = ExtractDrawMesh(node, gaid, world, ctx);
                if (dm != null)
                {
                    DrawMeshes.Add(dm);
                    int step = Math.Max(1, dm.Positions.Length / 500);
                    for (int k = 0; k < dm.Positions.Length; k += step)
                    {
                        Vector3 wp = Vector3.Transform(dm.Positions[k], world);
                        if (MathF.Abs(wp.X) < 1e5f && MathF.Abs(wp.Y) < 1e5f && MathF.Abs(wp.Z) < 1e5f)
                        {
                            bmin = Vector3.Min(bmin, wp);
                            bmax = Vector3.Max(bmax, wp);
                            hasBounds = true;
                        }
                    }
                }
            }
        }

        foreach (uint cid in node.ChildIds)
        {
            if (NodesById.ContainsKey(cid))
                TraverseNode(cid, node.ObjectId, depth + 1, world, ctx, visited, matByAttrSet, ref bmin, ref bmax, ref hasBounds);
            else
                CollectParticlePreviewFromObject(cid, world, new HashSet<uint>());
        }
    }

    private void CollectParticlePreviewFromObject(uint oid, Matrix4x4 world, HashSet<uint> guard)
    {
        if (oid == 0 || !guard.Add(oid) || !ObjectsById.TryGetValue(oid, out var obj)) return;
        byte[] b = obj.Payload;
        switch (obj.ClassName)
        {
            case "i3TimeSequence":
            {
                int p = 1 + (b.Length > 0 ? b[0] : 0) + 16;
                if (p + 4 <= b.Length)
                {
                    uint cnt = BitConverter.ToUInt32(b, p);
                    for (int i = 0; i < cnt && p + 4 + i * 4 + 4 <= b.Length; i++)
                        CollectParticlePreviewFromObject(BitConverter.ToUInt32(b, p + 4 + i * 4), world, guard);
                }
                break;
            }
            case "i3TimeSequenceInfo":
                if (b.Length >= 16)
                    CollectParticlePreviewFromObject(BitConverter.ToUInt32(b, 12), world, guard);
                break;
            case "i3Particle":
            {
                int nl = b.Length > 0 ? b[0] : 0;
                string nm = nl > 0 && 1 + nl <= b.Length ? Encoding.ASCII.GetString(b, 1, nl) : $"Ptcl_0x{oid:X}";
                int ptc = FindAscii(b, "PTC3", 0);
                uint infoId = 0, texId = 0;
                bool isAdd = true;
                if (ptc >= 0 && ptc + 24 <= b.Length)
                {
                    infoId = BitConverter.ToUInt32(b, ptc + 4);
                    texId = BitConverter.ToUInt32(b, ptc + 8);
                    isAdd = b[ptc + 22] == 2;
                }
                float scale = 0.6f, speed = 2.0f;
                Vector4 col = Vector4.One;
                if (infoId != 0 && ObjectsById.TryGetValue(infoId, out var infoObj) && infoObj.Payload.Length >= 0x144)
                {
                    byte[] ib = infoObj.Payload;
                    speed = BitConverter.ToSingle(ib, 0x80);
                    scale = BitConverter.ToSingle(ib, 0xD0);
                    if (!float.IsFinite(scale) || scale <= 0.01f) scale = 0.5f;
                    if (!float.IsFinite(speed) || speed < 0f) speed = 1.0f;
                    float ReadKfMid(int off, float defVal)
                    {
                        uint kid = BitConverter.ToUInt32(ib, off);
                        if (kid != 0 && ObjectsById.TryGetValue(kid, out var ko) && ko.Payload.Length >= 16)
                        {
                            uint kc = BitConverter.ToUInt32(ko.Payload, 0);
                            if (kc > 0 && 12 + kc * 4 <= ko.Payload.Length)
                            {
                                int mid = (int)Math.Min(kc - 1, kc / 2);
                                float v = BitConverter.ToSingle(ko.Payload, 12 + mid * 4);
                                return v > 1.5f ? Math.Clamp(v / 255f, 0f, 1f) : Math.Clamp(v, 0f, 1f);
                            }
                        }
                        return defVal;
                    }
                    col = new Vector4(ReadKfMid(0x134, 1f), ReadKfMid(0x138, 1f), ReadKfMid(0x13C, 1f), 1f);
                }
                Vector3 wp = Vector3.Transform(Vector3.Zero, world);
                ParticlePreviews.Add(new ShowroomParticlePreview
                {
                    ParticleId = oid,
                    Name = nm,
                    WorldPosYUp = wp,
                    TextureId = texId,
                    Scale = scale,
                    Speed = speed,
                    Color = col,
                    IsAdditive = isAdd
                });
                break;
            }
        }
    }

    private ShowroomDrawMesh? ExtractDrawMesh(ShowroomSceneNode geomNode, uint geomAttrId, Matrix4x4 world, TraverseContext ctx)
    {
        if (!ObjectsById.TryGetValue(geomAttrId, out var ga) || ga.Payload.Length < 21) return null;
        if (Encoding.ASCII.GetString(ga.Payload, 0, 4) != "GEO2") return null;
        if (ga.Payload[4] != 4) return null; // TriangleList only

        int primCnt = (int)BitConverter.ToUInt32(ga.Payload, 5);
        int startIdx = (int)BitConverter.ToUInt32(ga.Payload, 9);
        uint vaId = BitConverter.ToUInt32(ga.Payload, 13);
        uint iaId = BitConverter.ToUInt32(ga.Payload, 17);
        if (primCnt <= 0 || !ObjectsById.TryGetValue(vaId, out var va)) return null;
        if (va.Payload.Length < 40 || Encoding.ASCII.GetString(va.Payload, 0, 4) != "VA30") return null;

        uint fmt = BitConverter.ToUInt32(va.Payload, 4);
        int vcnt = (int)BitConverter.ToUInt32(va.Payload, 8);
        if (vcnt <= 0) return null;
        int stride = (va.Payload.Length - 40) / vcnt;
        if (stride < 24) return null;

        int idxCount = primCnt * 3;
        bool hasIa = iaId != 0 && ObjectsById.TryGetValue(iaId, out var ia) &&
                     ia.Payload.Length >= 32 && Encoding.ASCII.GetString(ia.Payload, 0, 4) == "IIA2";
        int iaTotal = hasIa ? (int)BitConverter.ToUInt32(ObjectsById[iaId].Payload, 4) : 0;
        byte[]? iaIndexData = null;
        if (hasIa)
        {
            byte[] rawIa = ObjectsById[iaId].Payload;
            ushort mask16 = BitConverter.ToUInt16(rawIa, 20);
            int byteLen = Math.Min(iaTotal * 2, Math.Max(0, rawIa.Length - 32));
            iaIndexData = Pfn3Cipher.IsEncryptedMask(mask16)
                ? Pfn3Cipher.DecryptIia2Indices(rawIa.AsSpan(32, byteLen), mask16)
                : rawIa.AsSpan(32, byteLen).ToArray();
        }

        // Compact only vertices referenced by this GeometryAttr so shared VAs do not duplicate vertices per draw call
        var remap = new Dictionary<int, int>(Math.Min(idxCount, vcnt));
        var posList = new List<Vector3>(Math.Min(idxCount, vcnt));
        var nrmList = new List<Vector3>(Math.Min(idxCount, vcnt));
        var uv0List = new List<Vector2>(Math.Min(idxCount, vcnt));
        var uv1List = new List<Vector2>(Math.Min(idxCount, vcnt));
        var outIndices = new int[idxCount];
        int uvSets = (int)((fmt >> 10) & 0xF);
        bool hasUv0 = stride >= 32 && uvSets >= 1;
        bool hasUv1 = stride >= 40 && uvSets >= 2;

        for (int i = 0; i < idxCount; i++)
        {
            int src = startIdx + i;
            int rawVi = hasIa && iaIndexData != null && src < iaTotal && src * 2 + 2 <= iaIndexData.Length
                ? BitConverter.ToUInt16(iaIndexData, src * 2)
                : src;
            if (rawVi >= vcnt) rawVi = 0;

            if (!remap.TryGetValue(rawVi, out int newVi))
            {
                newVi = posList.Count;
                remap[rawVi] = newVi;
                int vo = 40 + rawVi * stride;
                posList.Add(new Vector3(
                    BitConverter.ToSingle(va.Payload, vo + 0),
                    BitConverter.ToSingle(va.Payload, vo + 4),
                    BitConverter.ToSingle(va.Payload, vo + 8)));
                nrmList.Add(new Vector3(
                    BitConverter.ToSingle(va.Payload, vo + 12),
                    BitConverter.ToSingle(va.Payload, vo + 16),
                    BitConverter.ToSingle(va.Payload, vo + 20)));
                if (hasUv0)
                {
                    float u = BitConverter.ToSingle(va.Payload, vo + 24);
                    float v = BitConverter.ToSingle(va.Payload, vo + 28);
                    uv0List.Add(new Vector2(float.IsFinite(u) ? u : 0f, float.IsFinite(v) ? v : 0f));
                }
                else
                {
                    uv0List.Add(Vector2.Zero);
                }

                if (hasUv1)
                {
                    float u2 = BitConverter.ToSingle(va.Payload, vo + 32);
                    float v2 = BitConverter.ToSingle(va.Payload, vo + 36);
                    uv1List.Add(new Vector2(float.IsFinite(u2) ? u2 : 0f, float.IsFinite(v2) ? v2 : 0f));
                }
            }
            outIndices[i] = newVi;
        }

        return new ShowroomDrawMesh
        {
            GeometryId = geomNode.ObjectId,
            AttrSetId = ctx.ActiveAttrSetId,
            TransformId = ctx.ActiveTransformId,
            Name = string.IsNullOrEmpty(geomNode.Name) ? $"Geom_0x{geomNode.ObjectId:X}" : geomNode.Name,
            Positions = posList.ToArray(),
            Normals = nrmList.ToArray(),
            Uv0 = uv0List.ToArray(),
            Uv1 = hasUv1 ? uv1List.ToArray() : Array.Empty<Vector2>(),
            HasUv1 = hasUv1,
            Indices = outIndices,
            WorldMatrix = world,
            DiffuseTexId = ctx.DiffuseTexId,
            LightmapTexId = ctx.LightmapTexId,
            EmissiveTexId = ctx.EmissiveTexId,
            MaterialAttrId = ctx.MaterialAttrId,
            IsBlended = ctx.IsBlended,
            IsAdditive = ctx.IsAdditive,
            IsAlphaTested = ctx.IsAlphaTested
        };
    }

    private static ShowroomSceneNode? ParseSceneNode(I3R2ObjectRecord obj)
    {
        byte[] b = obj.Payload;
        if (b.Length < 16) return null;

        int nlen = b[0];
        if (1 + nlen + 4 > b.Length) return null;
        string name = nlen > 0 ? Encoding.ASCII.GetString(b, 1, nlen) : string.Empty;
        int p = 1 + nlen;

        if (p + 16 > b.Length || b[p] != 'I' || b[p + 1] != 'N' || b[p + 2] != 'F' || b[p + 3] != '2')
            return null;

        uint childCnt = BitConverter.ToUInt32(b, p + 8);
        uint hasBound = BitConverter.ToUInt32(b, p + 12);
        p += 16;

        var node = new ShowroomSceneNode
        {
            ObjectId = obj.ObjectId,
            ClassName = obj.ClassName,
            Name = name
        };

        for (int i = 0; i < childCnt && p + 4 <= b.Length; i++)
        {
            node.ChildIds.Add(BitConverter.ToUInt32(b, p));
            p += 4;
        }
        if (hasBound != 0) p += 24; // 6 floats AABB min/max

        if (obj.ClassName == "i3Transform")
        {
            if (p + 4 <= b.Length)
                node.MatrixObjId = BitConverter.ToUInt32(b, p);
        }
        else if (obj.ClassName == "i3AttrSet")
        {
            if (p + 16 <= b.Length && b[p] == 'A' && b[p + 1] == 'T' && b[p + 2] == 'S' && b[p + 3] == '1')
            {
                uint attrCnt = BitConverter.ToUInt32(b, p + 4);
                p += 16; // ATS1 + count + prio + pad
                for (int i = 0; i < attrCnt && p + 4 <= b.Length; i++)
                {
                    node.AttrIds.Add(BitConverter.ToUInt32(b, p));
                    p += 4;
                }
            }
        }
        else if (obj.ClassName == "i3Geometry")
        {
            if (p + 4 <= b.Length)
            {
                uint gaCnt = BitConverter.ToUInt32(b, p);
                p += 4;
                for (int i = 0; i < gaCnt && p + 4 <= b.Length; i++)
                {
                    node.GeomAttrIds.Add(BitConverter.ToUInt32(b, p));
                    p += 4;
                }
            }
        }

        return node;
    }

    // -----------------------------------------------------------------------
    // Typed Readers & Binary-Safe Mutators
    // -----------------------------------------------------------------------
    public bool TryReadMatrixObject(uint matObjId, out Matrix4x4 matrix)
    {
        matrix = Matrix4x4.Identity;
        if (!ObjectsById.TryGetValue(matObjId, out var obj) || obj.Payload.Length < 64) return false;
        byte[] b = obj.Payload;
        matrix = new Matrix4x4(
            BitConverter.ToSingle(b, 0),  BitConverter.ToSingle(b, 4),  BitConverter.ToSingle(b, 8),  BitConverter.ToSingle(b, 12),
            BitConverter.ToSingle(b, 16), BitConverter.ToSingle(b, 20), BitConverter.ToSingle(b, 24), BitConverter.ToSingle(b, 28),
            BitConverter.ToSingle(b, 32), BitConverter.ToSingle(b, 36), BitConverter.ToSingle(b, 40), BitConverter.ToSingle(b, 44),
            BitConverter.ToSingle(b, 48), BitConverter.ToSingle(b, 52), BitConverter.ToSingle(b, 56), BitConverter.ToSingle(b, 60));
        return true;
    }

    public bool WriteMatrixObjectTranslation(uint matObjId, Vector3 translation)
    {
        if (!ObjectsById.TryGetValue(matObjId, out var obj) || obj.Payload.Length < 64) return false;
        BitConverter.GetBytes(translation.X).CopyTo(obj.Payload, 48);
        BitConverter.GetBytes(translation.Y).CopyTo(obj.Payload, 52);
        BitConverter.GetBytes(translation.Z).CopyTo(obj.Payload, 56);
        return true;
    }

    public bool ReplaceTexturePayload(uint texObjId, byte[] newI3ibBytes)
    {
        if (!ObjectsById.TryGetValue(texObjId, out var obj)) return false;
        obj.Payload = newI3ibBytes;
        obj.DirectorySizeDelta = 0;
        var entry = Textures.FirstOrDefault(t => t.ObjectId == texObjId);
        if (entry != null)
        {
            entry.Info = I3TextureCodec.ReadHeader(newI3ibBytes);
            entry.PayloadBytes = newI3ibBytes.Length;
        }
        return true;
    }

    public bool TryReadMaterial(uint matAttrId, out I3MaterialValues val)
    {
        val = default;
        if (!ObjectsById.TryGetValue(matAttrId, out var obj) || obj.Payload.Length < 68) return false;
        byte[] b = obj.Payload;
        val = new I3MaterialValues
        {
            Emissive = new(BitConverter.ToSingle(b, 0), BitConverter.ToSingle(b, 4), BitConverter.ToSingle(b, 8), BitConverter.ToSingle(b, 12)),
            Diffuse  = new(BitConverter.ToSingle(b, 16), BitConverter.ToSingle(b, 20), BitConverter.ToSingle(b, 24), BitConverter.ToSingle(b, 28)),
            Ambient  = new(BitConverter.ToSingle(b, 32), BitConverter.ToSingle(b, 36), BitConverter.ToSingle(b, 40), BitConverter.ToSingle(b, 44)),
            Specular = new(BitConverter.ToSingle(b, 48), BitConverter.ToSingle(b, 52), BitConverter.ToSingle(b, 56), BitConverter.ToSingle(b, 60)),
            Shininess = BitConverter.ToSingle(b, 64)
        };
        return true;
    }

    public bool WriteMaterial(uint matAttrId, I3MaterialValues val)
    {
        if (!ObjectsById.TryGetValue(matAttrId, out var obj) || obj.Payload.Length < 68) return false;
        byte[] b = obj.Payload;
        WriteVec4(b, 0, val.Emissive);
        WriteVec4(b, 16, val.Diffuse);
        WriteVec4(b, 32, val.Ambient);
        WriteVec4(b, 48, val.Specular);
        BitConverter.GetBytes(val.Shininess).CopyTo(b, 64);
        return true;
    }

    public bool ReadBoolAttr(uint attrId, bool fallback = false)
    {
        if (attrId == 0 || !ObjectsById.TryGetValue(attrId, out var obj) || obj.Payload.Length < 1) return fallback;
        return obj.Payload[0] != 0;
    }

    public bool WriteBoolAttr(uint attrId, bool value)
    {
        if (attrId == 0 || !ObjectsById.TryGetValue(attrId, out var obj) || obj.Payload.Length < 1) return false;
        obj.Payload[0] = (byte)(value ? 1 : 0);
        return true;
    }

    public bool ReadBlendIsAdditive(uint blendModeId)
    {
        if (blendModeId == 0 || !ObjectsById.TryGetValue(blendModeId, out var obj) || obj.Payload.Length < 2) return false;
        return obj.Payload[1] == 2; // D3DBLEND_ONE
    }

    public bool WriteBlendPreset(uint blendModeId, bool additive)
    {
        if (blendModeId == 0 || !ObjectsById.TryGetValue(blendModeId, out var obj) || obj.Payload.Length < 2) return false;
        obj.Payload[0] = 5; // D3DBLEND_SRCALPHA
        obj.Payload[1] = (byte)(additive ? 2 : 6); // 2 = ONE (Additive), 6 = INVSRCALPHA (Normal Alpha)
        return true;
    }

    public bool TryReadUvScroll(uint texMatId, out I3UvScrollValues val)
    {
        val = default;
        if (texMatId == 0 || !ObjectsById.TryGetValue(texMatId, out var obj) || obj.Payload.Length < 96) return false;
        byte[] b = obj.Payload;
        if (b[0] != 'T' || b[1] != 'E' || b[2] != 'X' || b[3] != '3') return false;
        val = new I3UvScrollValues
        {
            ScrollUEnabled = b[76] != 0,
            ScrollVEnabled = b[77] != 0,
            SpeedU = BitConverter.ToSingle(b, 78),
            SpeedV = BitConverter.ToSingle(b, 86)
        };
        return true;
    }

    public bool WriteUvScroll(uint texMatId, I3UvScrollValues val)
    {
        if (texMatId == 0 || !ObjectsById.TryGetValue(texMatId, out var obj) || obj.Payload.Length < 96) return false;
        byte[] b = obj.Payload;
        if (b[0] != 'T' || b[1] != 'E' || b[2] != 'X' || b[3] != '3') return false;
        b[76] = (byte)(val.ScrollUEnabled ? 1 : 0);
        b[77] = (byte)(val.ScrollVEnabled ? 1 : 0);
        BitConverter.GetBytes(val.SpeedU).CopyTo(b, 78);
        BitConverter.GetBytes(val.SpeedV).CopyTo(b, 86);
        return true;
    }

    // -----------------------------------------------------------------------
    // PB Engine Compatibility Validator
    // -----------------------------------------------------------------------
    public List<ShowroomValidationIssue> Validate()
    {
        var issues = new List<ShowroomValidationIssue>();
        string fname = string.IsNullOrEmpty(SourcePath) ? "" : Path.GetFileName(SourcePath);

        if (!string.IsNullOrEmpty(fname))
        {
            if (fname.EndsWith(".i3s.i3s", StringComparison.OrdinalIgnoreCase))
                issues.Add(new() { Severity = "ERROR", Target = fname, Message = "Ekstensi ganda .i3s.i3s terdeteksi (file duplikat)." });
            else if (!Regex.IsMatch(fname, @"^Showroom_\d{2}_[A-Za-z0-9_\-]+\.i3s$", RegexOptions.IgnoreCase))
                issues.Add(new() { Severity = "WARN", Target = fname, Message = "Nama tidak mengikuti pola PointBlank 'Showroom_XX_Nama.i3s' (0x00915207)." });
        }

        long serializedBytes = HeaderSize + RawStringTable.Length + (long)Objects.Count * ObjectEntrySize + Objects.Sum(o => (long)o.Payload.Length);
        if (serializedBytes > 25L * 1024 * 1024)
            issues.Add(new() { Severity = "WARN", Target = "FileSize", Message = $"Ukuran file {serializedBytes / 1048576.0:0.0} MB melebihi anggaran aman 25 MB untuk klien x86." });
        if (TotalTriangles > 150_000)
            issues.Add(new() { Severity = "WARN", Target = "Geometry", Message = $"Total triangle {TotalTriangles:N0} melebihi batas rekomendasi 150.000 tris." });

        foreach (var obj in Objects)
        {
            if (obj.ClassName == "i3VertexArray" && obj.Payload.Length >= 40 && Encoding.ASCII.GetString(obj.Payload, 0, 4) == "VA30")
            {
                uint vcnt = BitConverter.ToUInt32(obj.Payload, 8);
                if (vcnt > 65535)
                    issues.Add(new() { Severity = "ERROR", Target = $"VA30 0x{obj.ObjectId:X}", Message = $"Vertex count {vcnt:N0} melebihi batas uint16 IIA2 (65.535)." });
            }
        }

        foreach (var tex in Textures)
        {
            if (tex.IsExternal)
            {
                issues.Add(new() { Severity = "WARN", Target = tex.DisplayName, Message = $"Tekstur eksternal (sz=0, oid=0x{tex.ObjectId:X}); pastikan file tersedia di pack/folder." });
            }
            else if (tex.Info == null)
            {
                issues.Add(new() { Severity = "ERROR", Target = tex.DisplayName, Message = $"Payload I3IB tidak valid ({tex.PayloadBytes:N0} B)." });
            }
            else if (!tex.Info.IsPowerOfTwo)
            {
                issues.Add(new() { Severity = "WARN", Target = tex.DisplayName, Message = $"Dimensi {tex.Info.Width}x{tex.Info.Height} bukan power-of-two (DX9 bisa blur/gagal)." });
            }
        }

        if (issues.Count == 0)
            issues.Add(new() { Severity = "PASS", Target = fname, Message = $"Struktur I3R2 bersih: {Objects.Count} objek, {TotalTriangles:N0} tris, {Textures.Count} tekstur." });

        return issues;
    }

    private static void WriteVec4(byte[] dst, int off, Vector4 v)
    {
        BitConverter.GetBytes(v.X).CopyTo(dst, off + 0);
        BitConverter.GetBytes(v.Y).CopyTo(dst, off + 4);
        BitConverter.GetBytes(v.Z).CopyTo(dst, off + 8);
        BitConverter.GetBytes(v.W).CopyTo(dst, off + 12);
    }

    private static int FindAscii(byte[] haystack, string needle, int start)
    {
        byte[] pat = Encoding.ASCII.GetBytes(needle);
        for (int i = start; i <= haystack.Length - pat.Length; i++)
        {
            bool ok = true;
            for (int j = 0; j < pat.Length; j++)
                if (haystack[i + j] != pat[j]) { ok = false; break; }
            if (ok) return i;
        }
        return -1;
    }
}
