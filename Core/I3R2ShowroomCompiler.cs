using System.IO;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PBShowroomStudio.Core;

public sealed class ShowroomCompileOptions
{
    public int MaxTextureDimension { get; set; } = 1024;
    public int MipCount { get; set; } = 1;
    public string ThemeName { get; set; } = "CustomShowroom";
}

public sealed class ShowroomCompileResult
{
    public byte[] I3sBytes { get; init; } = Array.Empty<byte>();
    public int MeshParts { get; init; }
    public int TotalVertices { get; init; }
    public int TotalTriangles { get; init; }
    public int EmbeddedTextures { get; init; }
    public List<string> Notes { get; } = new();
}

/// <summary>
/// Pure C# glTF 2.0 Binary (.glb) to Point Blank I3R2 (.i3s) Showroom Compiler.
/// Converts Blender-exported glTF Y-Up scenes into PB Z-Up + Root Matrix (-1,0,0 / 0,0,1 / 0,1,0),
/// splits meshes > 65,535 vertices for 16-bit IIA2 (mask16=0 unencrypted), encodes embedded PNG/JPG
/// textures to power-of-two I3IB DXT1/DXT5, and emits Zepetto-compatible I3R2 scene graphs.
/// </summary>
public static class I3R2ShowroomCompiler
{
    private sealed class GlbMeshPart
    {
        public string Name { get; init; } = "Mesh";
        public Vector3[] Positions { get; init; } = Array.Empty<Vector3>();
        public Vector3[] Normals { get; init; } = Array.Empty<Vector3>();
        public Vector2[] Uv0 { get; init; } = Array.Empty<Vector2>();
        public Vector2[]? Uv1 { get; init; }
        public ushort[] Indices { get; init; } = Array.Empty<ushort>();
        public int MaterialIndex { get; init; } = -1;
    }

    private sealed class GlbMaterialInfo
    {
        public string Name { get; init; } = "Material";
        public Vector4 BaseColor { get; init; } = Vector4.One;
        public Vector3 EmissiveFactor { get; init; } = Vector3.Zero;
        public int BaseColorImageIdx { get; init; } = -1;
        public int EmissiveImageIdx { get; init; } = -1;
        public string AlphaMode { get; init; } = "OPAQUE";
        public float AlphaCutoff { get; init; } = 0.5f;
        public bool DoubleSided { get; init; }
    }

    private sealed class GlbImageInfo
    {
        public string Name { get; init; } = "Tex";
        public byte[] RawBytes { get; init; } = Array.Empty<byte>();
    }

    public static ShowroomCompileResult CompileGlbToI3s(string glbPath, ShowroomCompileOptions? options = null)
    {
        options ??= new ShowroomCompileOptions();
        byte[] glb = File.ReadAllBytes(glbPath);
        return CompileGlbBytesToI3s(glb, options);
    }

    public static ShowroomCompileResult CompileGlbBytesToI3s(byte[] glb, ShowroomCompileOptions? options = null)
    {
        options ??= new ShowroomCompileOptions();
        if (glb.Length < 20 || BitConverter.ToUInt32(glb, 0) != 0x46546C67u)
            throw new InvalidDataException("File bukan glTF Binary (.glb) yang valid.");

        uint version = BitConverter.ToUInt32(glb, 4);
        if (version != 2)
            throw new InvalidDataException($"Versi glTF tidak didukung: {version} (wajib glTF 2.0).");

        byte[]? jsonChunk = null;
        byte[]? binChunk = null;
        int offset = 12;
        while (offset + 8 <= glb.Length)
        {
            int chunkLen = (int)BitConverter.ToUInt32(glb, offset);
            uint chunkType = BitConverter.ToUInt32(glb, offset + 4);
            offset += 8;
            if (chunkLen < 0 || offset + chunkLen > glb.Length) break;

            if (chunkType == 0x4E4F534Au) // JSON
            {
                jsonChunk = glb[offset..(offset + chunkLen)];
            }
            else if (chunkType == 0x004E4942u) // BIN
            {
                binChunk = glb[offset..(offset + chunkLen)];
            }
            offset += chunkLen;
        }

        if (jsonChunk == null || binChunk == null)
            throw new InvalidDataException("Chunk JSON atau BIN tidak ditemukan dalam .glb.");

        using var jdoc = JsonDocument.Parse(jsonChunk);
        var root = jdoc.RootElement;

        var images = ParseGlbImages(root, binChunk);
        var materials = ParseGlbMaterials(root);
        var parts = ParseGlbSceneMeshes(root, binChunk);
        if (parts.Count == 0)
            throw new InvalidDataException("Tidak ada mesh segitiga yang ditemukan di file .glb.");

        return BuildI3R2(parts, materials, images, options);
    }

    // -----------------------------------------------------------------------
    // glTF 2.0 Binary Parsing
    // -----------------------------------------------------------------------
    private static List<GlbImageInfo> ParseGlbImages(JsonElement root, byte[] bin)
    {
        var list = new List<GlbImageInfo>();
        if (!root.TryGetProperty("images", out var imgs) || !root.TryGetProperty("bufferViews", out var bvs))
            return list;

        int idx = 0;
        foreach (var img in imgs.EnumerateArray())
        {
            string name = img.TryGetProperty("name", out var nEl) && !string.IsNullOrWhiteSpace(nEl.GetString())
                ? nEl.GetString()!
                : $"Texture_{idx:00}";
            byte[] raw = Array.Empty<byte>();
            if (img.TryGetProperty("bufferView", out var bvIdxEl))
            {
                var bv = bvs[bvIdxEl.GetInt32()];
                int byteOff = bv.TryGetProperty("byteOffset", out var oEl) ? oEl.GetInt32() : 0;
                int byteLen = bv.GetProperty("byteLength").GetInt32();
                if (byteOff >= 0 && byteOff + byteLen <= bin.Length)
                    raw = bin[byteOff..(byteOff + byteLen)];
            }
            list.Add(new GlbImageInfo { Name = SanitizeAscii(name), RawBytes = raw });
            idx++;
        }
        return list;
    }

