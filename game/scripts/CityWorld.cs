using System.Collections.Generic;
using Godot;
using SprawlWerk.Sim;
using SprawlWerk.Sim.Content;

namespace SprawlWerk;

/// <summary>
/// The city in 3D: sky and sun, a grass ground with a faint tile grid, roads,
/// power lines and plants as low-poly models (chosen by <see cref="TileModels"/>),
/// and zones as flat lots tinted from <see cref="Palette"/> (dimmed without power).
/// Every copy of a model is one instance in a <see cref="MultiMeshInstance3D"/>,
/// so the whole city costs a few draw calls.
///
/// The map is rebuilt only when <see cref="CityController.MapVersion"/> moves,
/// never every frame. The pointer is turned into a tile by casting a ray from the
/// camera to the ground; the hovered tile and the drag preview are drawn as
/// translucent tiles (white, or red when the simulation would refuse). With
/// the query tool a click (not a drag, which pans) picks the tile to inspect,
/// and that tile stays marked.
/// Shown unless the 2D debug view is on (F3).
///
/// Changes made during play move (see <see cref="WorldFx"/>): each rebuild
/// compares what each tile drew last time with what it draws now, so new
/// buildings rise, removed ones sink, and tiles the player lays pop in. A moving
/// tile stays in its MultiMesh; only its few instances are rewritten each frame.
/// A different city (new, loaded) is drawn at rest, with nothing moving.
/// </summary>
public partial class CityWorld : Node3D
{
    private const float LotInset = 0.06f;
    private const float LotHeight = 0.015f;
    private const float PreviewHeight = 0.05f;

    private static readonly Color PreviewOk = new(1, 1, 1, 0.38f);
    private static readonly Color PreviewRefused = new(0.91f, 0.33f, 0.27f, 0.45f);

    private CityController _city = null!;
    private CameraRig _rig = null!;
    private Node3D _scenery = null!;
    private MeshInstance3D _ground = null!;
    private MultiMeshInstance3D _lots = null!;
    private MultiMeshInstance3D _preview = null!;
    private readonly Dictionary<string, Model> _models = new();
    private readonly Dictionary<(string Model, int Part), MultiMeshInstance3D> _instances = new();
    private (Simulation? City, long Revision) _builtVersion = (null, -1);
    private Vector2I _groundSize;
    private Rect2I? _previewArea;
    private bool _previewRefused;
    private Vector2? _pressedAt;

    private WorldParticles _fx = null!;
    private WaterLayer _water = null!;
    private double _time;
    private bool _fxRebuild;
    private bool _quiet; // changes made while the 2D view was up are shown at rest
    private TileDraw[] _drawn = [];
    private readonly Dictionary<Vector2I, TileAnimation> _moving = new();
    private readonly List<TileAnimation> _sinking = new();
    private readonly Dictionary<Vector2I, (Vector3 At, float Size)> _smokeSources = new();
    private static readonly List<(string Model, Transform3D Xf)> NoModels = new();

    /// <summary>A model file's meshes, with each one's transform inside the model and the model's bounds.</summary>
    private sealed record Model(List<(Mesh Mesh, Transform3D Local)> Parts, Aabb Bounds);

    /// <summary>What one tile drew at the last rebuild: its kind, its building and every model, in world space.</summary>
    private sealed record TileDraw(TileKind Kind, TypeHandle Building, (string Model, Transform3D Xf)? BuildingModel,
        List<(string Model, Transform3D Xf)> Models, Vector3 Base);

    public override void _Ready()
    {
        _city = GetNode<CityController>("../City");
        _rig = new CameraRig { PointerOverUi = _city.PointerOverUi, LeftDragPans = () => _city.Tool is null };
        AddChild(_rig);
        _scenery = new Node3D { Name = "Scenery" };
        AddChild(_scenery);

        BuildEnvironment();
        _ground = new MeshInstance3D { Name = "Ground", CastShadow = GeometryInstance3D.ShadowCastingSetting.Off };
        AddChild(_ground);
        _water = new WaterLayer { Name = "Water" };
        AddChild(_water);
        _lots = NewMultiMesh(LotMesh(), LotMaterial(), useColors: true, shadows: false);
        _preview = NewMultiMesh(LotMesh(), PreviewMaterial(), useColors: true, shadows: false);
        _fx = new WorldParticles { Name = "Effects" };
        AddChild(_fx);

        foreach (var path in TileModels.All) LoadModel(path);

        _city.CityReplaced += () => _rig.Frame(_city.Sim.Map.Width, _city.Sim.Map.Height, _city.Focus);
        _rig.Frame(_city.Sim.Map.Width, _city.Sim.Map.Height, _city.Focus);
    }

