using System.Text.Json;
using SprawlWerk.Sim;

namespace SprawlWerk.Sim.Tests;

public class SaveGameTests
{
    private static Simulation SampleCity()
    {
        var sim = new Simulation(12, 8, startingFunds: 50_000);
        sim.Map[3, 3].Height = 4;
        sim.Enqueue(new PlaceCommand(0, 0, TileKind.PowerPlant));
        sim.Enqueue(new PlaceCommand(1, 0, 4, 1, TileKind.PowerLine));
        sim.Enqueue(new PlaceCommand(2, 1, 3, 3, TileKind.Residential));
        sim.Enqueue(new PlaceCommand(6, 0, 1, 8, TileKind.Road));
        sim.Enqueue(new PlaceCommand(6, 4, TileKind.PowerLine)); // crossing
        sim.Enqueue(new PlaceCommand(8, 2, 2, 2, TileKind.Commercial));
        sim.Enqueue(new PlaceCommand(8, 6, 2, 1, TileKind.Industrial));
        for (int i = 0; i < 10; i++) sim.Step();
        return sim;
    }

    [Fact]
    public void A_save_round_trips_everything_stored()
    {
        var sim = SampleCity();
        var loaded = SaveGame.Deserialize(SaveGame.Serialize(sim));

        Assert.Equal(sim.Tick, loaded.Tick);
        Assert.Equal(sim.Funds, loaded.Funds);
        Assert.Equal(sim.Map.Width, loaded.Map.Width);
        for (int y = 0; y < sim.Map.Height; y++)
        for (int x = 0; x < sim.Map.Width; x++)
        {
            Assert.Equal(sim.Map[x, y].Kind, loaded.Map[x, y].Kind);
            Assert.Equal(sim.Map[x, y].Height, loaded.Map[x, y].Height);
        }
    }

    [Fact]
    public void Derived_power_is_rebuilt_on_load()
    {
        var sim = SampleCity();
        var loaded = SaveGame.Deserialize(SaveGame.Serialize(sim));

        Assert.Equal(sim.PoweredTiles, loaded.PoweredTiles);
        for (int y = 0; y < sim.Map.Height; y++)
        for (int x = 0; x < sim.Map.Width; x++)
            Assert.Equal(sim.Power.IsPowered(x, y), loaded.Power.IsPowered(x, y));
    }

    [Fact]
    public void A_loaded_city_continues_exactly_as_the_saved_one_would_have()
    {
        var original = SampleCity();
        var loaded = SaveGame.Deserialize(SaveGame.Serialize(original));

        foreach (var sim in new[] { original, loaded })
        {
            sim.Enqueue(new PlaceCommand(7, 0, 1, 8, TileKind.Road));
            sim.Enqueue(new PlaceCommand(9, 0, TileKind.PowerPlant));
            sim.Enqueue(new BulldozeCommand(2, 1, 1, 3));
            for (int i = 0; i < 1000; i++) sim.Step();
        }

        Assert.Equal(SaveGame.Serialize(original), SaveGame.Serialize(loaded));
        Assert.Equal(original.Date, loaded.Date);
    }

    [Fact]
    public void The_save_is_readable_json_with_a_version()
    {
        using var doc = JsonDocument.Parse(SaveGame.Serialize(SampleCity()));
        Assert.Equal(SaveGame.CurrentVersion, doc.RootElement.GetProperty("Version").GetInt32());
        Assert.Equal(8, doc.RootElement.GetProperty("Kinds").GetArrayLength());
    }

    [Fact]
    public void Every_tile_kind_has_a_save_character()
    {
        var sim = new Simulation(Enum.GetValues<TileKind>().Length, 1);
        int i = 0;
        foreach (var kind in Enum.GetValues<TileKind>()) sim.Map[i++, 0].Kind = kind;

        var loaded = SaveGame.Deserialize(SaveGame.Serialize(sim));
        i = 0;
        foreach (var kind in Enum.GetValues<TileKind>()) Assert.Equal(kind, loaded.Map[i++, 0].Kind);
    }

    // Written by the game before water existed: every kind it knew, a building,
    // stress and a budget. New kinds are appended, so it must read exactly as then.
    private const string VersionOneSave = """
        {
          "Version": 1, "Width": 8, "Height": 2, "Tick": 240, "Funds": 1234,
          "Kinds": [".RCI=-P+", "RRRR===="],
          "Heights": [[0,1,2,3,4,5,6,7],[0,0,0,0,0,0,0,0]],
          "Random": 42,
          "Demand": [100, -20, 5],
          "Buildings": [{ "X": 1, "Y": 0, "Type": "base:house" }],
          "Stress": [{ "X": 1, "Y": 0, "Months": 2, "Abandoned": false }],
          "Taxes": [7, 8, 9],
          "LastBudget": null
        }
        """;

