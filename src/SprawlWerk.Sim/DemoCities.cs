using SprawlWerk.Sim.Content;

namespace SprawlWerk.Sim;

/// <summary>A generated city and the tile at its heart (where a camera should look first).</summary>
public sealed record GeneratedCity(Simulation City, int CentreX, int CentreY);

/// <summary>
/// Ready-made cities written straight into stored state, the way a save is
/// loaded: terrain, roads, zones, power and grown buildings, then every derived
/// network rebuilt. Integer maths, index order and <see cref="CityRandom"/>
/// only, so the same seed always gives the same city, tile for tile.
/// </summary>
public static class DemoCities
{
    /// <summary>Map size of the coastal demo (an open decision; 48 runs comfortably in the game).</summary>
    public const int CoastalSize = 48;

    public const ulong CoastalSeed = 7;

    /// <summary>Road spacing: a road every <c>Spacing</c> tiles leaves 5×5 blocks, all within road reach.</summary>
    private const int Spacing = 6;

    /// <summary>Roads keep at least this many tiles of beach and lot between them and the water.</summary>
    private const int RoadShoreGap = 2;

    /// <summary>
    /// A mature coastal town: sea along the east with a bay and a small island,
    /// beaches left as open land, a road grid that stops short of the shore, a
    /// commercial centre, homes around it, industry and the power station to the
    /// south-west, lines carried over roads between blocks, and buildings already
    /// grown (in proportions the demand rules are content with). One residential
    /// block in the north-east has no line reaching it: it starts abandoned, to
    /// show decline. Funds, taxes and every rule are a new city's defaults.
    /// </summary>
    /// <param name="content">The loaded content; buildings are chosen from the types growth would use.</param>
    /// <param name="size">Width and height in tiles, 32 or more.</param>
    public static GeneratedCity Coastal(ContentSet content, ulong seed = CoastalSeed, int size = CoastalSize)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (size < 32) throw new ArgumentOutOfRangeException(nameof(size), size, "the coastal demo needs at least 32 tiles");

        var sim = new Simulation(size, size, content: content, seed: seed);
        var map = sim.Map;
        var rng = new CityRandom(seed);
        int centreX = Spacing * ((size * 7 / 16 - 3 + Spacing / 2) / Spacing) + 3; // a road crossing
        int centreY = Spacing * ((size / 2 - 4 + Spacing / 2) / Spacing) + 4;

        Coast(map, rng);
        var shore = ShoreDistance(map);

        // Roads: a grid of rows and columns, cut back from the shore.
        for (int y = 0; y < size; y++)
        for (int x = 0; x < size; x++)
            if ((IsRoadRow(y) || IsRoadColumn(x)) && shore[y * size + x] > RoadShoreGap)
                map[x, y].Kind = TileKind.Road;

        // Zones by block, within a ring around the centre; beaches (next to water) stay open.
        int reach = size / 2;
        for (int y = 0; y < size; y++)
        for (int x = 0; x < size; x++)
        {
            if (map[x, y].Kind != TileKind.Empty || shore[y * size + x] < 2) continue;
            var (bx, by) = Block(x, y);
            var (mx, my) = BlockMiddle(bx, by);
            if (Chebyshev(mx, my, centreX, centreY) > reach) continue;
            map[x, y].Kind = ZoneFor(mx, my, centreX, centreY, size);
        }

        // The power station: the industrial block furthest south-west, then the next.
        var plantBlocks = new List<(int Bx, int By)>();
        foreach (var block in BlocksIn(map, TileKind.Industrial).OrderBy(b => b.Bx - b.By).ThenBy(b => b.By))
            if (plantBlocks.Count < 2 && FullBlock(map, block.Bx, block.By, TileKind.Industrial)) plantBlocks.Add(block);
        foreach (var (bx, by) in plantBlocks) FillBlock(map, bx, by, TileKind.PowerPlant);