    private static List<GlbMaterialInfo> ParseGlbMaterials(JsonElement root)
    {
        var list = new List<GlbMaterialInfo>();
        if (!root.TryGetProperty("materials", out var mats)) return list;

        bool hasTextures = root.TryGetProperty("textures", out var texArr);
        int ResolveImageIndex(JsonElement texInfo)
        {
            if (!hasTextures || !texInfo.TryGetProperty("index", out var tIdxEl)) return -1;
            int tIdx = tIdxEl.GetInt32();
            if (tIdx < 0 || tIdx >= texArr.GetArrayLength()) return -1;
            var texObj = texArr[tIdx];
            return texObj.TryGetProperty("source", out var srcEl) ? srcEl.GetInt32() : -1;
        }

        int idx = 0;
        foreach (var m in mats.EnumerateArray())
        {
            string name = m.TryGetProperty("name", out var nEl) && !string.IsNullOrWhiteSpace(nEl.GetString())
                ? nEl.GetString()!
                : $"Mat_{idx:00}";

            Vector4 baseColor = Vector4.One;
            int baseImg = -1;
            if (m.TryGetProperty("pbrMetallicRoughness", out var pbr))
            {
                if (pbr.TryGetProperty("baseColorFactor", out var bcf) && bcf.GetArrayLength() >= 4)
                    baseColor = new Vector4(bcf[0].GetSingle(), bcf[1].GetSingle(), bcf[2].GetSingle(), bcf[3].GetSingle());
                if (pbr.TryGetProperty("baseColorTexture", out var bct))
                    baseImg = ResolveImageIndex(bct);
            }

            Vector3 emis = Vector3.Zero;
            if (m.TryGetProperty("emissiveFactor", out var ef) && ef.GetArrayLength() >= 3)
                emis = new Vector3(ef[0].GetSingle(), ef[1].GetSingle(), ef[2].GetSingle());

            int emisImg = -1;
            if (m.TryGetProperty("emissiveTexture", out var et))
                emisImg = ResolveImageIndex(et);

            string alphaMode = m.TryGetProperty("alphaMode", out var am) ? (am.GetString() ?? "OPAQUE") : "OPAQUE";
            float cutoff = m.TryGetProperty("alphaCutoff", out var ac) ? ac.GetSingle() : 0.5f;
            bool dbl = m.TryGetProperty("doubleSided", out var ds) && ds.GetBoolean();

            list.Add(new GlbMaterialInfo
            {
                Name = SanitizeAscii(name),
                BaseColor = baseColor,
                EmissiveFactor = emis,
                BaseColorImageIdx = baseImg,
                EmissiveImageIdx = emisImg,
                AlphaMode = alphaMode,
                AlphaCutoff = cutoff,
                DoubleSided = dbl
            });
            idx++;
        }
        return list;
    }

