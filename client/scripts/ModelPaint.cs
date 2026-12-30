using System.Collections.Generic;
using Godot;

// =====================================================================
//  ModelPaint.cs — A PAINT LAYER OVER A SHARED SHIP OR BASE MESH
//
//  Two hulls (or two tiers of a base) can use the same GLB and still look different: a def that
//  authors `paint` gets an RGBA texture blended over the mesh's base color. The PNG uses the mesh's
//  own UV layout and its alpha is the paint's coverage, so bare hull shows through wherever it is
//  transparent. Roughness, metal and normals stay the mesh's own.
//
//      res://assets/ships/paint/<paint>.png               every textured material of the mesh
//      res://assets/bases/paint/<paint>.<material>.png    only that material, for a mesh with several
//                                                         (its glTF name, lowercase, spaces as dashes)
//
//  The painted materials are copies, built once per (mesh material, texture) pair and shared by every
//  model that wears them. The GLB's own materials are never modified: unpainted models use them.
// =====================================================================
public static class ModelPaint
{
    public const string Ships = "res://assets/ships/paint";
    public const string Bases = "res://assets/bases/paint";

    // Strong references: Godot's resource cache is weak, and a reload mid-fight would hitch.
    // A null texture is a path known to be absent.
    private static readonly Dictionary<string, Texture2D?> _textures = [];
    private static readonly Dictionary<(Material Source, Texture2D Paint), Material> _painted = [];
    private static readonly HashSet<string> _missing = []; // paints already warned about

    // Load every paint up front, on the calling thread (see AssetPreloader on why not a threaded load).
    public static void Warm()
    {
        foreach (string dir in new[] { Ships, Bases })
            if (DirAccess.DirExistsAbsolute(dir))
                foreach (string file in ResourceLoader.ListDirectory(dir))
                    if (file.EndsWith(".png"))
                        LoadTexture($"{dir}/{file}");
    }

    // Give `hull` this paint in place of any it wears now; an empty paint restores the bare mesh. Only
    // surfaces that wear a texture are painted: glass, engine glow and bare trim don't follow its UVs.
    public static void Apply(Node3D hull, string dir, string paint)
    {
        bool any = false;
        Recurse(hull);
        if (paint.Length > 0 && !any && _missing.Add($"{dir}/{paint}"))
            Log.Warn($"[ModelPaint] '{dir}/{paint}' matches nothing on {hull.Name} — it stays unpainted");

        void Recurse(Node node)
        {
            if (node is MeshInstance3D { Visible: true, Mesh: not null } mesh)
                for (int i = 0; i < mesh.Mesh.GetSurfaceCount(); i++)
                    // The mesh's own material, not the active one, which may be an earlier paint.
                    if (mesh.Mesh.SurfaceGetMaterial(i) is BaseMaterial3D { AlbedoTexture: not null } source)
                    {
                        Texture2D? texture = paint.Length > 0 ? TextureFor(source, dir, paint) : null;
                        any |= texture != null;
                        mesh.SetSurfaceOverrideMaterial(i, texture != null ? Painted(source, texture) : null);
                    }
            foreach (Node child in node.GetChildren())
                Recurse(child);
        }
    }

    private static Texture2D? TextureFor(Material source, string dir, string paint) =>
        LoadTexture($"{dir}/{paint}.{source.ResourceName.ToLowerInvariant().Replace(' ', '-')}.png")
        ?? LoadTexture($"{dir}/{paint}.png");

    private static Material Painted(BaseMaterial3D source, Texture2D texture)
    {
        if (_painted.TryGetValue((source, texture), out Material? cached))
            return cached;
        var mat = (BaseMaterial3D)source.Duplicate();
        mat.DetailEnabled = true;
        mat.DetailBlendMode = BaseMaterial3D.BlendModeEnum.Mix;
        mat.DetailUVLayer = BaseMaterial3D.DetailUV.UV1;
        mat.DetailAlbedo = texture;
        // The detail layer carries a normal map too, and its default is flat: without this the
        // painted areas would lose the hull's panel lines.
        mat.DetailNormal = source.NormalTexture;
        return _painted[(source, texture)] = mat;
    }

    // The painted copies of a mesh's own material. They share its textures, so whoever changes those (StationTextures)
    // has to change them here too.
    public static IEnumerable<BaseMaterial3D> CopiesOf(Material source)
    {
        foreach (var (key, copy) in _painted)
            if (key.Source == source)
                yield return (BaseMaterial3D)copy;
    }

    private static Texture2D? LoadTexture(string path)
    {
        if (!_textures.TryGetValue(path, out Texture2D? texture))
            _textures[path] = texture = ResourceLoader.Exists(path) ? GD.Load<Texture2D>(path) : null;
        return texture;
    }
}