        // The block that starts abandoned: the most north-easterly whole residential one.
        var dark = BlocksIn(map, TileKind.Residential)
            .Where(b => FullBlock(map, b.Bx, b.By, TileKind.Residential))
            .OrderBy(b => b.By - b.Bx).ThenBy(b => b.By).First();

        // Lines over the roads join each block to its neighbours, never to the dark block.
        var blocks = BlocksIn(map, null);
        foreach (var (bx, by) in blocks)
        {
            if ((bx, by) == dark) continue;
            if (blocks.Contains((bx + 1, by)) && (bx + 1, by) != dark) Cross(map, bx, by, alongX: true);
            if (blocks.Contains((bx, by + 1)) && (bx, by + 1) != dark) Cross(map, bx, by, alongX: false);
        }

        // Zones the grid or the roads cannot reach (cut off by the bay) go back to open land.
        var grid = new PowerGrid(size, size, new PowerRules(PlantCapacity: 1_000_000));
        grid.Recompute(map);
        var roads = new RoadAccess(size, size, sim.Growth.RoadAccess);
        roads.Recompute(map);
        for (int y = 0; y < size; y++)
        for (int x = 0; x < size; x++)
            if (map[x, y].IsZone && Block(x, y) != dark && (!grid.IsPowered(x, y) || !roads.HasAccess(x, y)))
                map[x, y].Kind = TileKind.Empty;

        GrowBuildings(sim, rng, dark, centreX, centreY);
        SizePowerStation(sim, plantBlocks);

        // The dark block was lived in once: it starts abandoned.
        for (int y = 0; y < size; y++)
        for (int x = 0; x < size; x++)
            if (Block(x, y) == dark && !map[x, y].Building.IsNone)
                sim.RestoreStress(x, y, sim.Growth.AbandonAt, abandoned: true);

