using System.IO;
using System.Numerics;
using System.Text;

namespace PBShowroomStudio.Core;

public sealed class KitbashDonorProp
{
    public uint NodeId { get; init; }
    public string ClassName { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public int Depth { get; init; }
    public int MeshCount { get; init; }
    public int TriangleCount { get; init; }
    public string DisplayLine =>
        $"{new string(' ', Math.Min(Depth, 4) * 2)}[{(ClassName == "i3Transform" ? "TF" : ClassName == "i3AttrSet" ? "AS" : "GM")}] {Name}  ({MeshCount} mesh, {TriangleCount:N0} tris)";
}

public sealed class KitbashPlacementOptions
{
    public Vector3 OffsetZUp { get; set; } = Vector3.Zero;
    public float RotateZDeg { get; set; } = 0f;
    public float UniformScale { get; set; } = 1f;
    public string WrapperName { get; set; } = "KitbashProp";
}

public sealed class KitbashMergeResult
{
    public uint WrapperTransformId { get; init; }
    public int ClonedObjectCount { get; init; }
    public int ClonedTextureCount { get; init; }
    public int AddedTriangles { get; init; }
    public string Summary { get; init; } = string.Empty;
}

/// <summary>
/// Merges a prop subtree (i3Transform / i3AttrSet / i3Geometry + all referenced textures, materials,
/// VA30/IIA2 buffers, and child nodes) from a donor PB showroom .i3s into a target .i3s.
/// Remaps all ObjectIds and string table class entries cleanly without touching untouched target objects.
/// </summary>
public static class ShowroomKitbashMerger
{
    private static readonly HashSet<string> BindAttrClasses = new(StringComparer.Ordinal)
    {
        "i3TextureBindAttr",
        "i3LuxMapBindAttr",
        "i3EmissiveMapBindAttr",
        "i3ReflectMapBindAttr",
        "i3ReflectMaskMapBindAttr",
        "i3NormalMapBindAttr"
    };

    public static List<KitbashDonorProp> ListMergeableProps(I3R2ShowroomDocument donor)
    {
        var result = new List<KitbashDonorProp>();
        // Precompute triangle & mesh count per subtree
        var meshCounts = new Dictionary<uint, (int meshes, int tris)>();
        foreach (var dm in donor.DrawMeshes)
        {
            int tris = dm.Indices.Length / 3;
            void AddTo(uint id)
            {
                if (id == 0) return;
                meshCounts.TryGetValue(id, out var cur);
                meshCounts[id] = (cur.meshes + 1, cur.tris + tris);
            }
            AddTo(dm.GeometryId);
            AddTo(dm.AttrSetId);
            AddTo(dm.TransformId);
            // Walk up parent chain so higher i3Transform groups show total subtree tris
            uint p = dm.GeometryId;
            var guard = new HashSet<uint> { dm.GeometryId, dm.AttrSetId, dm.TransformId };
            while (donor.NodesById.TryGetValue(p, out var node) && node.ParentId != 0)
            {
                p = node.ParentId;
                if (guard.Add(p)) AddTo(p);
            }
        }

        foreach (var node in donor.SceneNodes)
        {
            if (node.ClassName is not ("i3Transform" or "i3AttrSet" or "i3Geometry")) continue;
            // Skip the invisible coordinate-conversion top root (depth 0)
            if (node.Depth == 0) continue;
            if (!meshCounts.TryGetValue(node.ObjectId, out var stat) || stat.tris == 0) continue;

            string nm = string.IsNullOrEmpty(node.Name) ? $"0x{node.ObjectId:X}" : node.Name;
            result.Add(new KitbashDonorProp
            {
                NodeId = node.ObjectId,
                ClassName = node.ClassName,
                Name = nm,
                Depth = node.Depth,
                MeshCount = stat.meshes,
                TriangleCount = stat.tris
            });
        }
        return result;
    }