    public override void _Process(double delta)
    {
        bool shown = !_city.DebugView;
        if (Visible != shown)
        {
            Visible = shown;
            _rig.Camera.Current = shown;
        }
        _rig.Enabled = shown && _city.Active;
        if (!shown) { _quiet = true; return; }

        _time += delta;
        if (_builtVersion != _city.MapVersion || _fxRebuild) Rebuild();
        _quiet = false;
        StepAnimations();

        if (_city.Active)
        {
            var mouse = GetViewport().GetMousePosition();
            _city.Hover = _city.PointerOverUi() ? null : TileAt(mouse);
        }
        else
        {
            _city.Hover = null;
        }
        UpdatePreview();
    }

    public override void _UnhandledInput(InputEvent @event)
    {
        if (_city.DebugView || !_city.Active) return;
        if (@event is not InputEventMouseButton { ButtonIndex: MouseButton.Left } mb) return;

        if (mb.Pressed)
        {
            _pressedAt = null;
            if (_city.PointerOverUi()) return;
            _pressedAt = mb.Position;
            _city.BeginDrag();
        }
        else
        {
            // The query tool: a click inspects, a drag only panned the view.
            if (_city.Tool is null && _pressedAt is { } at && at.DistanceTo(mb.Position) < 6f)
                _city.Inspected = TileAt(mb.Position);
            _pressedAt = null;
            _city.FinishDrag(TileAt(mb.Position));
        }
    }

    private Vector2I? TileAt(Vector2 screen)
    {
        if (_rig.GroundAt(screen) is not { } p) return null;
        int x = Mathf.FloorToInt(p.X), y = Mathf.FloorToInt(p.Z);
        return _city.Sim.Map.InBounds(x, y) ? new Vector2I(x, y) : null;
    }

    // --- building the city ---