    private static List<GlbMeshPart> ParseGlbSceneMeshes(JsonElement root, byte[] bin)
    {
        var result = new List<GlbMeshPart>();
        if (!root.TryGetProperty("meshes", out var meshes) ||
            !root.TryGetProperty("accessors", out var accessors) ||
            !root.TryGetProperty("bufferViews", out var bvs))
            return result;

        // Build node world matrices (glTF Y-Up)
        var meshTransforms = new Dictionary<int, List<(string NodeName, Matrix4x4 World)>>();
        if (root.TryGetProperty("nodes", out var nodes))
        {
            int nodeCount = nodes.GetArrayLength();
            var isChild = new bool[nodeCount];
            for (int i = 0; i < nodeCount; i++)
            {
                if (nodes[i].TryGetProperty("children", out var ch))
                    foreach (var c in ch.EnumerateArray())
                        if (c.GetInt32() < nodeCount) isChild[c.GetInt32()] = true;
            }

            void VisitNode(int ni, Matrix4x4 parent)
            {
                var node = nodes[ni];
                string nName = node.TryGetProperty("name", out var nEl) && !string.IsNullOrWhiteSpace(nEl.GetString())
                    ? nEl.GetString()!
                    : $"Node_{ni}";

                // Skip PB reference helper objects if exported by mistake
                if (nName.StartsWith("PB_Cam_", StringComparison.OrdinalIgnoreCase) ||
                    nName.StartsWith("PB_Ref_", StringComparison.OrdinalIgnoreCase))
                    return;

                Matrix4x4 local = ReadGlbNodeMatrix(node);
                Matrix4x4 world = local * parent;

                if (node.TryGetProperty("mesh", out var mEl))
                {
                    int mi = mEl.GetInt32();
                    if (!meshTransforms.TryGetValue(mi, out var list))
                    {
                        list = new();
                        meshTransforms[mi] = list;
                    }
                    list.Add((nName, world));
                }

                if (node.TryGetProperty("children", out var ch))
                    foreach (var c in ch.EnumerateArray())
                        VisitNode(c.GetInt32(), world);
            }

            for (int i = 0; i < nodeCount; i++)
                if (!isChild[i]) VisitNode(i, Matrix4x4.Identity);
        }

        for (int mi = 0; mi < meshes.GetArrayLength(); mi++)
        {
            var mesh = meshes[mi];
            string mName = mesh.TryGetProperty("name", out var mn) && !string.IsNullOrWhiteSpace(mn.GetString())
                ? mn.GetString()!
                : $"Mesh_{mi:00}";

            var instances = meshTransforms.TryGetValue(mi, out var lst)
                ? lst
                : new List<(string, Matrix4x4)> { (mName, Matrix4x4.Identity) };

            foreach (var (instName, worldYUp) in instances)
            {
                int pi = 0;
                foreach (var prim in mesh.GetProperty("primitives").EnumerateArray())
                {
                    int mode = prim.TryGetProperty("mode", out var mMode) ? mMode.GetInt32() : 4;
                    if (mode != 4) continue; // Triangles only

                    var attrs = prim.GetProperty("attributes");
                    if (!attrs.TryGetProperty("POSITION", out var posAccEl)) continue;

                    var rawPos = ReadVec3Accessor(accessors[posAccEl.GetInt32()], bvs, bin);
                    Vector3[] rawNrm = attrs.TryGetProperty("NORMAL", out var nrmAccEl)
                        ? ReadVec3Accessor(accessors[nrmAccEl.GetInt32()], bvs, bin)
                        : ComputeFlatNormals(rawPos);
                    Vector2[] rawUv0 = attrs.TryGetProperty("TEXCOORD_0", out var uv0AccEl)
                        ? ReadVec2Accessor(accessors[uv0AccEl.GetInt32()], bvs, bin)
                        : new Vector2[rawPos.Length];
                    Vector2[]? rawUv1 = attrs.TryGetProperty("TEXCOORD_1", out var uv1AccEl)
                        ? ReadVec2Accessor(accessors[uv1AccEl.GetInt32()], bvs, bin)
                        : null;

                    int[] rawIdx = prim.TryGetProperty("indices", out var idxAccEl)
                        ? ReadIndexAccessor(accessors[idxAccEl.GetInt32()], bvs, bin)
                        : Enumerable.Range(0, rawPos.Length).ToArray();

                    int matIdx = prim.TryGetProperty("material", out var matEl) ? matEl.GetInt32() : -1;

                    // Convert glTF Y-Up (x, y, z) -> Blender/PB Z-Up (-x, z, y) so root matrix (-1,0,0 / 0,0,1 / 0,1,0)
                    // restores exact Point Blank Y-Up coordinates (x, y, z) with matching PB cameras!
                    var zPos = new Vector3[rawPos.Length];
                    var zNrm = new Vector3[rawPos.Length];
                    for (int v = 0; v < rawPos.Length; v++)
                    {
                        Vector3 wp = Vector3.Transform(rawPos[v], worldYUp);
                        zPos[v] = new Vector3(-wp.X, wp.Z, wp.Y);

                        Vector3 wn = v < rawNrm.Length ? Vector3.TransformNormal(rawNrm[v], worldYUp) : Vector3.UnitY;
                        if (wn.LengthSquared() > 1e-8f) wn = Vector3.Normalize(wn);
                        zNrm[v] = new Vector3(-wn.X, wn.Z, wn.Y);
                    }

                    // Split into <= 60,000-vertex chunks to stay safely below IIA2 uint16 limit (65,535)
                    foreach (var chunk in SplitIntoUint16Parts(SanitizeAscii($"{instName}_{pi}"), zPos, zNrm, rawUv0, rawUv1, rawIdx, matIdx))
                        result.Add(chunk);
                    pi++;
                }
            }
        }
        return result;
    }

    private static List<GlbMeshPart> SplitIntoUint16Parts(
        string baseName, Vector3[] pos, Vector3[] nrm, Vector2[] uv0, Vector2[]? uv1, int[] indices, int matIdx)
    {
        var outParts = new List<GlbMeshPart>();
        const int MaxVerts = 60000;

        if (pos.Length <= MaxVerts)
        {
            // Flip winding order because root matrix has determinant +1? Check: det([[-1,0,0],[0,0,1],[0,1,0]]) = (-1)*(-1) = +1!
            // And glTF->PB Z-Up (-x, z, y) also has det = +1, so winding is preserved!
            var u16 = new ushort[indices.Length];
            for (int i = 0; i < indices.Length; i++) u16[i] = (ushort)Math.Clamp(indices[i], 0, pos.Length - 1);
            outParts.Add(new GlbMeshPart
            {
                Name = baseName,
                Positions = pos,
                Normals = nrm,
                Uv0 = uv0,
                Uv1 = uv1,
                Indices = u16,
                MaterialIndex = matIdx
            });
            return outParts;
        }

        var remap = new Dictionary<int, ushort>();
        var pList = new List<Vector3>();
        var nList = new List<Vector3>();
        var u0List = new List<Vector2>();
        var u1List = uv1 != null ? new List<Vector2>() : null;
        var iList = new List<ushort>();
        int chunkNo = 0;

        void Flush()
        {
            if (iList.Count == 0) return;
            outParts.Add(new GlbMeshPart
            {
                Name = $"{baseName}_c{chunkNo++}",
                Positions = pList.ToArray(),
                Normals = nList.ToArray(),
                Uv0 = u0List.ToArray(),
                Uv1 = u1List?.ToArray(),
                Indices = iList.ToArray(),
                MaterialIndex = matIdx
            });
            remap.Clear(); pList.Clear(); nList.Clear(); u0List.Clear(); u1List?.Clear(); iList.Clear();
        }

        for (int t = 0; t + 2 < indices.Length; t += 3)
        {
            if (pList.Count + 3 > MaxVerts) Flush();
            for (int k = 0; k < 3; k++)
            {
                int vi = Math.Clamp(indices[t + k], 0, pos.Length - 1);
                if (!remap.TryGetValue(vi, out ushort nv))
                {
                    nv = (ushort)pList.Count;
                    remap[vi] = nv;
                    pList.Add(pos[vi]);
                    nList.Add(vi < nrm.Length ? nrm[vi] : Vector3.UnitZ);
                    u0List.Add(vi < uv0.Length ? uv0[vi] : Vector2.Zero);
                    u1List?.Add(vi < uv1!.Length ? uv1[vi] : Vector2.Zero);
                }
                iList.Add(nv);
            }
        }
        Flush();
        return outParts;
    }

