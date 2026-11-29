using SprawlWerk.Sim;

namespace SprawlWerk.Sim.Tests;

public class WaterTests
{
    // A 6x3 map whose east half (x 3..5) is water.
    private static Simulation Coast(long funds = 10_000)
    {
        var sim = new Simulation(6, 3, funds);
        for (int y = 0; y < 3; y++)
        for (int x = 3; x < 6; x++)
            sim.Map[x, y].Kind = TileKind.Water;
        return sim;
    }

    [Theory]
    [InlineData(TileKind.Residential)]
    [InlineData(TileKind.Commercial)]
    [InlineData(TileKind.Industrial)]
    [InlineData(TileKind.Road)]
    [InlineData(TileKind.PowerLine)]
    [InlineData(TileKind.PowerPlant)]
    [InlineData(TileKind.RoadWithLine)]
    public void Nothing_can_be_placed_on_water(TileKind kind)
    {
        var sim = Coast();
        var command = new PlaceCommand(4, 1, kind);
        var quote = sim.Quote(command);
        sim.Enqueue(command);
        sim.Step();

        Assert.Equal(Refusal.Water, quote.Refusal);
        Assert.Equal(quote, sim.LastOutcomes[0].Result); // Quote agrees with Step
        Assert.Equal(TileKind.Water, sim.Map[4, 1].Kind);
        Assert.Equal(10_000, sim.Funds);
    }

    [Fact]
    public void A_drag_across_the_shore_builds_and_charges_only_the_land()
    {
        var sim = Coast();
        var command = new PlaceCommand(0, 1, 6, 1, TileKind.Road);
        var quote = sim.Quote(command);
        sim.Enqueue(command);
        sim.Step();

        Assert.True(quote.Accepted);
        Assert.Equal(3, quote.TilesChanged);
        Assert.Equal(3 * sim.Prices.Build(TileKind.Road), quote.Cost);
        Assert.Equal(quote, sim.LastOutcomes[0].Result);
        for (int x = 0; x < 3; x++) Assert.Equal(TileKind.Road, sim.Map[x, 1].Kind);
        for (int x = 3; x < 6; x++) Assert.Equal(TileKind.Water, sim.Map[x, 1].Kind);
    }

    [Fact]
    public void Land_already_built_plus_water_is_refused_as_water()
    {
        var sim = Coast();
        sim.Map[2, 0].Kind = TileKind.Road;
        Assert.Equal(Refusal.Water, sim.Quote(new PlaceCommand(2, 0, 2, 1, TileKind.Road)).Refusal);
    }

    [Fact]
    public void Water_cannot_be_placed_as_a_tile()
    {
        var sim = Coast();
        Assert.Equal(Refusal.Water, sim.Quote(new PlaceCommand(0, 0, TileKind.Water)).Refusal);
    }

    [Fact]
    public void Bulldozing_water_does_nothing()
    {
        var sim = Coast();
        var command = new BulldozeCommand(3, 0, 3, 3);
        var quote = sim.Quote(command);
        sim.Enqueue(command);
        sim.Step();

        Assert.Equal(Refusal.NothingToChange, quote.Refusal);
        Assert.Equal(quote, sim.LastOutcomes[0].Result);
        Assert.Equal(TileKind.Water, sim.Map[4, 1].Kind);
        Assert.Equal(10_000, sim.Funds);
    }

    [Fact]
    public void Bulldozing_across_the_shore_clears_only_the_land()
    {
        var sim = Coast();
        sim.Map[2, 1].Kind = TileKind.Road;
        var quote = sim.Quote(new BulldozeCommand(2, 1, 2, 1));
        Assert.Equal(1, quote.TilesChanged);
        Assert.Equal(sim.Prices.Demolish, quote.Cost);
        sim.Enqueue(new BulldozeCommand(2, 1, 2, 1));
        sim.Step();
        Assert.Equal(TileKind.Empty, sim.Map[2, 1].Kind);
        Assert.Equal(TileKind.Water, sim.Map[3, 1].Kind);
    }

    [Fact]
    public void Water_does_not_conduct_power()
    {
        // Plant, water, zone: the zone is not reached across the water.
        var sim = new Simulation(3, 1);
        sim.Map[0, 0].Kind = TileKind.PowerPlant;
        sim.Map[1, 0].Kind = TileKind.Water;
        sim.Map[2, 0].Kind = TileKind.Residential;
        sim.Step();

        Assert.False(sim.Map[1, 0].ConductsPower);
        Assert.False(sim.Power.IsPowered(1, 0));
        Assert.False(sim.Power.IsPowered(2, 0));
    }

    [Fact]
    public void Water_is_not_road()
    {
        Assert.False(RoadAccess.CarriesRoad(TileKind.Water));
        var sim = Coast();
        sim.Map[3, 1].Kind = TileKind.Road; // replaces one water tile: now a road on the shore
        sim.Map[0, 0].Kind = TileKind.Residential;
        sim.Step();
        Assert.Equal(0, sim.Roads.Distance(3, 1));
        Assert.NotEqual(0, sim.Roads.Distance(4, 1)); // the water beside it is not road
    }

    [Fact]
    public void Inspect_reports_water_as_not_a_zone()
    {
        var sim = Coast();
        sim.Step();
        var r = sim.Inspect(4, 1);

        Assert.Equal(TileKind.Water, r.Kind);
        Assert.Equal(TileStatus.NotAZone, r.Status);
        Assert.Equal(GrowthBlock.NotAZone, r.GrowthBlock);
        Assert.Null(r.Zone);
        Assert.Null(r.BuildingTypeId);
        Assert.False(r.Powered);
    }

    [Fact]
    public void Water_costs_no_upkeep()
    {
        var sim = new Simulation(4, 4, content: TestContent.Load());
        for (int y = 0; y < 4; y++)
        for (int x = 0; x < 4; x++)
            sim.Map[x, y].Kind = TileKind.Water;
        Assert.Equal(0, sim.UpkeepOf(TileKind.Water));
        Assert.Equal(0, sim.ProjectBudget().Expenses);
    }

    [Fact]
    public void Water_survives_a_save_and_a_city_with_water_continues_identically()
    {
        var original = Coast();
        original.Enqueue(new PlaceCommand(0, 0, 6, 3, TileKind.Residential));
        original.Step();
        var loaded = SaveGame.Deserialize(SaveGame.Serialize(original));
        Assert.Equal(TileKind.Water, loaded.Map[5, 2].Kind);

        foreach (var sim in new[] { original, loaded })
        {
            sim.Enqueue(new PlaceCommand(0, 1, 6, 1, TileKind.Road));
            sim.Enqueue(new BulldozeCommand(0, 0, 6, 1));
            for (int i = 0; i < 1000; i++) sim.Step();
        }
        Assert.Equal(SaveGame.Serialize(original), SaveGame.Serialize(loaded));
    }

    [Fact]
    public void Same_commands_on_the_same_coast_give_the_same_city()
    {
        string Run()
        {
            var sim = Coast();
            sim.Enqueue(new PlaceCommand(0, 0, 6, 3, TileKind.Commercial));
            sim.Enqueue(new BulldozeCommand(1, 1, 5, 1));
            for (int i = 0; i < 300; i++) sim.Step();
            return SaveGame.Serialize(sim);
        }
        Assert.Equal(Run(), Run());
    }
}