    public static KitbashMergeResult MergePropIntoTarget(
        I3R2ShowroomDocument donor,
        uint donorNodeId,
        I3R2ShowroomDocument target,
        KitbashPlacementOptions options)
    {
        if (!donor.ObjectsById.ContainsKey(donorNodeId))
            throw new InvalidOperationException($"Node donor 0x{donorNodeId:X} tidak ditemukan.");

        // 1. Collect complete dependency closure (preserving donor order for clean streaming)
        var neededIds = new HashSet<uint>();
        CollectDependencies(donor, donorNodeId, neededIds);
        if (neededIds.Count == 0)
            throw new InvalidOperationException("Subtree donor tidak memiliki objek untuk digabungkan.");

        // Also check if donor node is an i3AttrSet/i3Geometry whose parent chain holds a LuxMap/Lighting/Diffuse attr
        var inheritedAttrIds = CollectInheritedParentAttrs(donor, donorNodeId);
        foreach (uint aid in inheritedAttrIds)
            CollectDependencies(donor, aid, neededIds);

        var orderedDonorObjs = donor.Objects.Where(o => neededIds.Contains(o.ObjectId)).ToList();

        // 2. Ensure target string table contains every needed class name
        EnsureStringTableContains(target, orderedDonorObjs.Select(o => o.ClassName)
            .Concat(new[] { "i3Transform", "i3MatrixObject", "i3AttrSet" }));

        var targetStrIndex = BuildClassIndexMap(target);

        // 3. Allocate fresh ObjectIds in target (strictly > max existing non-flag OID)
        uint nextOid = ComputeNextObjectId(target);
        var oidMap = new Dictionary<uint, uint>(orderedDonorObjs.Count);
        foreach (var dObj in orderedDonorObjs)
        {
            oidMap[dObj.ObjectId] = nextOid++;
        }

        // 4. Clone and remap every donor object
        int clonedTextures = 0;
        int addedTris = 0;
        var clonedRecords = new List<I3R2ObjectRecord>(orderedDonorObjs.Count + 3);

        foreach (var dObj in orderedDonorObjs)
        {
            byte[] clonedPayload = CloneAndRemapPayload(dObj, oidMap);
            if (dObj.ClassName is "i3Texture" or "i3TextureCube") clonedTextures++;
            if (dObj.ClassName == "i3GeometryAttr" && clonedPayload.Length >= 9 && clonedPayload[4] == 4)
                addedTris += (int)BitConverter.ToUInt32(clonedPayload, 5);

            clonedRecords.Add(new I3R2ObjectRecord
            {
                TypeIndex = targetStrIndex[dObj.ClassName],
                ObjectId = oidMap[dObj.ObjectId],
                Pad = dObj.Pad,
                DirectorySizeDelta = dObj.DirectorySizeDelta,
                ClassName = dObj.ClassName,
                Payload = clonedPayload
            });
        }

        uint mappedRootChildId = oidMap[donorNodeId];

        // If donor node relied on parent AttrSet (e.g. LightingEnable / WorldLightingMap), wrap it in a helper i3AttrSet
        if (inheritedAttrIds.Count > 0)
        {
            var mappedAttrs = inheritedAttrIds.Where(oidMap.ContainsKey).Select(id => oidMap[id]).ToList();
            if (mappedAttrs.Count > 0)
            {
                uint helperAsOid = nextOid++;
                clonedRecords.Add(new I3R2ObjectRecord
                {
                    TypeIndex = targetStrIndex["i3AttrSet"],
                    ObjectId = helperAsOid,
                    ClassName = "i3AttrSet",
                    Payload = BuildSimpleAttrSetBytes($"KB_Attr_{SanitizeAscii(options.WrapperName)}", mappedRootChildId, mappedAttrs)
                });
                mappedRootChildId = helperAsOid;
            }
        }

        // 5. Build wrapper i3MatrixObject + i3Transform carrying user OffsetZUp / RotateZDeg / UniformScale
        // Also bake donor's parent local transform chain (excluding coordinate-conversion root depth 0)
        Matrix4x4 donorParentLocal = ComputeDonorLocalTransformAbove(donor, donorNodeId);
        float scale = Math.Clamp(options.UniformScale, 0.01f, 100f);
        float radZ = options.RotateZDeg * (MathF.PI / 180f);
        Matrix4x4 userPlacement =
            Matrix4x4.CreateScale(scale) *
            Matrix4x4.CreateRotationZ(radZ) *
            Matrix4x4.CreateTranslation(options.OffsetZUp);
        Matrix4x4 wrapperMat = donorParentLocal * userPlacement;

        uint wrapperMatOid = nextOid++;
        clonedRecords.Add(new I3R2ObjectRecord
        {
            TypeIndex = targetStrIndex["i3MatrixObject"],
            ObjectId = wrapperMatOid,
            ClassName = "i3MatrixObject",
            Payload = BuildMatrixBytes(wrapperMat)
        });

        uint wrapperTfOid = nextOid++;
        string tfName = SanitizeAscii(string.IsNullOrWhiteSpace(options.WrapperName) ? "KitbashProp" : options.WrapperName);
        if (tfName.Length > 56) tfName = tfName[..56];
        clonedRecords.Add(new I3R2ObjectRecord
        {
            TypeIndex = targetStrIndex["i3Transform"],
            ObjectId = wrapperTfOid,
            ClassName = "i3Transform",
            Payload = BuildTransformBytes(tfName, mappedRootChildId, wrapperMatOid)
        });

        // 6. Attach wrapperTfOid as child of target's Scene Root (depth 1 i3Transform, or depth 0 root fallback)
        uint attachParentOid = FindTargetAttachTransformId(target);
        if (attachParentOid == 0 || !target.ObjectsById.TryGetValue(attachParentOid, out var parentObj))
            throw new InvalidOperationException("Target showroom tidak memiliki node i3Transform root yang valid.");

        parentObj.Payload = AppendChildToTransformPayload(parentObj.Payload, wrapperTfOid);

        // 7. Insert cloned objects right before i3SceneGraphInfo in target.Objects
        int insertAt = target.Objects.FindIndex(o => o.ClassName == "i3SceneGraphInfo");
        if (insertAt < 0) insertAt = target.Objects.Count;
        target.Objects.InsertRange(insertAt, clonedRecords);

        // Re-index and rebuild lookup dictionary + metadata
        target.ObjectsById.Clear();
        for (int i = 0; i < target.Objects.Count; i++)
        {
            target.Objects[i].Index = i;
            target.ObjectsById[target.Objects[i].ObjectId] = target.Objects[i];
        }
        target.RebuildMetadata();

        // Self-verify serialization round-trip parses cleanly
        byte[] testBytes = target.Serialize();
        I3R2ShowroomDocument.Parse(testBytes);

        return new KitbashMergeResult
        {
            WrapperTransformId = wrapperTfOid,
            ClonedObjectCount = clonedRecords.Count,
            ClonedTextureCount = clonedTextures,
            AddedTriangles = addedTris,
            Summary = $"Prop '{tfName}' digabungkan (+{clonedRecords.Count} objek, +{clonedTextures} tekstur, +{addedTris:N0} tris, TF=0x{wrapperTfOid:X})."
        };
    }