    private static Matrix4x4 ReadGlbNodeMatrix(JsonElement node)
    {
        if (node.TryGetProperty("matrix", out var m) && m.GetArrayLength() == 16)
        {
            return new Matrix4x4(
                m[0].GetSingle(), m[1].GetSingle(), m[2].GetSingle(), m[3].GetSingle(),
                m[4].GetSingle(), m[5].GetSingle(), m[6].GetSingle(), m[7].GetSingle(),
                m[8].GetSingle(), m[9].GetSingle(), m[10].GetSingle(), m[11].GetSingle(),
                m[12].GetSingle(), m[13].GetSingle(), m[14].GetSingle(), m[15].GetSingle());
        }

        Vector3 t = Vector3.Zero;
        Quaternion r = Quaternion.Identity;
        Vector3 s = Vector3.One;

        if (node.TryGetProperty("translation", out var tr) && tr.GetArrayLength() >= 3)
            t = new Vector3(tr[0].GetSingle(), tr[1].GetSingle(), tr[2].GetSingle());
        if (node.TryGetProperty("rotation", out var ro) && ro.GetArrayLength() >= 4)
            r = new Quaternion(ro[0].GetSingle(), ro[1].GetSingle(), ro[2].GetSingle(), ro[3].GetSingle());
        if (node.TryGetProperty("scale", out var sc) && sc.GetArrayLength() >= 3)
            s = new Vector3(sc[0].GetSingle(), sc[1].GetSingle(), sc[2].GetSingle());

        return Matrix4x4.CreateScale(s) * Matrix4x4.CreateFromQuaternion(r) * Matrix4x4.CreateTranslation(t);
    }

    private static (int Offset, int Stride, int Count, int CompType) GetAccessorLayout(JsonElement acc, JsonElement bvs, int elemFloats)
    {
        int count = acc.GetProperty("count").GetInt32();
        int compType = acc.GetProperty("componentType").GetInt32();
        int accOff = acc.TryGetProperty("byteOffset", out var ao) ? ao.GetInt32() : 0;
        var bv = bvs[acc.GetProperty("bufferView").GetInt32()];
        int bvOff = bv.TryGetProperty("byteOffset", out var bo) ? bo.GetInt32() : 0;
        int compSize = compType switch { 5121 => 1, 5123 => 2, 5125 => 4, 5126 => 4, _ => 4 };
        int stride = bv.TryGetProperty("byteStride", out var bs) ? bs.GetInt32() : compSize * elemFloats;
        return (bvOff + accOff, stride, count, compType);
    }

    private static Vector3[] ReadVec3Accessor(JsonElement acc, JsonElement bvs, byte[] bin)
    {
        var (off, stride, count, _) = GetAccessorLayout(acc, bvs, 3);
        var arr = new Vector3[count];
        for (int i = 0; i < count; i++)
        {
            int p = off + i * stride;
            arr[i] = new Vector3(
                BitConverter.ToSingle(bin, p),
                BitConverter.ToSingle(bin, p + 4),
                BitConverter.ToSingle(bin, p + 8));
        }
        return arr;
    }

    private static Vector2[] ReadVec2Accessor(JsonElement acc, JsonElement bvs, byte[] bin)
    {
        var (off, stride, count, _) = GetAccessorLayout(acc, bvs, 2);
        var arr = new Vector2[count];
        for (int i = 0; i < count; i++)
        {
            int p = off + i * stride;
            arr[i] = new Vector2(
                BitConverter.ToSingle(bin, p),
                BitConverter.ToSingle(bin, p + 4));
        }
        return arr;
    }

    private static int[] ReadIndexAccessor(JsonElement acc, JsonElement bvs, byte[] bin)
    {
        var (off, stride, count, compType) = GetAccessorLayout(acc, bvs, 1);
        var arr = new int[count];
        for (int i = 0; i < count; i++)
        {
            int p = off + i * stride;
            arr[i] = compType switch
            {
                5121 => bin[p],
                5123 => BitConverter.ToUInt16(bin, p),
                5125 => (int)BitConverter.ToUInt32(bin, p),
                _ => BitConverter.ToUInt16(bin, p)
            };
        }
        return arr;
    }

    private static Vector3[] ComputeFlatNormals(Vector3[] pos)
    {
        var n = new Vector3[pos.Length];
        Array.Fill(n, Vector3.UnitY);
        return n;
    }

