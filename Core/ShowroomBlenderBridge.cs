using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace PBShowroomStudio.Core;

/// <summary>
/// Live TCP JSON bridge to Blender on 127.0.0.1:9876 (shared protocol with PBEmoteStudio / PBAnimStudio).
/// Supports generating the Point Blank Showroom starter template (6 exact cameras + 1.75m character dummy),
/// sending an existing I3R2 showroom into Blender with textures, and pulling a sculpted Blender stage as .glb -> .i3s.
/// </summary>
public static class ShowroomBlenderBridge
{
    public const int DefaultPort = 9876;

    public static async Task<(bool Ok, string Response)> SendCommandAsync(string type, object parameters, int port = DefaultPort)
    {
        try
        {
            using var tcp = new TcpClient();
            var connectTask = tcp.ConnectAsync("127.0.0.1", port);
            var completed = await Task.WhenAny(connectTask, Task.Delay(2500));
            if (completed != connectTask)
                return (false, $"Timeout menghubungi Blender di 127.0.0.1:{port}. Pastikan addon Blender socket aktif.");
            await connectTask;

            using var stream = tcp.GetStream();
            stream.ReadTimeout = 60000;
            stream.WriteTimeout = 8000;

            string req = JsonSerializer.Serialize(new { type, @params = parameters });
            await stream.WriteAsync(Encoding.UTF8.GetBytes(req));

            using var ms = new MemoryStream();
            byte[] buf = new byte[65536];
            while (true)
            {
                int n = await stream.ReadAsync(buf);
                if (n <= 0) break;
                ms.Write(buf, 0, n);
                string txt = Encoding.UTF8.GetString(ms.ToArray());
                try
                {
                    using var doc = JsonDocument.Parse(txt);
                    return (true, txt);
                }
                catch (JsonException) { }
            }
            return (true, Encoding.UTF8.GetString(ms.ToArray()));
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public static Task<(bool Ok, string Response)> PingAsync(int port = DefaultPort) =>
        SendCommandAsync("execute_code", new { code = "import bpy; print('PBShowroomStudio PING OK:', bpy.app.version_string)" }, port);

    /// <summary>
    /// Creates a clean Point Blank Showroom starter template inside Blender:
    /// - Collections: 01_Static_Opaque, 02_Alpha_Transparent, 03_Emissive_Neon, 04_PB_References
    /// - Floor plane at Z=0 (12m x 12m)
    /// - PB_Ref_Character_175cm dummy + weapon stand plinth at (0,0,0)
    /// - All 6 exact Point Blank cameras (Lobby, LobbyZoom, Shop, ShopZoom, Clan, ClanZoom, FOV 52.6 deg)
    /// </summary>
    public static Task<(bool Ok, string Response)> SendStarterTemplateAsync(int port = DefaultPort)
    {
        const string py = @"
import bpy, math
from mathutils import Vector, Quaternion

scene = bpy.context.scene

def get_or_create_col(name):
    col = bpy.data.collections.get(name)
    if col is None:
        col = bpy.data.collections.new(name)
        scene.collection.children.link(col)
    return col

c_opaque = get_or_create_col('01_Static_Opaque')
c_alpha  = get_or_create_col('02_Alpha_Transparent')
c_emis   = get_or_create_col('03_Emissive_Neon')
c_ref    = get_or_create_col('04_PB_References')

# Clear old PB_Ref_* and PB_Cam_* objects before rebuilding
for obj in list(bpy.data.objects):
    if obj.name.startswith('PB_Cam_') or obj.name.startswith('PB_Ref_'):
        bpy.data.objects.remove(obj, do_unlink=True)

def link_only(obj, col):
    for c in list(obj.users_collection):
        c.objects.unlink(obj)
    col.objects.link(obj)

# Starter floor stage if scene has no user meshes yet
if 'Showroom_Floor' not in bpy.data.objects:
    bpy.ops.mesh.primitive_plane_add(size=12.0, location=(0.0, 0.0, 0.0))
    fl = bpy.context.active_object
    fl.name = 'Showroom_Floor'
    link_only(fl, c_opaque)
    mat = bpy.data.materials.new('Showroom_Floor_Mat')
    mat.use_nodes = True
    bsdf = mat.node_tree.nodes.get('Principled BSDF')
    if bsdf:
        bsdf.inputs['Base Color'].default_value = (0.14, 0.17, 0.22, 1.0)
    fl.data.materials.append(mat)

# Character 1.75m reference dummy (ignored by PBShowroomStudio compiler because of PB_Ref_ prefix)
bpy.ops.mesh.primitive_cylinder_add(vertices=16, radius=0.22, depth=1.75, location=(0.0, 0.0, 0.875))
char_ref = bpy.context.active_object
char_ref.name = 'PB_Ref_Character_175cm'
char_ref.display_type = 'WIRE'
link_only(char_ref, c_ref)

bpy.ops.mesh.primitive_cube_add(size=0.75, location=(0.0, 0.0, 0.015))
plinth = bpy.context.active_object
plinth.name = 'PB_Ref_WeaponStand_Origin'
plinth.scale = (1.0, 1.0, 0.04)
plinth.display_type = 'WIRE'
link_only(plinth, c_ref)

# Exact 6 Point Blank Cameras from UI_Showroom_V12.i3Pack (converted into Blender Z-Up matching glTF->I3R2 compiler)
# PB Y-Up pos (x,y,z) corresponds to Blender Z-Up (x, -z, y) because glTF exports Blender (bx,by,bz) -> glTF (bx, bz, -by)
cams = [
    ('PB_Cam_Lobby',     (-2.247, -3.758, 0.757), (0.763, 0.640, 0.087)),
    ('PB_Cam_LobbyZoom', (-0.693, -1.583, 1.279), (0.763, 0.640, 0.087)),
    ('PB_Cam_Shop',      ( 1.145, -4.482, 0.854), (0.087, 0.996, 0.026)),
    ('PB_Cam_ShopZoom',  ( 0.934, -1.990, 1.446), (0.000, 1.000, 0.000)),
    ('PB_Cam_Clan',      (-3.845, -1.158, 0.744), (0.998, 0.015, 0.052)),
    ('PB_Cam_ClanZoom',  (-1.466, -0.464, 1.440), (1.000, 0.000, 0.000)),
]
for name, pos, look in cams:
    cd = bpy.data.cameras.new(name)
    cd.lens_unit = 'FOV'
    cd.angle = math.radians(52.6)
    cd.clip_start = 0.05
    cd.clip_end = 1000.0
    co = bpy.data.objects.new(name, cd)
    co.location = Vector(pos)
    co.rotation_euler = Vector(look).to_track_quat('-Z', 'Y').to_euler()
    c_ref.objects.link(co)
    if name == 'PB_Cam_Lobby':
        scene.camera = co

print('PBShowroomStudio: Starter template + 6 PB cameras created!')
";
        return SendCommandAsync("execute_code", new { code = py }, port);
    }

    /// <summary>
    /// Exports the currently loaded PB showroom (decrypted meshes + PNG textures) to a staging folder
    /// and builds the textured scene directly inside Blender via :9876.
    /// </summary>
    public static async Task<(bool Ok, string Message)> SendShowroomToBlenderAsync(I3R2ShowroomDocument doc, int port = DefaultPort)
    {
        string stem = Sanitize(Path.GetFileNameWithoutExtension(doc.SourcePath));
        string stageDir = Path.Combine(Path.GetTempPath(), "PBShowroomStudio", "export_" + stem);
        Directory.CreateDirectory(stageDir);
        string texDir = Path.Combine(stageDir, "textures");
        Directory.CreateDirectory(texDir);

        // Export embedded textures as PNG
        var texPathMap = new Dictionary<uint, string>();
        for (int i = 0; i < doc.Textures.Count; i++)
        {
            var t = doc.Textures[i];
            if (t.IsExternal || !doc.ObjectsById.TryGetValue(t.ObjectId, out var obj)) continue;
            var bmp = I3TextureCodec.DecodeToBitmap(obj.Payload);
            if (bmp == null) continue;
            string pngPath = Path.Combine(texDir, $"{i:00}_{Sanitize(Path.GetFileNameWithoutExtension(t.DisplayName))}.png");
            I3TextureCodec.SaveBitmapAsPng(bmp, pngPath);
            texPathMap[t.ObjectId] = pngPath;
        }

        // Write OBJ + MTL with Blender Z-Up coordinates matching our glTF->I3R2 compiler:
        // PB Y-Up (wx, wy, wz) -> Blender Z-Up (wx, -wz, wy)
        string objPath = Path.Combine(stageDir, stem + ".obj");
        string mtlPath = Path.Combine(stageDir, stem + ".mtl");
        var inv = CultureInfo.InvariantCulture;

        var usedMats = new Dictionary<string, (uint DiffTexId, uint EmisTexId, bool Blend)>();
        using (var sw = new StreamWriter(objPath, false, new UTF8Encoding(false)))
        {
            sw.WriteLine($"mtllib {Path.GetFileName(mtlPath)}");
            int vOffset = 1;
            int meshIdx = 0;
            foreach (var dm in doc.DrawMeshes)
            {
                if (dm.Positions.Length == 0 || dm.Indices.Length < 3) continue;
                string mKey = $"Mat_{dm.AttrSetId:X}_{dm.DiffuseTexId:X}";
                if (!usedMats.ContainsKey(mKey))
                    usedMats[mKey] = (dm.DiffuseTexId, dm.EmissiveTexId, dm.IsBlended);

                sw.WriteLine($"o {Sanitize(dm.Name)}_{meshIdx++}");
                sw.WriteLine($"usemtl {mKey}");

                Matrix4x4 w = dm.WorldMatrix;
                for (int i = 0; i < dm.Positions.Length; i++)
                {
                    Vector3 wp = Vector3.Transform(dm.Positions[i], w);
                    // PB Y-Up (wx, wy, wz) -> OBJ Y-Up (wx, wy, wz) because Blender's OBJ importer converts Y-Up -> Z-Up automatically!
                    sw.WriteLine(string.Create(inv, $"v {wp.X:0.######} {wp.Y:0.######} {wp.Z:0.######}"));
                }
                for (int i = 0; i < dm.Positions.Length; i++)
                {
                    Vector2 uv = i < dm.Uv0.Length ? dm.Uv0[i] : Vector2.Zero;
                    // Flip V for OBJ/Blender convention
                    sw.WriteLine(string.Create(inv, $"vt {uv.X:0.######} {(1f - uv.Y):0.######}"));
                }
                for (int i = 0; i < dm.Positions.Length; i++)
                {
                    Vector3 wn = i < dm.Normals.Length ? Vector3.TransformNormal(dm.Normals[i], w) : Vector3.UnitY;
                    if (wn.LengthSquared() > 1e-8f) wn = Vector3.Normalize(wn);
                    sw.WriteLine(string.Create(inv, $"vn {wn.X:0.######} {wn.Y:0.######} {wn.Z:0.######}"));
                }
                for (int i = 0; i + 2 < dm.Indices.Length; i += 3)
                {
                    int a = vOffset + dm.Indices[i];
                    int b = vOffset + dm.Indices[i + 1];
                    int c = vOffset + dm.Indices[i + 2];
                    sw.WriteLine($"f {a}/{a}/{a} {b}/{b}/{b} {c}/{c}/{c}");
                }
                vOffset += dm.Positions.Length;
            }
        }

        using (var mw = new StreamWriter(mtlPath, false, new UTF8Encoding(false)))
        {
            foreach (var kv in usedMats)
            {
                mw.WriteLine($"newmtl {kv.Key}");
                mw.WriteLine("Kd 1.0 1.0 1.0");
                if (kv.Value.DiffTexId != 0 && texPathMap.TryGetValue(kv.Value.DiffTexId, out string? p))
                    mw.WriteLine($"map_Kd {p.Replace('\\', '/')}");
                if (kv.Value.EmisTexId != 0 && texPathMap.TryGetValue(kv.Value.EmisTexId, out string? ep))
                    mw.WriteLine($"map_Ke {ep.Replace('\\', '/')}");
                if (kv.Value.Blend)
                    mw.WriteLine("d 0.85");
            }
        }

        string escObj = objPath.Replace("\\", "/");
        string py = $@"
import bpy
try:
    bpy.ops.wm.obj_import(filepath=r'{escObj}', forward_axis='NEGATIVE_Z', up_axis='Y')
except Exception:
    bpy.ops.import_scene.obj(filepath=r'{escObj}')
print('PBShowroomStudio: Imported showroom OBJ ->', r'{escObj}')
";
        var (ok, resp) = await SendCommandAsync("execute_code", new { code = py }, port);
        if (!ok) return (false, resp);
        return (true, $"Showroom '{stem}' ({doc.DrawMeshes.Count} mesh, {texPathMap.Count} PNG) berhasil dikirim ke Blender.\nStaging: {stageDir}");
    }

    /// <summary>
    /// Instructs Blender to export visible scene meshes (excluding PB_Cam_* / PB_Ref_*) as .glb,
    /// then compiles that .glb into a Point Blank I3R2 (.i3s) file.
    /// </summary>
    public static async Task<(bool Ok, ShowroomCompileResult? Result, string Message)> PullAndCompileFromBlenderAsync(
        string outputI3sPath,
        ShowroomCompileOptions options,
        int port = DefaultPort)
    {
        string stageDir = Path.Combine(Path.GetTempPath(), "PBShowroomStudio");
        Directory.CreateDirectory(stageDir);
        string glbPath = Path.Combine(stageDir, "blender_pull_stage.glb");
        if (File.Exists(glbPath)) File.Delete(glbPath);

        string escGlb = glbPath.Replace("\\", "/");
        string py = $@"
import bpy
bpy.ops.object.select_all(action='DESELECT')
count = 0
for obj in bpy.context.view_layer.objects:
    if obj.type == 'MESH' and not obj.name.startswith('PB_Ref_') and not obj.name.startswith('PB_Cam_') and not obj.hide_viewport:
        obj.select_set(True)
        count += 1
if count == 0:
    raise RuntimeError('Tidak ada objek MESH yang terlihat untuk diekspor (selain PB_Ref_*).')
bpy.ops.export_scene.gltf(
    filepath=r'{escGlb}',
    export_format='GLB',
    use_selection=True,
    export_apply=True,
    export_texcoords=True,
    export_normals=True,
    export_materials='EXPORT',
    export_yup=True
)
print('PBShowroomStudio: Exported', count, 'meshes ->', r'{escGlb}')
";
        var (ok, resp) = await SendCommandAsync("execute_code", new { code = py }, port);
        if (!ok) return (false, null, resp);
        if (!File.Exists(glbPath))
            return (false, null, $"Blender merespons tetapi file .glb tidak terbentuk: {resp}");

        try
        {
            var res = await Task.Run(() => I3R2ShowroomCompiler.CompileGlbToI3s(glbPath, options));
            string? dir = Path.GetDirectoryName(outputI3sPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            await File.WriteAllBytesAsync(outputI3sPath, res.I3sBytes);
            return (true, res, $"Berhasil compile dari Blender ke:\n{outputI3sPath}\n({res.MeshParts} mesh, {res.TotalTriangles:N0} tris, {res.EmbeddedTextures} tekstur, {res.I3sBytes.Length / 1048576.0:0.00} MB)");
        }
        catch (Exception ex)
        {
            return (false, null, $"Gagal compile .glb ke .i3s: {ex.Message}");
        }
    }

    private static string Sanitize(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        string s = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        return string.IsNullOrEmpty(s) ? "Showroom" : s;
    }
}