    private static void CollectDependencies(I3R2ShowroomDocument doc, uint oid, HashSet<uint> visited)
    {
        if (oid == 0 || !visited.Add(oid)) return;
        if (!doc.ObjectsById.TryGetValue(oid, out var obj)) return;

        if (doc.NodesById.TryGetValue(oid, out var node))
        {
            foreach (uint c in node.ChildIds) CollectDependencies(doc, c, visited);
            if (node.MatrixObjId != 0) CollectDependencies(doc, node.MatrixObjId, visited);
            foreach (uint a in node.AttrIds) CollectDependencies(doc, a, visited);
            foreach (uint ga in node.GeomAttrIds) CollectDependencies(doc, ga, visited);
            return;
        }

        byte[] b = obj.Payload;
        if (obj.ClassName == "i3GeometryAttr" && b.Length >= 21 && b[0] == 'G' && b[1] == 'E' && b[2] == 'O' && b[3] == '2')
        {
            uint vaId = BitConverter.ToUInt32(b, 13);
            uint iaId = BitConverter.ToUInt32(b, 17);
            CollectDependencies(doc, vaId, visited);
            CollectDependencies(doc, iaId, visited);
        }
        else if (BindAttrClasses.Contains(obj.ClassName) && b.Length >= 4)
        {
            uint texId = BitConverter.ToUInt32(b, 0);
            CollectDependencies(doc, texId, visited);
        }
    }