    private void Rebuild()
    {
        bool mapMoved = _builtVersion != _city.MapVersion;
        bool sameCity = ReferenceEquals(_builtVersion.City, _city.Sim);
        _builtVersion = _city.MapVersion;
        _fxRebuild = false;
        var sim = _city.Sim;
        var map = sim.Map;

        BuildGround(map.Width, map.Height);
        _water.Refresh(map);

        // What every tile draws now, in world space.
        var now = new TileDraw[map.Width * map.Height];
        var lotColors = new Color?[now.Length];
        var placements = new List<ModelPlacement>();
        _smokeSources.Clear();
        for (int y = 0; y < map.Height; y++)
        for (int x = 0; x < map.Width; x++)
        {
            var tile = map[x, y];
            var centre = new Vector3(x + 0.5f, 0, y + 0.5f);
            var models = NoModels;
            (string, Transform3D)? building = null;
            if (TileModels.IsLot(tile.Kind))
            {
                var color = Palette.Lot(tile.Kind);
                bool powered = sim.Power.IsPowered(x, y), abandoned = sim.IsAbandoned(x, y);
                if (!powered) color = Palette.Unpowered(color);
                if (abandoned) color = Palette.Abandoned;
                lotColors[y * map.Width + x] = color;
                centre += new Vector3(0, LotHeight, 0);
                if (TileModels.Building(map, x, y, sim.Content) is { } b)
                {
                    building = (b.Model, Placed(b, centre));
                    if (tile.Kind == TileKind.Industrial && powered && !abandoned)
                        _smokeSources[new Vector2I(x, y)] = (Top(b.Model, building.Value.Item2), 0.8f);
                }
            }
            else
            {
                placements.Clear();
                TileModels.For(map, x, y, placements);
                if (placements.Count > 0) models = new List<(string, Transform3D)>(placements.Count);
                foreach (var p in placements)
                {
                    var xf = Placed(p, centre);
                    models.Add((p.Model, xf));
                    if (p.Model == TileModels.PlantChimney && sim.Power.IsPowered(x, y))
                        _smokeSources[new Vector2I(x, y)] = (Top(p.Model, xf), 1.3f);
                }
            }
            now[y * map.Width + x] = new TileDraw(tile.Kind, tile.Building, building, models, centre);
        }

        if (!sameCity || _drawn.Length != now.Length)
        {
            _moving.Clear();
            _sinking.Clear();
            _fx.ClearSmoke();
        }
        else if (mapMoved && !_quiet && !WorldFx.ReduceMotion)
        {
            StartAnimations(_drawn, now, map.Width);
        }
        _drawn = now;

        // Into the MultiMeshes, noting where each moving tile's instances land.
        var transforms = new Dictionary<string, List<Transform3D>>();
        var lots = new List<(Transform3D, Color)>();
        var slots = new List<(TileAnimation Anim, string Model, int Index, Transform3D Xf)>();
        var lotSlots = new List<(TileAnimation Anim, int Index, Transform3D Xf)>();
        void Add(string model, Transform3D xf, TileAnimation? anim)
        {
            if (!transforms.TryGetValue(model, out var list)) transforms[model] = list = new List<Transform3D>();
            list.Add(xf);
            if (anim is not null) slots.Add((anim, model, list.Count - 1, xf));
        }

        for (int i = 0; i < now.Length; i++)
        {
            var d = now[i];
            _moving.TryGetValue(new Vector2I(i % map.Width, i / map.Width), out var anim);
            if (lotColors[i] is { } color)
            {
                var xf = new Transform3D(Basis.Identity, d.Base);
                lots.Add((xf, color));
                if (anim is { IncludesLot: true }) lotSlots.Add((anim, lots.Count - 1, xf));
            }
            if (d.BuildingModel is { } b) Add(b.Model, b.Xf, anim);
            foreach (var (model, xf) in d.Models) Add(model, xf, anim);
        }
        foreach (var sink in _sinking)
            foreach (var (model, xf) in sink.Ghost!) Add(model, xf, sink);

        // Models no longer on the map keep their (emptied) instance nodes for next time.
        foreach (var (key, mmi) in _instances)
            if (!transforms.ContainsKey(key.Model)) mmi.Multimesh.InstanceCount = 0;

        foreach (var (path, list) in transforms)
        {
            if (LoadModel(path) is not { } model) continue;
            for (int part = 0; part < model.Parts.Count; part++)
            {
                if (!_instances.TryGetValue((path, part), out var mmi))
                {
                    mmi = NewMultiMesh(model.Parts[part].Mesh, null, useColors: false, shadows: true);
                    _instances[(path, part)] = mmi;
                }
                var mm = mmi.Multimesh;
                mm.InstanceCount = list.Count;
                for (int i = 0; i < list.Count; i++) mm.SetInstanceTransform(i, list[i] * model.Parts[part].Local);
            }
        }

        _lots.Multimesh.InstanceCount = lots.Count;
        for (int i = 0; i < lots.Count; i++)
        {
            _lots.Multimesh.SetInstanceTransform(i, lots[i].Item1);
            _lots.Multimesh.SetInstanceColor(i, lots[i].Item2);
        }

        // Hand each moving tile its instances, and put them where the motion has got to.
        foreach (var a in _moving.Values) a.Slots.Clear();
        foreach (var a in _sinking) a.Slots.Clear();
        foreach (var (anim, path, index, xf) in slots)
        {
            if (LoadModel(path) is not { } model) continue;
            for (int part = 0; part < model.Parts.Count; part++)
                anim.Slots.Add((_instances[(path, part)].Multimesh, index, xf * model.Parts[part].Local));
        }
        foreach (var (anim, index, xf) in lotSlots) anim.Slots.Add((_lots.Multimesh, index, xf));
        foreach (var a in _moving.Values) a.Apply(_time);
        foreach (var a in _sinking) a.Apply(_time);

        RefreshSmoke();
        _previewArea = null; // quotes may have changed with the map
    }

