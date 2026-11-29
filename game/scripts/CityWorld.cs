using System.Collections.Generic;
using Godot;
using SprawlWerk.Sim;
using SprawlWerk.Sim.Content;

namespace SprawlWerk;

/// <summary>
/// The city in 3D: a warm sun and soft sky light, a grass ground, roads, power
/// lines and plants as low-poly models (chosen by <see cref="TileModels"/>),
/// trees made in code, and zones as lots: grass washed with the zone colour and
/// patterned while empty, a pale yard once built, weedy when abandoned
/// (see <see cref="WorldLook"/>; colours from <see cref="Palette"/>).
/// A faint tile grid shows while a build tool is active, or always with G.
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
    private const float PreviewInset = 0.06f;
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
    private readonly MultiMeshInstance3D[] _trees = new MultiMeshInstance3D[3];
    private DirectionalLight3D _sun = null!;
    private ShaderMaterial? _groundMaterial;
    private bool _gridAlways;
    private bool? _gridShown;
    private bool _pickTest = System.Array.IndexOf(OS.GetCmdlineUserArgs(), "--pick-test") >= 0;
    private int _frames;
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
    private static readonly List<TreePlacement> NoTrees = new();

    /// <summary>A model file's meshes, with each one's transform inside the model and the model's bounds.</summary>
    private sealed record Model(List<(Mesh Mesh, Transform3D Local)> Parts, Aabb Bounds);

    /// <summary>What one tile drew at the last rebuild: its kind, its building and every model, in world space, and its trees.</summary>
    private sealed record TileDraw(TileKind Kind, TypeHandle Building, (string Model, Transform3D Xf)? BuildingModel,
        List<(string Model, Transform3D Xf)> Models, Vector3 Base, bool Abandoned, List<TreePlacement> Trees);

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
        _lots = NewMultiMesh(new PlaneMesh { Size = Vector2.One }, WorldLook.Lot(), useColors: true, shadows: false, custom: true);
        _preview = NewMultiMesh(new PlaneMesh { Size = new Vector2(1f - PreviewInset * 2, 1f - PreviewInset * 2) }, PreviewMaterial(), useColors: true, shadows: false);
        var treeMaterial = WorldLook.TreeMaterial();
        foreach (var part in new[] { WorldLook.TreePart.Trunk, WorldLook.TreePart.Round, WorldLook.TreePart.Pointed })
            _trees[(int)part] = NewMultiMesh(WorldLook.TreeMesh(part), treeMaterial, useColors: true, shadows: true);
        _fx = new WorldParticles { Name = "Effects" };
        AddChild(_fx);

        foreach (var path in TileModels.All) LoadModel(path);

        _city.CityReplaced += FrameCity;
        FrameCity();
    }

    // Start the camera over the zones and plants (the middle of an empty map).
    private void FrameCity()
    {
        var map = _city.Sim.Map;
        if (_city.Focus is { } centre)
        {
            _rig.Frame(map.Width, map.Height, centre);
            return;
        }
        int x0 = map.Width, y0 = map.Height, x1 = -1, y1 = -1;
        for (int y = 0; y < map.Height; y++)
        for (int x = 0; x < map.Width; x++)
        {
            if (map[x, y].Kind is not (TileKind.Residential or TileKind.Commercial or TileKind.Industrial or TileKind.PowerPlant)) continue;
            x0 = Mathf.Min(x0, x); y0 = Mathf.Min(y0, y);
            x1 = Mathf.Max(x1, x); y1 = Mathf.Max(y1, y);
        }
        var focus = x1 < 0 ? new Vector2(map.Width / 2f, map.Height / 2f) : new Vector2((x0 + x1 + 1) / 2f, (y0 + y1 + 1) / 2f);
        _rig.Frame(map.Width, map.Height, focus);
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
        bool grid = _gridAlways || _city.Tool is not null;
        if (_gridShown != grid && _groundMaterial is not null)
        {
            _gridShown = grid;
            _groundMaterial.SetShaderParameter("grid", grid ? 1f : 0f);
        }
        _sun.DirectionalShadowMaxDistance = _rig.ViewDepth;
        if (_pickTest && ++_frames == 3) { _pickTest = false; PickTest(); }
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
        if (@event is InputEventKey { Pressed: true, Echo: false, Keycode: Key.G })
        {
            _gridAlways = !_gridAlways;
            return;
        }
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

    // Developer check (-- --pick-test): at each heading and several zooms, put
    // points inside every tile on screen (centre and near each corner) and ask
    // TileAt, the same call a click makes, which tile is there. Prints a summary
    // and puts the view back.
    private void PickTest()
    {
        var map = _city.Sim.Map;
        var size = GetViewport().GetVisibleRect().Size;
        int turnsBefore = _rig.Turns;
        float zoomBefore = _rig.Zoom;
        var spots = new[] { new Vector2(0.5f, 0.5f), new Vector2(0.06f, 0.06f), new Vector2(0.94f, 0.06f), new Vector2(0.06f, 0.94f), new Vector2(0.94f, 0.94f) };
        int total = 0, wrong = 0;
        foreach (float zoom in new[] { _rig.ZoomFloor, 1.1f, CameraRig.DefaultZoom, 2f, CameraRig.MaxZoom })
        for (int turns = 0; turns < 4; turns++)
        {
            _rig.SetView(zoom, turns);
            int checkedHere = 0, wrongHere = 0;
            for (int y = 0; y < map.Height; y++)
            for (int x = 0; x < map.Width; x++)
            foreach (var s in spots)
            {
                var screen = _rig.Camera.UnprojectPosition(new Vector3(x + s.X, 0, y + s.Y));
                if (screen.X < 0 || screen.Y < 0 || screen.X >= size.X || screen.Y >= size.Y) continue;
                checkedHere++;
                if (TileAt(screen) != new Vector2I(x, y))
                {
                    if (wrongHere < 3) GD.Print($"pick-test: zoom {zoom} turns {turns}: ({x + s.X}, {y + s.Y}) at {screen} picked {TileAt(screen)}");
                    wrongHere++;
                }
            }
            GD.Print($"pick-test: zoom {zoom:0.00} turns {turns}: {checkedHere - wrongHere}/{checkedHere} points picked their tile");
            total += checkedHere;
            wrong += wrongHere;
        }
        GD.Print($"pick-test: {(wrong == 0 ? "PASS" : "FAIL")} ({total - wrong}/{total})");
        _rig.SetView(zoomBefore, turnsBefore);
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
        var lotLooks = new (Color Tint, Color Data)?[now.Length];
        var placements = new List<ModelPlacement>();
        _smokeSources.Clear();
        for (int y = 0; y < map.Height; y++)
        for (int x = 0; x < map.Width; x++)
        {
            var tile = map[x, y];
            var centre = new Vector3(x + 0.5f, 0, y + 0.5f);
            var models = NoModels;
            (string, Transform3D)? building = null;
            bool abandoned = false;
            if (TileModels.IsLot(tile.Kind))
            {
                bool powered = sim.Power.IsPowered(x, y);
                abandoned = sim.IsAbandoned(x, y);
                float state = abandoned ? WorldLook.LotAbandoned : tile.Building.IsNone ? WorldLook.LotEmpty : WorldLook.LotBuilt;
                float seed = ((x * 7919 + y * 104729) & 1023) / 1024f;
                lotLooks[y * map.Width + x] = (Palette.ZoneTint(tile.Kind), new Color(state, WorldLook.ZoneIndex(tile.Kind), powered ? 1 : 0, seed));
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
            var tileTrees = NoTrees;
            var treePlacements = new List<TreePlacement>();
            TileModels.Trees(map, x, y, yardTree: building is not null && !abandoned, treePlacements);
            if (treePlacements.Count > 0) tileTrees = treePlacements;
            now[y * map.Width + x] = new TileDraw(tile.Kind, tile.Building, building, models, centre, abandoned, tileTrees);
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
        var transforms = new Dictionary<string, List<(Transform3D Xf, bool Abandoned)>>();
        var lots = new List<(Transform3D Xf, Color Tint, Color Data)>();
        var trees = new List<(Transform3D Xf, Color Color)>[] { new(), new(), new() };
        var slots = new List<(TileAnimation Anim, string Model, int Index, Transform3D Xf)>();
        var flatSlots = new List<(TileAnimation Anim, MultiMesh Mesh, int Index, Transform3D Xf)>();
        void Add(string model, Transform3D xf, bool abandoned, TileAnimation? anim)
        {
            if (!transforms.TryGetValue(model, out var list)) transforms[model] = list = new List<(Transform3D, bool)>();
            list.Add((xf, abandoned));
            if (anim is not null) slots.Add((anim, model, list.Count - 1, xf));
        }
        void AddTree(WorldLook.TreePart part, Transform3D xf, Color color, TileAnimation? anim)
        {
            var list = trees[(int)part];
            list.Add((xf, color));
            if (anim is not null) flatSlots.Add((anim, _trees[(int)part].Multimesh, list.Count - 1, xf));
        }

        for (int i = 0; i < now.Length; i++)
        {
            var d = now[i];
            _moving.TryGetValue(new Vector2I(i % map.Width, i / map.Width), out var anim);
            if (lotLooks[i] is { } look)
            {
                var xf = new Transform3D(Basis.Identity, d.Base);
                lots.Add((xf, look.Tint, look.Data));
                if (anim is { IncludesLot: true }) flatSlots.Add((anim, _lots.Multimesh, lots.Count - 1, xf));
            }
            if (d.BuildingModel is { } b) Add(b.Model, b.Xf, d.Abandoned, anim);
            foreach (var (model, xf) in d.Models) Add(model, xf, false, anim);
            foreach (var t in d.Trees)
            {
                // Each tree turned by its own position, so the low-poly facets do not all line up.
                var at = d.Base + t.Offset;
                var basis = new Basis(Vector3.Up, at.X * 2.1f + at.Z * 3.7f).Scaled(new Vector3(t.Scale, t.Scale, t.Scale));
                var xf = new Transform3D(basis, at);
                // A yard tree grows with its house.
                var treeAnim = anim is { Motion: Motion.Rise } ? anim : null;
                AddTree(WorldLook.TreePart.Trunk, xf, Palette.TreeTrunk, treeAnim);
                AddTree(t.Pointed ? WorldLook.TreePart.Pointed : WorldLook.TreePart.Round, xf, Palette.TreeCrowns[t.Green], treeAnim);
            }
        }
        foreach (var sink in _sinking)
            foreach (var (model, xf) in sink.Ghost!) Add(model, xf, sink.GhostAbandoned, sink);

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
                    var mesh = model.Parts[part].Mesh;
                    mmi = NewMultiMesh(mesh, WorldLook.Model(mesh, road: TileModels.IsRoadPiece(path)), useColors: false, shadows: true, custom: true);
                    _instances[(path, part)] = mmi;
                }
                var mm = mmi.Multimesh;
                mm.InstanceCount = list.Count;
                for (int i = 0; i < list.Count; i++)
                {
                    mm.SetInstanceTransform(i, list[i].Xf * model.Parts[part].Local);
                    mm.SetInstanceCustomData(i, new Color(list[i].Abandoned ? 1 : 0, 0, 0, 0));
                }
            }
        }

        _lots.Multimesh.InstanceCount = lots.Count;
        for (int i = 0; i < lots.Count; i++)
        {
            _lots.Multimesh.SetInstanceTransform(i, lots[i].Xf);
            _lots.Multimesh.SetInstanceColor(i, lots[i].Tint);
            _lots.Multimesh.SetInstanceCustomData(i, lots[i].Data);
        }
        for (int part = 0; part < trees.Length; part++)
        {
            var mm = _trees[part].Multimesh;
            mm.InstanceCount = trees[part].Count;
            for (int i = 0; i < trees[part].Count; i++)
            {
                mm.SetInstanceTransform(i, trees[part][i].Xf);
                mm.SetInstanceColor(i, trees[part][i].Color);
            }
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
        foreach (var (anim, mesh, index, xf) in flatSlots) anim.Slots.Add((mesh, index, xf));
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
            bool ghostAbandoned = false;
            if (o.BuildingModel is { } ob && buildingChanged) { ghost = [ob]; ghostAbandoned = o.Abandoned; }
            else if (kindChanged && o.Kind == TileKind.PowerPlant && o.Models.Count > 0) ghost = o.Models;
            TileAnimation? sink = null;
            if (ghost is not null)
            {
                sink = new TileAnimation { Tile = tile, Motion = Motion.Sink, Pivot = o.Base, Ghost = ghost, GhostAbandoned = ghostAbandoned, PuffSize = 1f };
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

    private MultiMeshInstance3D NewMultiMesh(Mesh mesh, Material? material, bool useColors, bool shadows, bool custom = false)
    {
        var mmi = new MultiMeshInstance3D
        {
            Multimesh = new MultiMesh
            {
                TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
                UseColors = useColors,
                UseCustomData = custom,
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

    private static StandardMaterial3D PreviewMaterial() => new()
    {
        VertexColorUseAsAlbedo = true,
        VertexColorIsSrgb = true,
        Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
        ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
        NoDepthTest = true,
        RenderPriority = 1,
    };

    private void BuildGround(int width, int height)
    {
        if (_groundSize == new Vector2I(width, height)) return;
        _groundSize = new Vector2I(width, height);
        const float margin = 120f; // past what the widest zoom shows
        _ground.Mesh = new PlaneMesh { Size = new Vector2(width + margin * 2, height + margin * 2) };
        _ground.Position = new Vector3(width / 2f, 0, height / 2f);
        _groundMaterial = WorldLook.Ground(width, height);
        _gridShown = null;
        _ground.MaterialOverride = _groundMaterial;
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
        // A bright, soft day: the sky lights the shade so shadows stay light and
        // colours stay close to their tokens; no fog (the orthographic view has no distance).
        var env = new Godot.Environment
        {
            BackgroundMode = Godot.Environment.BGMode.Color,
            BackgroundColor = Palette.GrassOutside,
            Sky = sky,
            AmbientLightSource = Godot.Environment.AmbientSource.Sky,
            AmbientLightEnergy = 0.8f,
            TonemapMode = Godot.Environment.ToneMapper.Linear,
            TonemapExposure = 1.0f,
            SsaoEnabled = true,
            SsaoRadius = 0.4f,
            SsaoIntensity = 1.0f,
        };
        AddChild(new WorldEnvironment { Environment = env });

        // A warm sun from the upper left of the default view, high enough that
        // buildings cast short shadows onto their own lots.
        _sun = new DirectionalLight3D
        {
            RotationDegrees = new Vector3(-58, -20, 0),
            LightEnergy = 0.8f,
            LightColor = Palette.Sunlight,
            ShadowEnabled = true,
            ShadowOpacity = 0.55f,
            ShadowBlur = 2f,
            DirectionalShadowMode = DirectionalLight3D.ShadowMode.Parallel2Splits,
        };
        AddChild(_sun);
    }
}
