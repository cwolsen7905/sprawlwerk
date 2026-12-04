using SprawlWerk.Sim;
using SprawlWerk.Sim.Content;

namespace SprawlWerk.Sim.Tests;

public class DemoCityTests
{
    private static GeneratedCity Generate(ulong seed = DemoCities.CoastalSeed) =>
        DemoCities.Coastal(TestContent.Load(), seed);

    [Fact]
    public void The_same_seed_gives_the_same_city()
    {
        Assert.Equal(SaveGame.Serialize(Generate().City), SaveGame.Serialize(Generate().City));
    }

    [Fact]
    public void A_different_seed_gives_a_different_coast()
    {
        Assert.NotEqual(SaveGame.Serialize(Generate(1).City), SaveGame.Serialize(Generate(2).City));
    }

    [Fact]
    public void It_is_a_coastal_town_of_the_demo_size()
    {
        var sim = Generate().City;
        Assert.Equal(DemoCities.CoastalSize, sim.Map.Width);
        Assert.Equal(DemoCities.CoastalSize, sim.Map.Height);
        int water = 0, roads = 0, crossings = 0, plants = 0, built = 0;
        foreach (var t in Tiles(sim))
        {
            water += t.IsWater ? 1 : 0;
            roads += t.Kind is TileKind.Road or TileKind.RoadWithLine ? 1 : 0;
            crossings += t.Kind == TileKind.RoadWithLine ? 1 : 0;
            plants += t.Kind == TileKind.PowerPlant ? 1 : 0;
            built += t.Building.IsNone ? 0 : 1;
        }
        Assert.InRange(water, sim.Map.Width * sim.Map.Height / 8, sim.Map.Width * sim.Map.Height / 2);
        Assert.True(roads > 100 && crossings > 10 && plants > 0 && built > 300);
        Assert.True(sim.Residents > 0 && sim.CommercialJobs > 0 && sim.IndustrialJobs > 0);
        Assert.Equal(Simulation.DefaultStartingFunds, sim.Funds);
        Assert.Equal(TaxRates.All(sim.Growth.NeutralTax), sim.Taxes);
    }

    [Fact]
    public void Nothing_is_built_on_water_and_roads_keep_off_the_shore()
    {
        var sim = Generate().City;
        var map = sim.Map;
        for (int y = 0; y < map.Height; y++)
        for (int x = 0; x < map.Width; x++)
        {
            if (map[x, y].IsWater) Assert.True(map[x, y].Building.IsNone);
            if (!RoadAccess.CarriesRoad(map[x, y].Kind) && !map[x, y].IsZone) continue;
            foreach (var (nx, ny) in map.Neighbours(x, y))
                Assert.False(map[nx, ny].IsWater, $"({x},{y}) is built right on the water");
        }
    }

    [Fact]
    public void Buildings_are_types_growth_could_have_grown_there()
    {
        var sim = Generate().City;
        var content = sim.Content!;
        for (int y = 0; y < sim.Map.Height; y++)
        for (int x = 0; x < sim.Map.Width; x++)
        {
            var t = sim.Map[x, y];
            if (t.Building.IsNone) continue;
            Assert.True(t.IsZone);
            var type = content[t.Building];
            // What growth picks from: a 1x1, low-density building of the tile's zone.
            Assert.Equal(TypeRole.Building, type.Role);
            Assert.Equal(t.Kind, type.Zone switch
            {
                ZoneKind.Residential => TileKind.Residential,
                ZoneKind.Commercial => TileKind.Commercial,
                _ => TileKind.Industrial,
            });
            Assert.Equal(Density.Low, type.Density ?? Density.Low);
            Assert.Equal((1, 1), (type.Width, type.Height));
        }
    }

    [Fact]
    public void One_unpowered_block_starts_abandoned_and_everything_else_is_powered()
    {
        var sim = Generate().City;
        int abandoned = 0;
        for (int y = 0; y < sim.Map.Height; y++)
        for (int x = 0; x < sim.Map.Width; x++)
        {
            if (!sim.Map[x, y].IsZone) continue;
            if (sim.IsAbandoned(x, y))
            {
                abandoned++;
                Assert.False(sim.Power.IsPowered(x, y));
                Assert.Equal(TileStatus.Abandoned, sim.Inspect(x, y).Status);
                Assert.Equal(TileKind.Residential, sim.Map[x, y].Kind);
            }
            else if (!sim.Power.IsPowered(x, y))
            {
                // Only the dark block's own empty lots may be unpowered.
                Assert.True(sim.Map[x, y].Building.IsNone);
            }
        }
        Assert.Equal(25, abandoned); // one whole 5x5 block
        Assert.Equal(0, sim.Power.ZonesWithoutSupply);
    }

    [Fact]
    public void The_generated_city_steps_a_thousand_ticks_deterministically()
    {
        var a = Generate().City;
        var b = Generate().City;
        for (int i = 0; i < 1000; i++) { a.Step(); b.Step(); }
        Assert.Equal(SaveGame.Serialize(a), SaveGame.Serialize(b));
        Assert.True(a.Residents > 0);
    }

    [Fact]
    public void The_generated_city_saves_and_continues_like_any_city()
    {
        var original = Generate().City;
        for (int i = 0; i < 200; i++) original.Step();
        var loaded = SaveGame.Deserialize(SaveGame.Serialize(original), content: original.Content);
        Assert.Empty(loaded.LoadReport);
        for (int i = 0; i < 1000; i++) { original.Step(); loaded.Step(); }
        Assert.Equal(SaveGame.Serialize(original), SaveGame.Serialize(loaded));
    }

    [Fact]
    public void The_centre_is_a_commercial_crossing_on_land()
    {
        var g = Generate();
        Assert.True(RoadAccess.CarriesRoad(g.City.Map[g.CentreX, g.CentreY].Kind));
        Assert.Equal(TileKind.Commercial, g.City.Map[g.CentreX + 1, g.CentreY + 1].Kind);
    }

    [Fact]
    public void Too_small_a_map_is_refused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => DemoCities.Coastal(TestContent.Load(), size: 20));
    }

    private static IEnumerable<Tile> Tiles(Simulation sim)
    {
        for (int y = 0; y < sim.Map.Height; y++)
        for (int x = 0; x < sim.Map.Width; x++)
            yield return sim.Map[x, y];
    }
}