    // --- motion ---

    // Compare what each tile drew with what it draws now and set the changes moving.
    // A burst is staggered so it ripples; past the cap, changes simply appear.
    private void StartAnimations(TileDraw[] before, TileDraw[] now, int width)
    {
        var started = new List<TileAnimation>();
        var follows = new List<(TileAnimation Rise, TileAnimation After)>();
        int budget = WorldFx.MaxAnimations - _moving.Count - _sinking.Count;
        for (int i = 0; i < now.Length; i++)
        {
            TileDraw o = before[i], n = now[i];
            bool kindChanged = o.Kind != n.Kind, buildingChanged = o.Building != n.Building;
            if (!kindChanged && !buildingChanged) continue;
            var tile = new Vector2I(i % width, i / width);
            _moving.Remove(tile);
            if (budget <= 0) continue;

            // What went: a building or plant sinks; a cleared road, line or lot just puffs.
            List<(string Model, Transform3D Xf)>? ghost = null;
            if (o.BuildingModel is { } ob && buildingChanged) ghost = [ob];
            else if (kindChanged && o.Kind == TileKind.PowerPlant && o.Models.Count > 0) ghost = o.Models;
            TileAnimation? sink = null;
            if (ghost is not null)
            {
                sink = new TileAnimation { Tile = tile, Motion = Motion.Sink, Pivot = o.Base, Ghost = ghost, PuffSize = 1f };
                started.Add(sink);
                _sinking.Add(sink);
                budget--;
            }
            else if (kindChanged && n.Kind == TileKind.Empty)
            {
                _fx.Puff(o.Base, 0.6f);
            }

            // What came: a building or plant rises; anything else the player laid pops.
            TileAnimation? add = null;
            if (n.BuildingModel is not null && buildingChanged)
                add = new TileAnimation { Tile = tile, Motion = Motion.Rise, Pivot = n.Base, PuffSize = 0.9f };
            else if (kindChanged && n.Kind == TileKind.PowerPlant)
                add = new TileAnimation { Tile = tile, Motion = Motion.Rise, Pivot = n.Base, PuffSize = 1.2f };
            else if (kindChanged && n.Kind != TileKind.Empty)
                add = new TileAnimation { Tile = tile, Motion = Motion.Pop, Pivot = n.Base, IncludesLot = TileModels.IsLot(n.Kind) };
            if (add is null) continue;
            _moving[tile] = add;
            budget--;
            // A rebuilt lot: the new building rises as the old one is nearly gone.
            if (sink is not null) follows.Add((add, sink));
            else started.Add(add);
        }

        float step = Mathf.Min(WorldFx.StaggerStep, WorldFx.MaxStagger / Mathf.Max(1, started.Count));
        for (int k = 0; k < started.Count; k++) started[k].Start = _time + k * step;
        foreach (var (rise, after) in follows) rise.Start = after.Start + WorldFx.SinkSeconds * 0.7;
    }

    // Each frame: advance whatever is moving. Finished rises rest and may start smoking;
    // finished sinks drop their ghost at the next rebuild.
    private void StepAnimations()
    {
        if (_moving.Count == 0 && _sinking.Count == 0) return;
        List<Vector2I>? finished = null;
        foreach (var (tile, a) in _moving)
        {
            Begin(a);
            if (!a.Done(_time)) { a.Apply(_time); continue; }
            a.Settle();
            (finished ??= new List<Vector2I>()).Add(tile);
        }
        if (finished is not null)
        {
            foreach (var tile in finished) _moving.Remove(tile);
            RefreshSmoke();
        }

        for (int i = _sinking.Count - 1; i >= 0; i--)
        {
            var a = _sinking[i];
            Begin(a);
            a.Apply(_time);
            if (!a.Done(_time)) continue;
            _sinking.RemoveAt(i);
            _fxRebuild = true;
        }

        void Begin(TileAnimation a)
        {
            if (a.Puffed || !a.Started(_time)) return;
            a.Puffed = true;
            if (a.PuffSize > 0) _fx.Puff(a.Pivot + new Vector3(0, 0.04f, 0), a.PuffSize);
        }
    }