    private static List<uint> CollectInheritedParentAttrs(I3R2ShowroomDocument donor, uint startNodeId)
    {
        var attrs = new List<uint>();
        var seenTypes = new HashSet<string>(StringComparer.Ordinal);
        if (!donor.NodesById.TryGetValue(startNodeId, out var cur)) return attrs;

        // Track what the start node itself already defines
        foreach (uint aid in cur.AttrIds)
            if (donor.ObjectsById.TryGetValue(aid, out var ao)) seenTypes.Add(ao.ClassName);

        uint p = cur.ParentId;
        var guard = new HashSet<uint>();
        while (p != 0 && guard.Add(p) && donor.NodesById.TryGetValue(p, out var pNode))
        {
            if (pNode.ClassName == "i3AttrSet")
            {
                foreach (uint aid in pNode.AttrIds)
                {
                    if (donor.ObjectsById.TryGetValue(aid, out var ao) && seenTypes.Add(ao.ClassName))
                    {
                        attrs.Add(aid);
                    }
                }
            }
            p = pNode.ParentId;
        }
        return attrs;
    }

    private static Matrix4x4 ComputeDonorLocalTransformAbove(I3R2ShowroomDocument donor, uint nodeId)
    {
        var chain = new List<Matrix4x4>();
        if (!donor.NodesById.TryGetValue(nodeId, out var cur)) return Matrix4x4.Identity;
        uint p = cur.ParentId;
        var guard = new HashSet<uint>();
        while (p != 0 && guard.Add(p) && donor.NodesById.TryGetValue(p, out var pNode))
        {
            // Stop before depth-0 coordinate conversion root (-1,0,0 / 0,0,1 / 0,1,0)
            if (pNode.Depth == 0) break;
            if (pNode.ClassName == "i3Transform" && pNode.MatrixObjId != 0 && donor.TryReadMatrixObject(pNode.MatrixObjId, out var m))
                chain.Add(m);
            p = pNode.ParentId;
        }
        Matrix4x4 acc = Matrix4x4.Identity;
        foreach (var m in chain) acc *= m;
        return acc;
    }

    private static byte[] CloneAndRemapPayload(I3R2ObjectRecord src, Dictionary<uint, uint> map)
    {
        byte[] b = new byte[src.Payload.Length];
        Buffer.BlockCopy(src.Payload, 0, b, 0, b.Length);

        if (src.ClassName is "i3Transform" or "i3AttrSet" or "i3Geometry" or "i3Node")
        {
            if (b.Length < 17) return b;
            int nlen = b[0];
            int p = 1 + nlen;
            if (p + 16 > b.Length || b[p] != 'I' || b[p + 1] != 'N' || b[p + 2] != 'F' || b[p + 3] != '2')
                return b;

            uint childCnt = BitConverter.ToUInt32(b, p + 8);
            uint hasBound = BitConverter.ToUInt32(b, p + 12);
            p += 16;

            for (int i = 0; i < childCnt && p + 4 <= b.Length; i++)
            {
                RemapU32(b, p, map);
                p += 4;
            }
            if (hasBound != 0) p += 24;

            if (src.ClassName == "i3Transform")
            {
                if (p + 4 <= b.Length) RemapU32(b, p, map);
                // Clear animation combiner reference so static merged prop doesn't point to missing donor anim
                if (p + 8 <= b.Length) BitConverter.GetBytes(0u).CopyTo(b, p + 4);
            }
            else if (src.ClassName == "i3AttrSet")
            {
                if (p + 16 <= b.Length && b[p] == 'A' && b[p + 1] == 'T' && b[p + 2] == 'S' && b[p + 3] == '1')
                {
                    uint attrCnt = BitConverter.ToUInt32(b, p + 4);
                    p += 16;
                    for (int i = 0; i < attrCnt && p + 4 <= b.Length; i++)
                    {
                        RemapU32(b, p, map);
                        p += 4;
                    }
                }
            }
            else if (src.ClassName == "i3Geometry")
            {
                if (p + 4 <= b.Length)
                {
                    uint gaCnt = BitConverter.ToUInt32(b, p);
                    p += 4;
                    for (int i = 0; i < gaCnt && p + 4 <= b.Length; i++)
                    {
                        RemapU32(b, p, map);
                        p += 4;
                    }
                }
            }
        }
        else if (src.ClassName == "i3GeometryAttr" && b.Length >= 21 && b[0] == 'G' && b[1] == 'E' && b[2] == 'O' && b[3] == '2')
        {
            RemapU32(b, 13, map);
            RemapU32(b, 17, map);
        }
        else if (BindAttrClasses.Contains(src.ClassName) && b.Length >= 4)
        {
            RemapU32(b, 0, map);
        }

        return b;
    }

