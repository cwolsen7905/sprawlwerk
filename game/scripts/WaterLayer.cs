using System.Collections.Generic;
using Godot;
using SprawlWerk.Sim;

namespace SprawlWerk;

/// <summary>
/// Water and beaches in the 3D view. Water tiles become one flat mesh a little
/// above the ground, lighter in the shallows next to land (a value stored per
/// tile corner, so the shore blends smoothly) and gently rippling in a cheap
/// shader. Water on the map's edge runs on past it to the horizon, so the sea
/// does not stop at a grass border. Open land next to water (diagonals too) is
/// drawn as sand: a beach is only a look, worked out from the map, never stored.
///
/// <see cref="Refresh"/> is called on every rebuild of the world but only
/// remakes the meshes when water or beaches actually changed.
/// </summary>
public partial class WaterLayer : Node3D
{
    private const float WaterLevel = 0.012f;
    private const float SandLevel = 0.006f;
    private const float Margin = 40f;

    // The ripple is worked out per corner of the mesh (one per tile) and blended
    // across each tile: a slow swell of light and shade at almost no cost.
    private const string WaterShader = """
        shader_type spatial;
        render_mode diffuse_lambert, specular_schlick_ggx;
        uniform vec3 deep : source_color;
        uniform vec3 shallow : source_color;
        varying float ripple;
        void vertex() {
            vec3 p = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
            ripple = sin(p.x * 0.9 + TIME * 0.6) * sin(p.z * 0.7 - TIME * 0.45);
        }
        void fragment() {
            vec3 base = mix(deep, shallow, clamp(COLOR.r * 0.7, 0.0, 1.0));
            ALBEDO = base * (0.72 + ripple * 0.04);
            ROUGHNESS = 0.45;
            SPECULAR = 0.2;
        }
        """;

    private MeshInstance3D _water = null!;
    private MeshInstance3D _sand = null!;
    private byte[] _shown = [];
    private int _shownWidth;

    public override void _Ready()
    {
        var water = new ShaderMaterial { Shader = new Shader { Code = WaterShader } };
        water.SetShaderParameter("deep", Palette.Water);
        water.SetShaderParameter("shallow", Palette.Water.Lerp(Palette.Sand, 0.3f));
        _water = new MeshInstance3D
        {
            Name = "Sea",
            MaterialOverride = water,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
        };
        _sand = new MeshInstance3D
        {
            Name = "Beaches",
            MaterialOverride = new StandardMaterial3D { AlbedoColor = Palette.Sand.Darkened(0.12f), Roughness = 1f }, // the sun brightens it back
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
        };
        AddChild(_water);
        AddChild(_sand);
    }

    /// <summary>True for open land a view draws as beach: empty, with water beside it or on a diagonal.</summary>
    public static bool IsBeach(CityMap map, int x, int y)
    {
        if (map[x, y].Kind != TileKind.Empty) return false;
        for (int dy = -1; dy <= 1; dy++)
        for (int dx = -1; dx <= 1; dx++)
            if (map.InBounds(x + dx, y + dy) && map[x + dx, y + dy].IsWater) return true;
        return false;
    }

    /// <summary>Remake the meshes if any tile's water or beach changed since the last call.</summary>
    public void Refresh(CityMap map)
    {
        var now = new byte[map.Width * map.Height];
        for (int y = 0; y < map.Height; y++)
        for (int x = 0; x < map.Width; x++)
            now[y * map.Width + x] = map[x, y].IsWater ? (byte)1 : IsBeach(map, x, y) ? (byte)2 : (byte)0;
        if (_shownWidth == map.Width && System.MemoryExtensions.SequenceEqual<byte>(now, _shown)) return;
        _shown = now;
        _shownWidth = map.Width;
        _water.Mesh = WaterMesh(map, now);
        _sand.Mesh = SandMesh(map, now);
    }

