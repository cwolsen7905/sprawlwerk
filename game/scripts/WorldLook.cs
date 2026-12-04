using System.Collections.Generic;
using Godot;
using SprawlWerk.Sim;

namespace SprawlWerk;

/// <summary>
/// How the 3D world is coloured: the ground, zone lots, the Kenney models'
/// material (roads recoloured to the road token, abandoned buildings
/// desaturated) and the code-made trees. Colours come from <see cref="Palette"/>;
/// <see cref="CityWorld"/> decides what goes where.
///
/// Per-instance data on the MultiMeshes (all view-side):
/// lots carry their zone tint as the instance colour and
/// (state, zone, powered, seed) as custom data, state being
/// <see cref="LotEmpty"/>, <see cref="LotBuilt"/> or <see cref="LotAbandoned"/>;
/// models carry (abandoned, 0, 0, 0).
/// </summary>
public static class WorldLook
{
    public const float LotEmpty = 0f;
    public const float LotBuilt = 1f;
    public const float LotAbandoned = 2f;

    /// <summary>Lot custom data's zone channel: R, C, I. Each zone has its own pattern as well as its hue.</summary>
    public static float ZoneIndex(TileKind kind) => kind switch
    {
        TileKind.Residential => 0f,
        TileKind.Commercial => 1f,
        _ => 2f,
    };

    // --- ground ---

    private const string GroundShader = """
        shader_type spatial;
        render_mode diffuse_lambert, specular_disabled;
        uniform vec3 grass : source_color;
        uniform vec3 outside : source_color;
        uniform vec3 line_color : source_color;
        uniform vec2 map_size;
        uniform float grid = 0.0;
        varying vec3 world_pos;
        float hash(vec2 p) { return fract(sin(dot(p, vec2(127.1, 311.7))) * 43758.5453); }
        float noise(vec2 p) {
            vec2 i = floor(p), f = fract(p);
            f = f * f * (3.0 - 2.0 * f);
            return mix(mix(hash(i), hash(i + vec2(1, 0)), f.x), mix(hash(i + vec2(0, 1)), hash(i + vec2(1, 1)), f.x), f.y);
        }
        void vertex() { world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz; }
        void fragment() {
            vec2 p = world_pos.xz;
            float inside = step(0.0, p.x) * step(0.0, p.y) * step(p.x, map_size.x) * step(p.y, map_size.y);
            vec3 base = mix(outside, grass, inside);
            // A gentle mottle a few tiles across, so open land is not a flat sheet.
            base *= 0.96 + 0.08 * noise(p * 0.35);
            vec2 d = abs(fract(p - 0.5) - 0.5) / fwidth(p);
            float line = 1.0 - min(min(d.x, d.y), 1.0);
            ALBEDO = mix(base, line_color, line * 0.28 * grid * inside);
            ROUGHNESS = 1.0;
        }
        """;

    public static ShaderMaterial Ground(int width, int height)
    {
        var m = new ShaderMaterial { Shader = new Shader { Code = GroundShader } };
        m.SetShaderParameter("grass", Palette.Grass);
        m.SetShaderParameter("outside", Palette.GrassOutside);
        m.SetShaderParameter("line_color", Palette.GridLine);
        m.SetShaderParameter("map_size", new Vector2(width, height));
        return m;
    }

    // --- zone lots ---