    [Fact]
    public void A_version_one_save_from_before_water_loads_unchanged()
    {
        var sim = SaveGame.Deserialize(VersionOneSave, content: TestContent.Load());

        TileKind[] row0 =
        [
            TileKind.Empty, TileKind.Residential, TileKind.Commercial, TileKind.Industrial,
            TileKind.Road, TileKind.PowerLine, TileKind.PowerPlant, TileKind.RoadWithLine,
        ];
        for (int x = 0; x < 8; x++)
        {
            Assert.Equal(row0[x], sim.Map[x, 0].Kind);
            Assert.Equal(x, sim.Map[x, 0].Height);
            Assert.Equal(x < 4 ? TileKind.Residential : TileKind.Road, sim.Map[x, 1].Kind);
        }
        Assert.Equal(240, sim.Tick);
        Assert.Equal(1234, sim.Funds);
        Assert.Equal(new Demand(100, -20, 5), sim.Demand);
        Assert.Equal(new TaxRates(7, 8, 9), sim.Taxes);
        Assert.Equal("base:house", sim.Inspect(1, 0).BuildingTypeId);
        Assert.Equal(2, sim.Stress(1, 0));
        Assert.Empty(sim.LoadReport);

        // Written back, the old kinds keep their old characters.
        using var doc = JsonDocument.Parse(SaveGame.Serialize(sim));
        Assert.Equal(".RCI=-P+", doc.RootElement.GetProperty("Kinds")[0].GetString());
    }

    [Fact]
    public void Water_is_saved_as_a_tilde()
    {
        var sim = new Simulation(2, 1);
        sim.Map[1, 0].Kind = TileKind.Water;
        using var doc = JsonDocument.Parse(SaveGame.Serialize(sim));
        Assert.Equal(".~", doc.RootElement.GetProperty("Kinds")[0].GetString());
        Assert.Equal(TileKind.Water, SaveGame.Deserialize(SaveGame.Serialize(sim)).Map[1, 0].Kind);
    }

    [Fact]
    public void A_save_from_a_newer_game_is_refused_not_misread()
    {
        var json = SaveGame.Serialize(SampleCity()).Replace("\"Version\": 1", "\"Version\": 99");
        var e = Assert.Throws<SaveFormatException>(() => SaveGame.Deserialize(json));
        Assert.Contains("newer", e.Message);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("{\"Version\":1,\"Width\":2,\"Height\":1,\"Tick\":0,\"Funds\":0,\"Kinds\":[\"..\",\"..\"],\"Heights\":[[0,0]]}")]
    [InlineData("{\"Version\":1,\"Width\":2,\"Height\":1,\"Tick\":0,\"Funds\":0,\"Kinds\":[\"?.\"],\"Heights\":[[0,0]]}")]
    [InlineData("{\"Version\":1,\"Width\":2,\"Height\":1,\"Tick\":0,\"Funds\":0,\"Kinds\":[\"...\"],\"Heights\":[[0,0]]}")]
    [InlineData("{\"Version\":1,\"Width\":2,\"Height\":1,\"Tick\":-5,\"Funds\":0,\"Kinds\":[\"..\"],\"Heights\":[[0,0]]}")]
    [InlineData("{\"Version\":1,\"Width\":2,\"Height\":1,\"Tick\":0,\"Funds\":0,\"Kinds\":[\"..\"],\"Heights\":[[0,300]]}")]
    public void Damaged_saves_are_refused_with_a_clear_error(string json)
    {
        Assert.Throws<SaveFormatException>(() => SaveGame.Deserialize(json));
    }

    private static string Header(long width, long height, string rest = "") =>
        $"{{\"Version\":1,\"Width\":{width},\"Height\":{height},\"Tick\":0,\"Funds\":0{rest}}}";

    [Fact]
    public void A_huge_width_is_refused_before_anything_is_allocated()
    {
        var json = Header(2_000_000_000, 1, ",\"Kinds\":[\"..\"],\"Heights\":[[0,0]]");
        var e = Assert.Throws<SaveFormatException>(() => SaveGame.Deserialize(json));
        Assert.Contains("too large", e.Message);
    }

    [Fact]
    public void A_size_whose_product_overflows_int_is_refused()
    {
        var json = Header(70_000, 70_000);
        Assert.Throws<SaveFormatException>(() => SaveGame.Deserialize(json));
    }

    [Fact]
    public void Each_side_and_the_total_are_capped()
    {
        // One tile over the per-side cap on either axis is refused.
        Assert.Throws<SaveFormatException>(() => SaveGame.Deserialize(Header(SaveGame.MaxSide + 1, 1)));
        Assert.Throws<SaveFormatException>(() => SaveGame.Deserialize(Header(1, SaveGame.MaxSide + 1)));
    }

    [Fact]
    public void A_ragged_row_is_refused_and_named()
    {
        var json = Header(2, 2, ",\"Kinds\":[\"..\",\"...\"],\"Heights\":[[0,0],[0,0]]");
        var e = Assert.Throws<SaveFormatException>(() => SaveGame.Deserialize(json));
        Assert.Contains("row 1", e.Message);

        var heights = Header(2, 2, ",\"Kinds\":[\"..\",\"..\"],\"Heights\":[[0,0],[0]]");
        Assert.Contains("row 1", Assert.Throws<SaveFormatException>(() => SaveGame.Deserialize(heights)).Message);
    }

    [Theory]
    [InlineData(2_000_000_000, 1)]
    [InlineData(70_000, 70_000)]
    [InlineData(1025, 1)]
    public void ReadInfo_refuses_an_oversize_map(long width, long height)
    {
        Assert.Throws<SaveFormatException>(() => SaveGame.ReadInfo(Header(width, height)));
    }

    [Fact]
    public void The_largest_allowed_map_still_reads()
    {
        var info = SaveGame.ReadInfo(Header(SaveGame.MaxSide, SaveGame.MaxSide));
        Assert.Equal(SaveGame.MaxSide, info.Width);
    }
}