    // One quad per water tile over a shared grid of corners, so the shallows
    // (how much land touches each corner) blend; edge tiles reach out past the map.
    private static ArrayMesh? WaterMesh(CityMap map, byte[] kinds)
    {
        int w = map.Width, h = map.Height;
        bool Water(int x, int y) => x < 0 || y < 0 || x >= w || y >= h || kinds[y * w + x] == 1;

        var verts = new List<Vector3>();
        var colors = new List<Color>();
        var index = new List<int>();
        var corner = new int[(w + 1) * (h + 1)];
        System.Array.Fill(corner, -1);

        int Corner(int cx, int cy)
        {
            int i = cy * (w + 1) + cx;
            if (corner[i] >= 0) return corner[i];
            int land = (Water(cx - 1, cy - 1) ? 0 : 1) + (Water(cx, cy - 1) ? 0 : 1)
                     + (Water(cx - 1, cy) ? 0 : 1) + (Water(cx, cy) ? 0 : 1);
            corner[i] = Vertex(cx, cy, land > 0 ? 1f : 0f);
            return corner[i];
        }

        int Vertex(float x, float z, float shallow)
        {
            verts.Add(new Vector3(x, WaterLevel, z));
            colors.Add(new Color(shallow, 0, 0));
            return verts.Count - 1;
        }

        // Corners run a, b, c, d anticlockwise seen from above; Godot's front faces wind clockwise.
        void Quad(int a, int b, int c, int d) => index.AddRange([a, c, b, a, d, c]);

        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            if (kinds[y * w + x] != 1) continue;
            Quad(Corner(x, y), Corner(x, y + 1), Corner(x + 1, y + 1), Corner(x + 1, y));

            // Out past the edges: a strip beyond each border tile, a block beyond each corner.
            float x0 = x == 0 ? -Margin : x, x1 = x == w - 1 ? w + Margin : x + 1;
            float y0 = y == 0 ? -Margin : y, y1 = y == h - 1 ? h + Margin : y + 1;
            if (y == 0) Quad(Vertex(x, y0, 0), Vertex(x, y, 0), Vertex(x + 1, y, 0), Vertex(x + 1, y0, 0));
            if (y == h - 1) Quad(Vertex(x, y + 1, 0), Vertex(x, y1, 0), Vertex(x + 1, y1, 0), Vertex(x + 1, y + 1, 0));
            if (x == 0) Quad(Vertex(x0, y, 0), Vertex(x0, y + 1, 0), Vertex(x, y + 1, 0), Vertex(x, y, 0));
            if (x == w - 1) Quad(Vertex(x + 1, y, 0), Vertex(x + 1, y + 1, 0), Vertex(x1, y + 1, 0), Vertex(x1, y, 0));
            if (x0 < x && y0 < y) Quad(Vertex(x0, y0, 0), Vertex(x0, y, 0), Vertex(x, y, 0), Vertex(x, y0, 0));
            if (x1 > x + 1 && y0 < y) Quad(Vertex(x + 1, y0, 0), Vertex(x + 1, y, 0), Vertex(x1, y, 0), Vertex(x1, y0, 0));
            if (x0 < x && y1 > y + 1) Quad(Vertex(x0, y + 1, 0), Vertex(x0, y1, 0), Vertex(x, y1, 0), Vertex(x, y + 1, 0));
            if (x1 > x + 1 && y1 > y + 1) Quad(Vertex(x + 1, y + 1, 0), Vertex(x + 1, y1, 0), Vertex(x1, y1, 0), Vertex(x1, y + 1, 0));
        }
        return Build(verts, colors, index);
    }

    private static ArrayMesh? SandMesh(CityMap map, byte[] kinds)
    {
        var verts = new List<Vector3>();
        var index = new List<int>();
        for (int y = 0; y < map.Height; y++)
        for (int x = 0; x < map.Width; x++)
        {
            if (kinds[y * map.Width + x] != 2) continue;
            int i = verts.Count;
            verts.Add(new Vector3(x, SandLevel, y));
            verts.Add(new Vector3(x, SandLevel, y + 1));
            verts.Add(new Vector3(x + 1, SandLevel, y + 1));
            verts.Add(new Vector3(x + 1, SandLevel, y));
            index.AddRange([i, i + 2, i + 1, i, i + 3, i + 2]); // clockwise from above, as Godot's front faces
        }
        return Build(verts, null, index);
    }

    private static ArrayMesh? Build(List<Vector3> verts, List<Color>? colors, List<int> index)
    {
        if (index.Count == 0) return null;
        var normals = new Vector3[verts.Count];
        System.Array.Fill(normals, Vector3.Up);
        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = verts.ToArray();
        arrays[(int)Mesh.ArrayType.Normal] = normals;
        if (colors is not null) arrays[(int)Mesh.ArrayType.Color] = colors.ToArray();
        arrays[(int)Mesh.ArrayType.Index] = index.ToArray();
        var mesh = new ArrayMesh();
        mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
        return mesh;
    }
}