    // Smoke from working industry and powered plants, but not from a building still rising.
    private void RefreshSmoke()
    {
        var sources = new Dictionary<Vector2I, (Vector3 At, float Size)>();
        if (WorldFx.Smoke)
            foreach (var (tile, source) in _smokeSources)
                if (!_moving.TryGetValue(tile, out var a) || a.Motion != Motion.Rise)
                    sources[tile] = source;
        _fx.SetSmoke(sources);
    }

    // The middle of a placed model's top, in world space.
    private Vector3 Top(string path, Transform3D xf)
    {
        if (LoadModel(path) is not { } model) return xf.Origin;
        var box = xf * model.Bounds;
        var c = box.GetCenter();
        return new Vector3(c.X, box.End.Y, c.Z);
    }

    // Model space to world space for one placement on a tile.
    private Transform3D Placed(ModelPlacement p, Vector3 centre)
    {
        float scale = p.Scale;
        var shift = Vector3.Zero;
        if (p.Fit > 0 && LoadModel(p.Model) is { } model)
        {
            var b = model.Bounds;
            float span = Mathf.Max(b.Size.X, b.Size.Z);
            if (span > p.Fit) scale = p.Fit / span;
            var c = b.GetCenter();
            shift = new Vector3(-c.X, -b.Position.Y, -c.Z);
        }
        var basis = new Basis(Vector3.Up, Mathf.DegToRad(p.Rotation)) * Basis.FromScale(new Vector3(scale * p.Stretch, scale, scale));
        return new Transform3D(basis, centre + p.Offset) * new Transform3D(Basis.Identity, shift);
    }

    private Model? LoadModel(string path)
    {
        if (_models.TryGetValue(path, out var cached)) return cached;
        if (GD.Load<PackedScene>(path) is not { } scene)
        {
            GD.PushWarning($"Missing model {path}");
            return null;
        }

        var root = scene.Instantiate<Node3D>();
        var parts = new List<(Mesh, Transform3D)>();
        var bounds = new Aabb();
        bool first = true;
        Collect(root, Transform3D.Identity, isRoot: true);
        root.Free();

        void Collect(Node node, Transform3D parent, bool isRoot)
        {
            var xf = parent;
            if (node is Node3D n3 && !isRoot) xf = parent * n3.Transform;
            if (node is MeshInstance3D { Mesh: { } mesh })
            {
                parts.Add((mesh, xf));
                var box = xf * mesh.GetAabb();
                bounds = first ? box : bounds.Merge(box);
                first = false;
            }
            foreach (var child in node.GetChildren()) Collect(child, xf, isRoot: false);
        }

        var model = new Model(parts, bounds);
        _models[path] = model;
        return model;
    }

    private MultiMeshInstance3D NewMultiMesh(Mesh mesh, Material? material, bool useColors, bool shadows)
    {
        var mmi = new MultiMeshInstance3D
        {
            Multimesh = new MultiMesh
            {
                TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
                UseColors = useColors,
                Mesh = mesh,
            },
            MaterialOverride = material,
            CastShadow = shadows ? GeometryInstance3D.ShadowCastingSetting.On : GeometryInstance3D.ShadowCastingSetting.Off,
        };
        _scenery.AddChild(mmi);
        return mmi;
    }

    // --- hover and drag preview ---

    private void UpdatePreview()
    {
        var command = _city.PreviewCommand();
        var area = CityController.AreaOf(command);
        if (_city.Tool is null && _city.Inspected is { } inspected) area = new Rect2I(inspected, Vector2I.One);
        bool refused = command is not null && !_city.Sim.Quote(command).Accepted;
        if (area == _previewArea && refused == _previewRefused) return;
        _previewArea = area;
        _previewRefused = refused;

        var mm = _preview.Multimesh;
        if (area is not { } r) { mm.InstanceCount = 0; return; }

        var map = _city.Sim.Map;
        var cells = new List<Vector2I>();
        for (int y = r.Position.Y; y < r.End.Y; y++)
        for (int x = r.Position.X; x < r.End.X; x++)
            if (map.InBounds(x, y)) cells.Add(new Vector2I(x, y));

        mm.InstanceCount = cells.Count;
        var color = refused ? PreviewRefused : PreviewOk;
        for (int i = 0; i < cells.Count; i++)
        {
            var c = cells[i];
            mm.SetInstanceTransform(i, new Transform3D(Basis.Identity, new Vector3(c.X + 0.5f, PreviewHeight, c.Y + 0.5f)));
            mm.SetInstanceColor(i, color);
        }
    }