    // -----------------------------------------------------------------------
    // Zepetto I3R2 (.i3s) Builder
    // -----------------------------------------------------------------------
    private static ShowroomCompileResult BuildI3R2(
        List<GlbMeshPart> parts,
        List<GlbMaterialInfo> materials,
        List<GlbImageInfo> images,
        ShowroomCompileOptions options)
    {
        var notes = new List<string>();
        var strings = new List<string>();
        var strMap = new Dictionary<string, uint>(StringComparer.Ordinal);
        uint AddStr(string s)
        {
            if (strMap.TryGetValue(s, out uint idx)) return idx;
            uint n = (uint)strings.Count;
            strings.Add(s);
            strMap[s] = n;
            return n;
        }

        var objs = new List<(uint TypeIdx, uint ObjId, byte[] Payload, long DirSizeDelta)>();
        uint nextOid = 1;
        uint AddObj(string className, byte[] payload, long dirSizeDelta = 0)
        {
            uint tidx = AddStr(className);
            uint oid = nextOid++;
            objs.Add((tidx, oid, payload, dirSizeDelta));
            return oid;
        }

        // Pre-encode embedded textures (resized to power-of-two <= MaxTextureDimension)
        var imageTexOids = new Dictionary<int, uint>();
        for (int i = 0; i < images.Count; i++)
        {
            var img = images[i];
            if (img.RawBytes.Length == 0) continue;
            try
            {
                byte[] i3ib = EncodeRawImageToPotI3ib(img.RawBytes, $"Custom/{options.ThemeName}/{img.Name}.tga", options.MaxTextureDimension, options.MipCount);
                uint oid = AddObj("i3Texture", i3ib);
                imageTexOids[i] = oid;
            }
            catch (Exception ex)
            {
                notes.Add($"Lewati tekstur {img.Name}: {ex.Message}");
            }
        }

        // Create default 4x4 white fallback texture if needed for untextured materials
        uint fallbackWhiteTexOid = 0;
        uint GetFallbackWhiteTex()
        {
            if (fallbackWhiteTexOid != 0) return fallbackWhiteTexOid;
            byte[] white = new byte[4 * 4 * 4];
            Array.Fill(white, (byte)255);
            byte[] i3ib = I3TextureCodec.EncodeBgra32ToI3ib(white, 4, 4, $"Custom/{options.ThemeName}/WhiteFallback.tga", I3PixelFormat.Dxt1Alpha, 1);
            fallbackWhiteTexOid = AddObj("i3Texture", i3ib);
            return fallbackWhiteTexOid;
        }

        // Root coordinate conversion matrix (-1,0,0 / 0,0,1 / 0,1,0) and identity Scene Root matrix
        uint rootMatOid = AddObj("i3MatrixObject", BuildMatrixBytes(new Matrix4x4(
            -1, 0, 0, 0,
             0, 0, 1, 0,
             0, 1, 0, 0,
             0, 0, 0, 1)));

        uint sceneRootMatOid = AddObj("i3MatrixObject", BuildMatrixBytes(Matrix4x4.Identity));
        uint lightingEnableOid = AddObj("i3LightingEnableAttr", new byte[] { 1 });
        uint lightingDisableOid = AddObj("i3LightingEnableAttr", new byte[] { 0 });
        uint zWriteDisableOid = AddObj("i3ZWriteEnableAttr", new byte[] { 0 });

        var attrSetOids = new List<uint>();
        int totalVerts = 0;
        int totalTris = 0;

        foreach (var part in parts)
        {
            var mat = part.MaterialIndex >= 0 && part.MaterialIndex < materials.Count
                ? materials[part.MaterialIndex]
                : new GlbMaterialInfo { Name = "DefaultMat" };

            bool isAdditiveMat = mat.Name.Contains("ADDITIVE", StringComparison.OrdinalIgnoreCase);
            bool isUnlitMat = isAdditiveMat || mat.Name.Contains("UNLIT", StringComparison.OrdinalIgnoreCase) ||
                              mat.Name.Contains("NightSky", StringComparison.OrdinalIgnoreCase) ||
                              mat.EmissiveFactor.Length() > 0.85f;
            var attrIds = new List<uint> { isUnlitMat ? lightingDisableOid : lightingEnableOid };

            // Diffuse Texture
            uint diffTexOid = (mat.BaseColorImageIdx >= 0 && imageTexOids.TryGetValue(mat.BaseColorImageIdx, out uint dto))
                ? dto
                : GetFallbackWhiteTex();
            attrIds.Add(AddObj("i3TextureEnableAttr", new byte[] { 1 }));
            attrIds.Add(AddObj("i3TextureBindAttr", BuildTextureBindBytes(diffTexOid)));

            // Optional Emissive Map
            if (mat.EmissiveImageIdx >= 0 && imageTexOids.TryGetValue(mat.EmissiveImageIdx, out uint eto))
            {
                attrIds.Add(AddObj("i3EmissiveMapEnableAttr", new byte[] { 1 }));
                // Zepetto i3EmissiveMapBindAttr writes 4 bytes to stream with dir size 8 (+4 delta)
                attrIds.Add(AddObj("i3EmissiveMapBindAttr", BitConverter.GetBytes(eto), dirSizeDelta: 4));
            }

            // Material & Specular Highlights
            attrIds.Add(AddObj("i3MaterialAttr", BuildMaterialAttrBytes(mat)));
            attrIds.Add(AddObj("i3SpecHighlightsAttr", BuildSpecAttrBytes()));

            // Alpha / Blend / Depth Write / Double-Sided
            if (string.Equals(mat.AlphaMode, "MASK", StringComparison.OrdinalIgnoreCase))
            {
                attrIds.Add(AddObj("i3AlphaTestEnableAttr", new byte[] { 1 }));
                byte refByte = (byte)Math.Clamp((int)MathF.Round(mat.AlphaCutoff * 255f), 1, 254);
                attrIds.Add(AddObj("i3AlphaFuncAttr", new byte[] { refByte, 0, 0, 0, 5 })); // D3DCMP_GREATER
            }
            else if (string.Equals(mat.AlphaMode, "BLEND", StringComparison.OrdinalIgnoreCase) || isAdditiveMat)
            {
                attrIds.Add(AddObj("i3BlendEnableAttr", new byte[] { 1 }));
                attrIds.Add(AddObj("i3BlendModeAttr", isAdditiveMat
                    ? new byte[] { 5, 2, 1 }   // D3DBLEND_SRCALPHA, D3DBLEND_ONE (Additive)
                    : new byte[] { 5, 6, 1 })); // D3DBLEND_SRCALPHA, D3DBLEND_INVSRCALPHA
                attrIds.Add(zWriteDisableOid);
            }

            if (mat.DoubleSided)
            {
                attrIds.Add(AddObj("i3FaceCullModeAttr", new byte[] { 1 })); // NONE (2-sided)
            }

            // VertexArray (VA30), IndexArray (IIA2 with mask16=0 unencrypted), GeometryAttr (GEO2), Geometry
            uint vaOid = AddObj("i3VertexArray", BuildVa30Bytes(part, out Vector3 bmin, out Vector3 bmax));
            uint iaOid = AddObj("i3IndexArray", BuildIia2Bytes(part.Indices));
            uint gaOid = AddObj("i3GeometryAttr", BuildGeo2Bytes(part.Indices.Length / 3, vaOid, iaOid, bmin, bmax));
            uint geomOid = AddObj("i3Geometry", BuildGeometryNodeBytes(part.Name, gaOid));

            string attrSetName = $"{part.Name}_{mat.Name}";
            if (attrSetName.Length > 60) attrSetName = attrSetName[..60];
            uint attrSetOid = AddObj("i3AttrSet", BuildAttrSetBytes(attrSetName, new[] { geomOid }, attrIds, bmin, bmax));
            attrSetOids.Add(attrSetOid);

            totalVerts += part.Positions.Length;
            totalTris += part.Indices.Length / 3;
        }

        uint sceneRootOid = AddObj("i3Transform", BuildTransformNodeBytes("Scene Root", attrSetOids, sceneRootMatOid, flags: 0x00002028u));
        uint topRootOid = AddObj("i3Transform", BuildTransformNodeBytes(string.Empty, new[] { sceneRootOid }, rootMatOid, flags: 0x00002428u));
        uint sgiOid = AddObj("i3SceneGraphInfo", BuildSceneGraphInfoBytes(topRootOid));

        // Assemble final I3R2 binary
        byte[] strTable = Encoding.ASCII.GetBytes(string.Join("\r\n", strings) + "\0\0");
        uint strCnt = (uint)strings.Count;
        uint objCnt = (uint)objs.Count;
        ulong strOff = I3R2ShowroomDocument.HeaderSize;
        ulong strSz = (ulong)strTable.Length;
        ulong objOff = strOff + strSz;
        ulong objDirSz = (ulong)objCnt * I3R2ShowroomDocument.ObjectEntrySize;
        ulong cursor = objOff + objDirSz;

        long totalBytes = (long)cursor;
        foreach (var o in objs) totalBytes += o.Payload.Length;

        byte[] outBuf = new byte[totalBytes];
        outBuf[0] = (byte)'I'; outBuf[1] = (byte)'3'; outBuf[2] = (byte)'R'; outBuf[3] = (byte)'2';
        BitConverter.GetBytes((ushort)1).CopyTo(outBuf, 8);
        BitConverter.GetBytes((ushort)9).CopyTo(outBuf, 10);
        BitConverter.GetBytes(strCnt).CopyTo(outBuf, 12);
        BitConverter.GetBytes(strOff).CopyTo(outBuf, 16);
        BitConverter.GetBytes(strSz).CopyTo(outBuf, 24);
        BitConverter.GetBytes(objCnt).CopyTo(outBuf, 32);
        BitConverter.GetBytes(objOff).CopyTo(outBuf, 36);
        BitConverter.GetBytes(objDirSz).CopyTo(outBuf, 44);
        BitConverter.GetBytes(sgiOid).CopyTo(outBuf, 52);

        Buffer.BlockCopy(strTable, 0, outBuf, (int)strOff, strTable.Length);

        for (int i = 0; i < objs.Count; i++)
        {
            var o = objs[i];
            int eo = (int)objOff + i * I3R2ShowroomDocument.ObjectEntrySize;
            ulong dirSz = (ulong)Math.Max(0L, o.Payload.Length + o.DirSizeDelta);
            BitConverter.GetBytes(o.TypeIdx).CopyTo(outBuf, eo + 0);
            BitConverter.GetBytes(o.ObjId).CopyTo(outBuf, eo + 4);
            BitConverter.GetBytes(0u).CopyTo(outBuf, eo + 8);
            BitConverter.GetBytes(cursor).CopyTo(outBuf, eo + 12);
            BitConverter.GetBytes(dirSz).CopyTo(outBuf, eo + 20);

            if (o.Payload.Length > 0)
            {
                Buffer.BlockCopy(o.Payload, 0, outBuf, (int)cursor, o.Payload.Length);
                cursor += (ulong)o.Payload.Length;
            }
        }

        // Self-verify parseability before returning
        var verifyDoc = I3R2ShowroomDocument.Parse(outBuf);
        notes.Add($"Compiled I3R2 terverifikasi: {verifyDoc.Objects.Count} objek, {verifyDoc.TotalTriangles:N0} tris, {verifyDoc.Textures.Count} tekstur.");

        return new ShowroomCompileResult
        {
            I3sBytes = outBuf,
            MeshParts = parts.Count,
            TotalVertices = totalVerts,
            TotalTriangles = totalTris,
            EmbeddedTextures = imageTexOids.Count + (fallbackWhiteTexOid != 0 ? 1 : 0),
        };
    }

