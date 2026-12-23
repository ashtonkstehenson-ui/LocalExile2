using System.Text.Json;
using GameServer.Core.Protocol.Instance;
using GameServer.Core.World;

namespace GameServer.Gateway.Tests;

public class EndgameCataloguePoe2Tests : IDisposable
{
    readonly string _varieties = Path.GetTempFileName();
    readonly string _packs = Path.GetTempFileName();

    public void Dispose()
    {
        File.Delete(_varieties);
        File.Delete(_packs);
    }

    [Fact]
    public void Only_enabled_map_tables_add_monsters_and_earlier_campaign_rows_win()
    {
        const string member = "Metadata/Monsters/TestMapMember";
        var existing = new Poe2Monsters.Variety("Shared", 11, MonsterObjectPoe2.BaseComponents);
        var varieties = new Dictionary<string, Poe2Monsters.Variety> { [existing.Id] = existing };
        var packs = new Dictionary<string, IReadOnlyList<Poe2MonsterPacks.Pack>>
        {
            ["Campaign"] = [new("Original", 1, 1, [(existing.Id, 1)])],
        };
        File.WriteAllText(_varieties, JsonSerializer.Serialize(new[]
        {
            existing with { Id = "shared", Row = 77 },
            new Poe2Monsters.Variety(member, 12, MonsterObjectPoe2.BaseComponents),
        }));
        File.WriteAllText(_packs, """
            {
              "Campaign": [],
              "MapTest": [{"id":"TestPack","min":1,"max":1,"entries":[["Metadata/Monsters/TestMapMember",1]]}]
            }
            """);

        Assert.Same(varieties, Program.Poe2EndgameVarieties(varieties, _varieties, on: false));
        Assert.Same(packs, Program.Poe2EndgamePacks(packs, _packs, on: false));
        var loaded = Program.Poe2EndgameVarieties(varieties, _varieties, on: true);
        var areas = Program.Poe2EndgamePacks(packs, _packs, on: true);
        Assert.Same(existing, loaded["shared"]);
        Assert.Same(packs["Campaign"], areas["Campaign"]);
        Assert.Single(varieties);
        Assert.Single(packs);

        var placed = Poe2MonsterPacks.Place(areas["MapTest"], (x, y) => x >= 0 && y >= 0 && x < 200 && y < 200,
            200, 200, 40000, [], new Random(1));
        var monsters = Poe2Monsters.InArea(placed, loaded, 65, [], []);
        Assert.NotEmpty(monsters);
        Assert.All(monsters, m => Assert.Equal(member, m.VarietyId));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Missing_or_unreadable_map_files_leave_the_campaign_available(bool missing)
    {
        if (missing)
        {
            File.Delete(_varieties);
            File.Delete(_packs);
        }
        else
        {
            File.WriteAllText(_varieties, "[");
            File.WriteAllText(_packs, """{"MapTest":[{}]}""");
        }
        var varieties = new Dictionary<string, Poe2Monsters.Variety> { ["Existing"] = new("Existing", 1, []) };
        var packs = new Dictionary<string, IReadOnlyList<Poe2MonsterPacks.Pack>> { ["Campaign"] = [] };
        Assert.Same(varieties, Program.Poe2EndgameVarieties(varieties, _varieties, on: true));
        Assert.Same(packs, Program.Poe2EndgamePacks(packs, _packs, on: true));
    }
}