    private static void RemapU32(byte[] buf, int off, Dictionary<uint, uint> map)
    {
        uint oldId = BitConverter.ToUInt32(buf, off);
        if (oldId != 0 && map.TryGetValue(oldId, out uint newId))
            BitConverter.GetBytes(newId).CopyTo(buf, off);
    }

    private static void EnsureStringTableContains(I3R2ShowroomDocument doc, IEnumerable<string> neededClasses)
    {
        var existing = new HashSet<string>(doc.Strings.Select(s => s.TrimEnd('\0')), StringComparer.Ordinal);
        var toAdd = new List<string>();
        foreach (string cn in neededClasses)
        {
            string clean = cn.TrimEnd('\0');
            if (!string.IsNullOrEmpty(clean) && existing.Add(clean))
                toAdd.Add(clean);
        }
        if (toAdd.Count == 0) return;

        // Preserve existing raw bytes before trailing null terminator(s), then append \r\n + new names + \0\0
        int trimmedLen = doc.RawStringTable.Length;
        int nullTail = 0;
        while (trimmedLen > 0 && doc.RawStringTable[trimmedLen - 1] == 0)
        {
            trimmedLen--;
            nullTail++;
        }
        if (nullTail == 0) nullTail = 2;

        byte[] appendBytes = Encoding.ASCII.GetBytes("\r\n" + string.Join("\r\n", toAdd));
        byte[] newTable = new byte[trimmedLen + appendBytes.Length + nullTail];
        Buffer.BlockCopy(doc.RawStringTable, 0, newTable, 0, trimmedLen);
        Buffer.BlockCopy(appendBytes, 0, newTable, trimmedLen, appendBytes.Length);

        doc.UpdateStringTable(newTable);
    }

    private static Dictionary<string, uint> BuildClassIndexMap(I3R2ShowroomDocument doc)
    {
        var map = new Dictionary<string, uint>(StringComparer.Ordinal);
        for (uint i = 0; i < doc.Strings.Length; i++)
        {
            string clean = doc.Strings[i].TrimEnd('\0');
            if (!map.ContainsKey(clean)) map[clean] = i;
        }
        return map;
    }

    private static uint ComputeNextObjectId(I3R2ShowroomDocument doc)
    {
        uint max = 0;
        foreach (var o in doc.Objects)
        {
            // Ignore high-bit external reference IDs (0x80xxxxxx)
            if ((o.ObjectId & 0x80000000u) == 0 && o.ObjectId > max)
                max = o.ObjectId;
        }
        return max + 1;
    }