    // UV runs 0..1 across the tile. Empty lots: grass washed with the zone
    // colour, a soft border, and a pattern (R plain, C dots, I diagonal
    // hatching). Built lots: a pale yard with a faint zone edge. Abandoned:
    // a dull yard with weeds. Without power the colour drains and darkens
    // (a change in value, not just hue).
    private const string LotShader = """
        shader_type spatial;
        render_mode diffuse_lambert, specular_disabled;
        uniform vec3 grass : source_color;
        uniform vec3 yard_r : source_color;
        uniform vec3 yard_c : source_color;
        uniform vec3 yard_i : source_color;
        uniform vec3 abandoned : source_color;
        uniform vec3 weeds : source_color;
        varying vec4 data;
        varying vec3 tint;
        float hash(vec2 p) { return fract(sin(dot(p, vec2(127.1, 311.7))) * 43758.5453); }
        void vertex() {
            data = INSTANCE_CUSTOM;
            vec3 c = COLOR.rgb; // instance colours arrive as sRGB
            tint = mix(c / 12.92, pow((c + 0.055) / 1.055, vec3(2.4)), step(vec3(0.04045), c));
        }
        void fragment() {
            vec2 uv = UV;
            float state = data.r, zone = data.g, powered = data.b, seed = data.a;
            float edge = min(min(uv.x, 1.0 - uv.x), min(uv.y, 1.0 - uv.y));
            float aa = fwidth(edge) * 1.5;
            vec3 col;
            if (state < 0.5) {
                float pat = 0.0;
                if (zone > 1.5) {
                    // I: diagonal hatching
                    float s = fract((uv.x + uv.y) * 3.0);
                    float w = fwidth(s) * 1.5;
                    pat = smoothstep(0.6 - w, 0.6, s) * (1.0 - smoothstep(1.0 - w, 1.0, s));
                } else if (zone > 0.5) {
                    // C: dots
                    float r = length(fract(uv * 2.0) - 0.5);
                    pat = 1.0 - smoothstep(0.17, 0.17 + fwidth(r) * 1.5, r);
                }
                col = mix(grass, tint, 0.20 + 0.30 * pat);
                float band = smoothstep(0.03 - aa, 0.03, edge) * (1.0 - smoothstep(0.065, 0.065 + aa, edge));
                col = mix(col, tint, band * 0.4);
                if (powered < 0.5) col = mix(col, vec3(dot(col, vec3(0.3, 0.55, 0.15))), 0.5) * 0.82;
            } else {
                vec3 yard = zone > 1.5 ? yard_i : zone > 0.5 ? yard_c : yard_r;
                if (state > 1.5) {
                    yard = mix(yard, abandoned, 0.6) * 0.92;
                    vec2 cell = floor(uv * 7.0);
                    float h = hash(cell + seed * 37.0);
                    float tuft = step(0.72, h) * (1.0 - smoothstep(0.18, 0.32, length(fract(uv * 7.0) - 0.5)));
                    yard = mix(yard, weeds, tuft);
                } else if (powered < 0.5) {
                    yard *= 0.86;
                }
                float rim = 1.0 - smoothstep(0.03, 0.03 + aa, edge);
                col = mix(yard, tint, rim * 0.45);
            }
            ALBEDO = col;
            ROUGHNESS = 1.0;
        }
        """;

    public static ShaderMaterial Lot()
    {
        var m = new ShaderMaterial { Shader = new Shader { Code = LotShader } };
        m.SetShaderParameter("grass", Palette.Grass);
        m.SetShaderParameter("yard_r", Palette.Yard(TileKind.Residential));
        m.SetShaderParameter("yard_c", Palette.Yard(TileKind.Commercial));
        m.SetShaderParameter("yard_i", Palette.Yard(TileKind.Industrial));
        m.SetShaderParameter("abandoned", Palette.AbandonedWalls);
        m.SetShaderParameter("weeds", Palette.Weeds);
        return m;
    }

    // --- models ---