    // --- materials and scenery ---

    private static PlaneMesh LotMesh() => new() { Size = new Vector2(1f - LotInset * 2, 1f - LotInset * 2) };

    private static StandardMaterial3D LotMaterial() => new()
    {
        VertexColorUseAsAlbedo = true,
        VertexColorIsSrgb = true,
        Roughness = 0.95f,
    };

    private static StandardMaterial3D PreviewMaterial() => new()
    {
        VertexColorUseAsAlbedo = true,
        VertexColorIsSrgb = true,
        Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
        ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
        NoDepthTest = true,
        RenderPriority = 1,
    };

    private const string GroundShader = """
        shader_type spatial;
        render_mode diffuse_lambert, specular_disabled;
        uniform vec3 grass : source_color;
        uniform vec3 outside : source_color;
        uniform vec3 line_color : source_color;
        uniform vec2 map_size;
        varying vec3 world_pos;
        void vertex() { world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz; }
        void fragment() {
            vec2 p = world_pos.xz;
            vec2 d = abs(fract(p - 0.5) - 0.5) / fwidth(p);
            float line = 1.0 - min(min(d.x, d.y), 1.0);
            float inside = step(0.0, p.x) * step(0.0, p.y) * step(p.x, map_size.x) * step(p.y, map_size.y);
            vec3 base = mix(outside, grass, inside);
            ALBEDO = mix(base, line_color, line * 0.35 * inside);
            ROUGHNESS = 1.0;
        }
        """;

    private void BuildGround(int width, int height)
    {
        if (_groundSize == new Vector2I(width, height)) return;
        _groundSize = new Vector2I(width, height);
        const float margin = 40f;
        _ground.Mesh = new PlaneMesh { Size = new Vector2(width + margin * 2, height + margin * 2) };
        _ground.Position = new Vector3(width / 2f, 0, height / 2f);
        var material = new ShaderMaterial { Shader = new Shader { Code = GroundShader } };
        material.SetShaderParameter("grass", Palette.Grass);
        material.SetShaderParameter("outside", Palette.GrassOutside);
        material.SetShaderParameter("line_color", Palette.GridLine);
        material.SetShaderParameter("map_size", new Vector2(width, height));
        _ground.MaterialOverride = material;
    }

    private void BuildEnvironment()
    {
        var sky = new Sky
        {
            SkyMaterial = new ProceduralSkyMaterial
            {
                SkyTopColor = Palette.SkyTop,
                SkyHorizonColor = Palette.SkyHorizon,
                GroundHorizonColor = Palette.SkyHorizon,
            },
        };
        var env = new Godot.Environment
        {
            BackgroundMode = Godot.Environment.BGMode.Sky,
            Sky = sky,
            AmbientLightSource = Godot.Environment.AmbientSource.Sky,
            AmbientLightEnergy = 0.45f,
            TonemapMode = Godot.Environment.ToneMapper.Aces,
            TonemapExposure = 1.0f,
            AdjustmentEnabled = true,
            AdjustmentSaturation = 1.05f,
            AdjustmentContrast = 1.08f,
            SsaoEnabled = true,
            SsaoRadius = 0.6f,
            SsaoIntensity = 1.6f,
            FogEnabled = true,
            FogLightColor = Palette.SkyHorizon,
            FogDensity = 0.0015f,
        };
        AddChild(new WorldEnvironment { Environment = env });

        var sun = new DirectionalLight3D
        {
            RotationDegrees = new Vector3(-50, -35, 0),
            LightEnergy = 1.25f,
            LightColor = Palette.Sunlight,
            ShadowEnabled = true,
            DirectionalShadowMaxDistance = 80f,
            ShadowBlur = 1.5f,
        };
        AddChild(sun);
    }
}