    private static uint FindTargetAttachTransformId(I3R2ShowroomDocument target)
    {
        var sceneRoot = target.SceneNodes.FirstOrDefault(n =>
            n.ClassName == "i3Transform" && n.Depth == 1);
        if (sceneRoot != null) return sceneRoot.ObjectId;
        var anyTf = target.SceneNodes.FirstOrDefault(n => n.ClassName == "i3Transform");
        return anyTf?.ObjectId ?? 0;
    }

    private static byte[] AppendChildToTransformPayload(byte[] orig, uint newChildOid)
    {
        int nlen = orig[0];
        int p = 1 + nlen;
        if (p + 16 > orig.Length || orig[p] != 'I' || orig[p + 1] != 'N' || orig[p + 2] != 'F' || orig[p + 3] != '2')
            throw new InvalidDataException("Payload i3Transform target tidak memiliki header INF2.");

        uint oldChildCnt = BitConverter.ToUInt32(orig, p + 8);
        int insertPos = p + 16 + (int)oldChildCnt * 4;
        if (insertPos > orig.Length)
            throw new InvalidDataException("Struktur child list i3Transform target rusak.");

        byte[] updated = new byte[orig.Length + 4];
        Buffer.BlockCopy(orig, 0, updated, 0, insertPos);
        BitConverter.GetBytes(oldChildCnt + 1).CopyTo(updated, p + 8);
        BitConverter.GetBytes(newChildOid).CopyTo(updated, insertPos);
        Buffer.BlockCopy(orig, insertPos, updated, insertPos + 4, orig.Length - insertPos);
        return updated;
    }

    private static byte[] BuildMatrixBytes(Matrix4x4 m)
    {
        byte[] b = new byte[64];
        float[] vals = { m.M11, m.M12, m.M13, m.M14, m.M21, m.M22, m.M23, m.M24, m.M31, m.M32, m.M33, m.M34, m.M41, m.M42, m.M43, m.M44 };
        for (int i = 0; i < 16; i++) BitConverter.GetBytes(vals[i]).CopyTo(b, i * 4);
        return b;
    }

    private static byte[] BuildTransformBytes(string name, uint childOid, uint matOid)
    {
        byte[] nb = Encoding.ASCII.GetBytes(name);
        using var ms = new MemoryStream();
        ms.WriteByte((byte)nb.Length);
        ms.Write(nb);
        ms.Write(Encoding.ASCII.GetBytes("INF2"));
        ms.Write(BitConverter.GetBytes(0x00002028u));
        ms.Write(BitConverter.GetBytes(1u)); // child count
        ms.Write(BitConverter.GetBytes(0u)); // has bound
        ms.Write(BitConverter.GetBytes(childOid));
        ms.Write(BitConverter.GetBytes(matOid));
        ms.Write(BitConverter.GetBytes(0u));
        return ms.ToArray();
    }

    private static byte[] BuildSimpleAttrSetBytes(string name, uint childOid, IReadOnlyList<uint> attrs)
    {
        byte[] nb = Encoding.ASCII.GetBytes(name.Length > 60 ? name[..60] : name);
        using var ms = new MemoryStream();
        ms.WriteByte((byte)nb.Length);
        ms.Write(nb);
        ms.Write(Encoding.ASCII.GetBytes("INF2"));
        ms.Write(BitConverter.GetBytes(0x00002020u));
        ms.Write(BitConverter.GetBytes(1u)); // child count
        ms.Write(BitConverter.GetBytes(0u)); // has bound
        ms.Write(BitConverter.GetBytes(childOid));
        ms.Write(Encoding.ASCII.GetBytes("ATS1"));
        ms.Write(BitConverter.GetBytes((uint)attrs.Count));
        ms.Write(BitConverter.GetBytes(10u));
        ms.Write(BitConverter.GetBytes(0u));
        foreach (uint a in attrs) ms.Write(BitConverter.GetBytes(a));
        return ms.ToArray();
    }

    private static string SanitizeAscii(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (char c in s) sb.Append(c is >= ' ' and <= '~' ? c : '_');
        string res = sb.ToString().Trim();
        return string.IsNullOrEmpty(res) ? "KitbashProp" : res;
    }
}