    private static byte[] EncodeRawImageToPotI3ib(byte[] imgBytes, string internalName, int maxDim, int mipCount)
    {
        using var ms = new MemoryStream(imgBytes);
        var decoder = BitmapDecoder.Create(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        BitmapSource frame = decoder.Frames[0];

        int targetW = ClampToPowerOfTwo(frame.PixelWidth, maxDim);
        int targetH = ClampToPowerOfTwo(frame.PixelHeight, maxDim);

        BitmapSource resized = frame;
        if (targetW != frame.PixelWidth || targetH != frame.PixelHeight)
        {
            resized = new TransformedBitmap(frame, new ScaleTransform(
                (double)targetW / frame.PixelWidth,
                (double)targetH / frame.PixelHeight));
        }

        var conv = new FormatConvertedBitmap(resized, PixelFormats.Bgra32, null, 0);
        byte[] bgra = new byte[targetW * targetH * 4];
        conv.CopyPixels(bgra, targetW * 4, 0);

        return I3TextureCodec.EncodeBgra32ToI3ib(bgra, targetW, targetH, internalName, requestedFormat: null, mipCount: mipCount);
    }

    private static int ClampToPowerOfTwo(int v, int maxDim)
    {
        int capped = Math.Clamp(v, 4, Math.Max(64, maxDim));
        int p = 4;
        while (p * 2 <= capped) p *= 2;
        if (p * 2 <= maxDim && Math.Abs(p * 2 - capped) < Math.Abs(capped - p)) p *= 2;
        return p;
    }

    private static byte[] BuildMatrixBytes(Matrix4x4 m)
    {
        byte[] b = new byte[64];
        float[] vals = { m.M11, m.M12, m.M13, m.M14, m.M21, m.M22, m.M23, m.M24, m.M31, m.M32, m.M33, m.M34, m.M41, m.M42, m.M43, m.M44 };
        for (int i = 0; i < 16; i++) BitConverter.GetBytes(vals[i]).CopyTo(b, i * 4);
        return b;
    }

    private static byte[] BuildTextureBindBytes(uint texOid)
    {
        byte[] b = new byte[8];
        BitConverter.GetBytes(texOid).CopyTo(b, 0);
        return b;
    }

    private static byte[] BuildMaterialAttrBytes(GlbMaterialInfo m)
    {
        byte[] b = new byte[68];
        WriteVec4(b, 0, new Vector4(m.EmissiveFactor.X, m.EmissiveFactor.Y, m.EmissiveFactor.Z, 0f));
        WriteVec4(b, 16, m.BaseColor);
        WriteVec4(b, 32, new Vector4(0.55f, 0.55f, 0.55f, 1.0f));
        WriteVec4(b, 48, new Vector4(0.25f, 0.25f, 0.25f, 1.0f));
        BitConverter.GetBytes(12.8f).CopyTo(b, 64);
        return b;
    }

    private static byte[] BuildSpecAttrBytes()
    {
        byte[] b = new byte[16];
        b[0] = (byte)'S'; b[1] = (byte)'H'; b[2] = (byte)'L'; b[3] = (byte)'1';
        BitConverter.GetBytes(10.0f).CopyTo(b, 8);
        BitConverter.GetBytes(1.0f).CopyTo(b, 12);
        return b;
    }

    private static byte[] BuildVa30Bytes(GlbMeshPart part, out Vector3 bmin, out Vector3 bmax)
    {
        bool hasUv1 = part.Uv1 != null && part.Uv1.Length == part.Positions.Length;
        uint fmt = hasUv1 ? 0x0883u : 0x0483u;
        int stride = hasUv1 ? 40 : 32;
        int vcnt = part.Positions.Length;

        byte[] b = new byte[40 + vcnt * stride];
        b[0] = (byte)'V'; b[1] = (byte)'A'; b[2] = (byte)'3'; b[3] = (byte)'0';
        BitConverter.GetBytes(fmt).CopyTo(b, 4);
        BitConverter.GetBytes((uint)vcnt).CopyTo(b, 8);
        // Flags matching PB Showroom VA30 header
        b[16] = 0x11; b[17] = 0x81; b[18] = 0x11; b[19] = 0x01;

        bmin = new Vector3(1e9f, 1e9f, 1e9f);
        bmax = new Vector3(-1e9f, -1e9f, -1e9f);

        for (int i = 0; i < vcnt; i++)
        {
            int o = 40 + i * stride;
            Vector3 p = part.Positions[i];
            Vector3 n = i < part.Normals.Length ? part.Normals[i] : Vector3.UnitZ;
            Vector2 u0 = i < part.Uv0.Length ? part.Uv0[i] : Vector2.Zero;

            bmin = Vector3.Min(bmin, p);
            bmax = Vector3.Max(bmax, p);

            BitConverter.GetBytes(p.X).CopyTo(b, o + 0);
            BitConverter.GetBytes(p.Y).CopyTo(b, o + 4);
            BitConverter.GetBytes(p.Z).CopyTo(b, o + 8);
            BitConverter.GetBytes(n.X).CopyTo(b, o + 12);
            BitConverter.GetBytes(n.Y).CopyTo(b, o + 16);
            BitConverter.GetBytes(n.Z).CopyTo(b, o + 20);
            BitConverter.GetBytes(u0.X).CopyTo(b, o + 24);
            BitConverter.GetBytes(u0.Y).CopyTo(b, o + 28);

            if (hasUv1)
            {
                Vector2 u1 = part.Uv1![i];
                BitConverter.GetBytes(u1.X).CopyTo(b, o + 32);
                BitConverter.GetBytes(u1.Y).CopyTo(b, o + 36);
            }
        }
        return b;
    }

    private static byte[] BuildIia2Bytes(ushort[] indices)
    {
        byte[] b = new byte[32 + indices.Length * 2];
        b[0] = (byte)'I'; b[1] = (byte)'I'; b[2] = (byte)'A'; b[3] = (byte)'2';
        BitConverter.GetBytes((uint)indices.Length).CopyTo(b, 4);
        // offset 20 = mask16 = 0 => unencrypted raw uint16 indices (PointBlank.exe 0x00447190 skips decrypt)
        for (int i = 0; i < indices.Length; i++)
            BitConverter.GetBytes(indices[i]).CopyTo(b, 32 + i * 2);
        return b;
    }

    private static byte[] BuildGeo2Bytes(int primCnt, uint vaOid, uint iaOid, Vector3 bmin, Vector3 bmax)
    {
        byte[] b = new byte[65];
        b[0] = (byte)'G'; b[1] = (byte)'E'; b[2] = (byte)'O'; b[3] = (byte)'2';
        b[4] = 4; // I3G_PRIM_TRILIST
        BitConverter.GetBytes((uint)primCnt).CopyTo(b, 5);
        BitConverter.GetBytes(0u).CopyTo(b, 9); // startIndex
        BitConverter.GetBytes(vaOid).CopyTo(b, 13);
        BitConverter.GetBytes(iaOid).CopyTo(b, 17);
        BitConverter.GetBytes(0u).CopyTo(b, 21);
        BitConverter.GetBytes(bmin.X).CopyTo(b, 25);
        BitConverter.GetBytes(bmin.Y).CopyTo(b, 29);
        BitConverter.GetBytes(bmin.Z).CopyTo(b, 33);
        BitConverter.GetBytes(bmax.X).CopyTo(b, 37);
        BitConverter.GetBytes(bmax.Y).CopyTo(b, 41);
        BitConverter.GetBytes(bmax.Z).CopyTo(b, 45);
        return b;
    }

    private static byte[] BuildGeometryNodeBytes(string name, uint gaOid)
    {
        byte[] nb = Encoding.ASCII.GetBytes(name.Length > 60 ? name[..60] : name);
        using var ms = new MemoryStream();
        ms.WriteByte((byte)nb.Length);
        ms.Write(nb);
        ms.Write(Encoding.ASCII.GetBytes("INF2"));
        ms.Write(BitConverter.GetBytes(0x00002020u));
        ms.Write(BitConverter.GetBytes(0u)); // child count
        ms.Write(BitConverter.GetBytes(0u)); // has bound
        ms.Write(BitConverter.GetBytes(1u)); // geom attr count
        ms.Write(BitConverter.GetBytes(gaOid));
        return ms.ToArray();
    }

    private static byte[] BuildAttrSetBytes(string name, IReadOnlyList<uint> children, IReadOnlyList<uint> attrs, Vector3 bmin, Vector3 bmax)
    {
        byte[] nb = Encoding.ASCII.GetBytes(name.Length > 64 ? name[..64] : name);
        using var ms = new MemoryStream();
        ms.WriteByte((byte)nb.Length);
        ms.Write(nb);
        ms.Write(Encoding.ASCII.GetBytes("INF2"));
        ms.Write(BitConverter.GetBytes(0x00002020u));
        ms.Write(BitConverter.GetBytes((uint)children.Count));
        ms.Write(BitConverter.GetBytes(1u)); // has bound
        foreach (uint c in children) ms.Write(BitConverter.GetBytes(c));
        ms.Write(BitConverter.GetBytes(bmin.X));
        ms.Write(BitConverter.GetBytes(bmin.Y));
        ms.Write(BitConverter.GetBytes(bmin.Z));
        ms.Write(BitConverter.GetBytes(bmax.X));
        ms.Write(BitConverter.GetBytes(bmax.Y));
        ms.Write(BitConverter.GetBytes(bmax.Z));

        ms.Write(Encoding.ASCII.GetBytes("ATS1"));
        ms.Write(BitConverter.GetBytes((uint)attrs.Count));
        ms.Write(BitConverter.GetBytes(10u)); // priority
        ms.Write(BitConverter.GetBytes(0u));  // pad
        foreach (uint a in attrs) ms.Write(BitConverter.GetBytes(a));
        return ms.ToArray();
    }

    private static byte[] BuildTransformNodeBytes(string name, IReadOnlyList<uint> children, uint matObjOid, uint flags)
    {
        byte[] nb = Encoding.ASCII.GetBytes(name.Length > 64 ? name[..64] : name);
        using var ms = new MemoryStream();
        ms.WriteByte((byte)nb.Length);
        ms.Write(nb);
        ms.Write(Encoding.ASCII.GetBytes("INF2"));
        ms.Write(BitConverter.GetBytes(flags));
        ms.Write(BitConverter.GetBytes((uint)children.Count));
        ms.Write(BitConverter.GetBytes(0u)); // has bound
        foreach (uint c in children) ms.Write(BitConverter.GetBytes(c));
        ms.Write(BitConverter.GetBytes(matObjOid));
        ms.Write(BitConverter.GetBytes(0u)); // cache/anim ref = 0
        return ms.ToArray();
    }

    private static byte[] BuildSceneGraphInfoBytes(uint rootNodeOid)
    {
        byte[] b = new byte[41];
        b[0] = 0; // empty name
        b[1] = (byte)'S'; b[2] = (byte)'G'; b[3] = (byte)'I'; b[4] = (byte)'1';
        BitConverter.GetBytes(rootNodeOid).CopyTo(b, 17);
        return b;
    }

    private static void WriteVec4(byte[] dst, int off, Vector4 v)
    {
        BitConverter.GetBytes(v.X).CopyTo(dst, off + 0);
        BitConverter.GetBytes(v.Y).CopyTo(dst, off + 4);
        BitConverter.GetBytes(v.Z).CopyTo(dst, off + 8);
        BitConverter.GetBytes(v.W).CopyTo(dst, off + 12);
    }

    private static string SanitizeAscii(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
            sb.Append(c is >= ' ' and <= '~' ? c : '_');
        string res = sb.ToString().Trim();
        return string.IsNullOrEmpty(res) ? "Node" : res;
    }
}