    // The Kenney kits colour everything from one small palette texture. This
    // draws it as their own material does, softer, and: for roads, maps the
    // blue-grey asphalt to the road token and the light kerbs to pavement;
    // for an abandoned building (custom.r), drains walls and roofs to the
    // abandoned tones and darkens the glass.
    private const string ModelShader = """
        shader_type spatial;
        render_mode diffuse_lambert, specular_schlick_ggx;
        uniform sampler2D albedo_tex : source_color, filter_linear_mipmap;
        uniform bool road = false;
        uniform vec3 road_color : source_color;
        uniform vec3 pavement : source_color;
        uniform vec3 walls : source_color;
        uniform vec3 roof : source_color;
        varying float abandoned;
        varying float up;
        void vertex() {
            abandoned = INSTANCE_CUSTOM.r;
            up = normalize((MODEL_MATRIX * vec4(NORMAL, 0.0)).xyz).y;
        }
        void fragment() {
            vec3 c = texture(albedo_tex, UV).rgb;
            float l = dot(c, vec3(0.2126, 0.7152, 0.0722));
            if (road) {
                c = mix(road_color, pavement, smoothstep(0.2, 0.42, l));
            } else if (abandoned > 0.5) {
                bool glass = c.b > c.r * 1.25 && c.b > 0.15;
                vec3 tone = up > 0.6 ? roof : walls;
                c = glass ? tone * 0.45 : tone * clamp(0.7 + l * 0.8, 0.7, 1.15);
            }
            ALBEDO = c;
            ROUGHNESS = 0.85;
            SPECULAR = 0.3;
        }
        """;

    private static Shader? _modelShader;
    private static readonly Dictionary<(Texture2D, bool), ShaderMaterial> ModelMaterials = new();

    /// <summary>
    /// The material for one part of a Kenney model, or null to keep the model's
    /// own (a part that is not drawn from a palette texture).
    /// </summary>
    public static ShaderMaterial? Model(Mesh mesh, bool road)
    {
        if (mesh.GetSurfaceCount() == 0 || mesh.SurfaceGetMaterial(0) is not BaseMaterial3D { AlbedoTexture: { } texture }) return null;
        for (int s = 1; s < mesh.GetSurfaceCount(); s++)
            if (mesh.SurfaceGetMaterial(s) is not BaseMaterial3D { AlbedoTexture: { } t } || t != texture) return null;
        if (ModelMaterials.TryGetValue((texture, road), out var cached)) return cached;
        _modelShader ??= new Shader { Code = ModelShader };
        var m = new ShaderMaterial { Shader = _modelShader };
        m.SetShaderParameter("albedo_tex", texture);
        m.SetShaderParameter("road", road);
        m.SetShaderParameter("road_color", Palette.Road);
        m.SetShaderParameter("pavement", Palette.Pavement);
        m.SetShaderParameter("walls", Palette.AbandonedWalls);
        m.SetShaderParameter("roof", Palette.AbandonedRoof);
        ModelMaterials[(texture, road)] = m;
        return m;
    }

    // --- trees ---

    /// <summary>Tree parts, each drawn as one MultiMesh: a trunk and two crown shapes (round, pointed).</summary>
    public enum TreePart { Trunk, Round, Pointed }

    /// <summary>A tree's mesh for one part, about 0.4 tiles tall at scale 1, standing on y = 0.</summary>
    public static Mesh TreeMesh(TreePart part) => part switch
    {
        TreePart.Trunk => Shifted(new CylinderMesh { TopRadius = 0.022f, BottomRadius = 0.03f, Height = 0.14f, RadialSegments = 6, Rings = 1 }, 0.07f),
        TreePart.Round => Shifted(new SphereMesh { Radius = 0.15f, Height = 0.27f, RadialSegments = 8, Rings = 4 }, 0.25f),
        _ => Shifted(new CylinderMesh { TopRadius = 0f, BottomRadius = 0.12f, Height = 0.32f, RadialSegments = 7, Rings = 1 }, 0.27f),
    };

    // A primitive's geometry moved up by dy, baked into an ArrayMesh so instances stand on their base.
    private static Mesh Shifted(PrimitiveMesh mesh, float dy)
    {
        var arrays = mesh.GetMeshArrays();
        var verts = arrays[(int)Mesh.ArrayType.Vertex].AsVector3Array();
        for (int i = 0; i < verts.Length; i++) verts[i] += new Vector3(0, dy, 0);
        arrays[(int)Mesh.ArrayType.Vertex] = verts;
        var am = new ArrayMesh();
        am.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
        return am;
    }

    public static StandardMaterial3D TreeMaterial() => new()
    {
        VertexColorUseAsAlbedo = true,
        VertexColorIsSrgb = true,
        Roughness = 1f,
        MetallicSpecular = 0.2f,
    };
}