        sim.Restore(0, seed, demand: null);
        return new GeneratedCity(sim, centreX, centreY);
    }

    // --- terrain ---

    // Sea from a wobbling shore to the east edge, turning west along the south;
    // a bay cut into the land; a small island offshore in the north.
    private static void Coast(CityMap map, CityRandom rng)
    {
        int size = map.Width;
        int baseShore = size * 2 / 3 + 2;
        var walk = new int[size];
        int w = 0;
        for (int y = 0; y < size; y++)
        {
            w = Math.Clamp(w + rng.Next(3) - 1, -2, 2);
            walk[y] = w;
        }
        var shore = new int[size];
        int south = size * 3 / 4;
        for (int y = 0; y < size; y++)
        {
            int smooth = (walk[Math.Max(0, y - 1)] + walk[y] + walk[Math.Min(size - 1, y + 1)]) / 3;
            shore[y] = baseShore + smooth - Math.Max(0, y - south);
        }

        int bayX = baseShore - 2, bayY = size / 2 + 6 + rng.Next(3) - 1;
        int rx = 5, ry = 4;
        int isleX = size - 5, isleY = 6 + rng.Next(3);

        for (int y = 0; y < size; y++)
        for (int x = 0; x < size; x++)
        {
            int dx = x - bayX, dy = y - bayY, ix = x - isleX, iy = y - isleY;
            bool sea = x >= shore[y];
            bool bay = dx * dx * ry * ry + dy * dy * rx * rx <= rx * rx * ry * ry;
            bool island = ix * ix + iy * iy <= 5;
            if ((sea || bay) && !island) map[x, y].Kind = TileKind.Water;
        }
    }

    /// <summary>Steps to the nearest water, counting diagonals as one (capped at 8; 0 on water).</summary>
    private static int[] ShoreDistance(CityMap map)
    {
        const int far = 8;
        var d = new int[map.Width * map.Height];
        for (int y = 0; y < map.Height; y++)
        for (int x = 0; x < map.Width; x++)
        {
            int best = far;
            for (int oy = -far + 1; oy < far && best > 0; oy++)
            for (int ox = -far + 1; ox < far; ox++)
            {
                int r = Math.Max(Math.Abs(ox), Math.Abs(oy));
                if (r < best && map.InBounds(x + ox, y + oy) && map[x + ox, y + oy].IsWater) best = r;
            }
            d[y * map.Width + x] = best;
        }
        return d;
    }

    // --- blocks ---

    private static bool IsRoadRow(int y) => y % Spacing == 4;

    private static bool IsRoadColumn(int x) => x % Spacing == 3;

    // Block (bx, by) spans x 4+6bx .. 8+6bx and y 5+6by .. 9+6by; the strips at the
    // west and north edges are blocks -1.
    private static (int Bx, int By) Block(int x, int y) => (FloorDiv(x - 4, Spacing), FloorDiv(y - 5, Spacing));

    private static (int X, int Y) BlockMiddle(int bx, int by) => (6 + Spacing * bx, 7 + Spacing * by);

    private static int FloorDiv(int a, int b) => a >= 0 ? a / b : -((-a + b - 1) / b);

    private static int Chebyshev(int x0, int y0, int x1, int y1) => Math.Max(Math.Abs(x0 - x1), Math.Abs(y0 - y1));

    private static IEnumerable<(int X, int Y)> TilesOf(CityMap map, int bx, int by)
    {
        for (int y = 5 + Spacing * by; y < 10 + Spacing * by; y++)
        for (int x = 4 + Spacing * bx; x < 9 + Spacing * bx; x++)
            if (map.InBounds(x, y)) yield return (x, y);
    }

    private static bool FullBlock(CityMap map, int bx, int by, TileKind kind)
    {
        int n = 0;
        foreach (var (x, y) in TilesOf(map, bx, by))
        {
            if (map[x, y].Kind != kind) return false;
            n++;
        }
        return n == (Spacing - 1) * (Spacing - 1);
    }

    private static void FillBlock(CityMap map, int bx, int by, TileKind kind)
    {
        foreach (var (x, y) in TilesOf(map, bx, by)) map[x, y].Kind = kind;
    }

    /// <summary>Blocks holding at least one tile of the kind (any zone or plant when null), in index order of their first tile.</summary>
    private static List<(int Bx, int By)> BlocksIn(CityMap map, TileKind? kind)
    {
        var list = new List<(int, int)>();
        for (int y = 0; y < map.Height; y++)
        for (int x = 0; x < map.Width; x++)
        {
            var k = map[x, y].Kind;
            bool match = kind is { } want ? k == want : map[x, y].IsZone || k == TileKind.PowerPlant;
            if (match && !list.Contains(Block(x, y))) list.Add(Block(x, y));
        }
        return list;
    }

    private static TileKind ZoneFor(int mx, int my, int cx, int cy, int size)
    {
        if (Chebyshev(mx, my, cx, cy) <= 3) return TileKind.Commercial; // the four blocks round the centre crossing
        if (my > cy + 8 && mx < cx - 4) return TileKind.Industrial;     // the south-west
        if (my > size * 3 / 4 && mx == cx + 3) return TileKind.Commercial; // shops by the south beach
        return TileKind.Residential;
    }

    // One line tile over the road between a block and its east (alongX) or south
    // neighbour, as near the block's middle as land allows on both sides.
    private static void Cross(CityMap map, int bx, int by, bool alongX)
    {
        var (mx, my) = BlockMiddle(bx, by);
        foreach (int offset in new[] { 0, -1, 1, -2, 2 })
        {
            int x = alongX ? 9 + Spacing * bx : mx + offset;
            int y = alongX ? my + offset : 10 + Spacing * by;
            if (!map.InBounds(x, y) || map[x, y].Kind != TileKind.Road) continue;
            var (ax, ay, bx2, by2) = alongX ? (x - 1, y, x + 1, y) : (x, y - 1, x, y + 1);
            if (!map.InBounds(ax, ay) || !map.InBounds(bx2, by2)) continue;
            if (!Conducts(map[ax, ay]) || !Conducts(map[bx2, by2])) continue;
            map[x, y].Kind = TileKind.RoadWithLine;
            return;
        }

        static bool Conducts(Tile t) => t.IsZone || t.Kind == TileKind.PowerPlant;
    }

    // --- the town ---

    // Homes nearly everywhere (fuller near the centre); then shops and industry,
    // nearest the centre first, until each has the jobs the residents call for.
    private static void GrowBuildings(Simulation sim, CityRandom rng, (int, int) dark, int cx, int cy)
    {
        var map = sim.Map;
        var content = sim.Content!;
        var g = sim.Growth;
        int size = map.Width;

        TypeHandle Pick(ZoneKind zone)
        {
            var types = sim.BuildingTypesFor(zone);
            return types.Count == 0 ? default : types[rng.Next(types.Count)];
        }

        long residents = 0;
        for (int y = 0; y < size; y++)
        for (int x = 0; x < size; x++)
        {
            if (map[x, y].Kind != TileKind.Residential) continue;
            bool isDark = Block(x, y) == dark;
            int fill = isDark ? 100 : Math.Max(55, 98 - 2 * Chebyshev(x, y, cx, cy));
            if (rng.Next(100) >= fill) continue;
            map[x, y].Building = Pick(ZoneKind.Residential);
            if (!map[x, y].Building.IsNone && !isDark) residents += content[map[x, y].Building].Residents;
        }

        long workers = residents * g.LabourShare / 100;
        Fill(ZoneKind.Commercial, residents * g.CommercialPer100 / 100);
        Fill(ZoneKind.Industrial, workers * g.IndustrialShare / 100 + g.ExportJobs);

        void Fill(ZoneKind zone, long jobsWanted)
        {
            var kind = Simulation.KindOf(zone);
            var lots = new List<(int Distance, int Index)>();
            for (int i = 0; i < size * size; i++)
                if (map[i % size, i / size].Kind == kind)
                    lots.Add((Chebyshev(i % size, i / size, cx, cy), i));
            lots.Sort();
            long jobs = 0;
            foreach (var (_, i) in lots)
            {
                if (jobs >= jobsWanted) break;
                ref var tile = ref map[i % size, i / size];
                tile.Building = Pick(zone);
                if (!tile.Building.IsNone) jobs += content[tile.Building].Jobs;
            }
        }
    }

    // Keep as many plants as the town needs, with a margin for growth; the rest
    // of the station's blocks become industrial lots.
    private static void SizePowerStation(Simulation sim, List<(int Bx, int By)> plantBlocks)
    {
        var map = sim.Map;
        var rules = sim.Power.Rules;
        var content = sim.Content!;
        var stationTiles = plantBlocks.SelectMany(b => TilesOf(map, b.Bx, b.By)).ToList();

        long demand = 0;
        for (int y = 0; y < map.Height; y++)
        for (int x = 0; x < map.Width; x++)
        {
            var t = map[x, y];
            if (!t.IsZone) continue;
            demand += t.Building.IsNone ? rules.DemandFor(t.Kind) : content[t.Building].PowerUse;
        }

        int lotUse = rules.DemandFor(TileKind.Industrial);
        int plants = 1;
        while (plants < stationTiles.Count
               && (long)plants * rules.PlantCapacity * 100 < (demand + (long)(stationTiles.Count - plants) * lotUse) * 115)
            plants++;

        // Plants fill the station from its south-west corner; lots take the rest.
        var order = stationTiles.OrderBy(t => t.X - t.Y).ThenBy(t => t.Y * map.Width + t.X).ToList();
        for (int k = 0; k < order.Count; k++)
            map[order[k].X, order[k].Y].Kind = k < plants ? TileKind.PowerPlant : TileKind.Industrial;
    }
}
