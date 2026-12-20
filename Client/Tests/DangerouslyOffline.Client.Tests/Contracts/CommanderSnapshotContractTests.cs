using System.Text.Json;
using System.Text.Json.Nodes;
using DangerouslyOffline.Client;
using Xunit;

namespace DangerouslyOffline.Client.Tests.Contracts;

/// <summary>docs/contracts/client/CommanderSnapshot.md</summary>
public sealed class CommanderSnapshotContractTests
{
    private static CommanderSnapshot Sample() => new("Example", 1234567890123,
        [new("gold", "Gold", 3)],
        [new("iron", "Iron", 10, "Raw")],
        [new("7", "sidewinder", "Name", "ID-1", true,
            [new("PowerPlant", "int_powerplant_size2_class1", 1, true, 0.75, 2000),
             new("MainEngines", "int_engine_size2_class1", 0, false, 1, 0, new JsonObject { ["Engineer"] = "Someone", ["Level"] = 3 })])],
        new("elite-journal", new DateTimeOffset(2026, 10, 17, 10, 0, 5, TimeSpan.Zero), new DateTimeOffset(2026, 10, 17, 10, 0, 4, TimeSpan.Zero),
            "4.3.2.0", [new("Journal.01.log", new string('a', 64), 42)], ["warning one"]));

    private const string Golden = """
        {
          "name": "Example",
          "credits": 1234567890123,
          "cargo": [
            {
              "id": "gold",
              "name": "Gold",
              "quantity": 3
            }
          ],
          "materials": [
            {
              "id": "iron",
              "name": "Iron",
              "quantity": 10,
              "category": "Raw"
            }
          ],
          "ships": [
            {
              "id": "7",
              "shipType": "sidewinder",
              "name": "Name",
              "ident": "ID-1",
              "active": true,
              "modules": [
                {
                  "slot": "PowerPlant",
                  "itemId": "int_powerplant_size2_class1",
                  "priority": 1,
                  "enabled": true,
                  "health": 0.75,
                  "value": 2000,
                  "engineering": null
                },
                {
                  "slot": "MainEngines",
                  "itemId": "int_engine_size2_class1",
                  "priority": 0,
                  "enabled": false,
                  "health": 1,
                  "value": 0,
                  "engineering": {
                    "Engineer": "Someone",
                    "Level": 3
                  }
                }
              ]
            }
          ],
          "source": {
            "kind": "elite-journal",
            "exportedAt": "2026-10-17T10:00:05+00:00",
            "lastEventAt": "2026-10-17T10:00:04+00:00",
            "gameVersion": "4.3.2.0",
            "files": [
              {
                "name": "Journal.01.log",
                "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                "length": 42
              }
            ],
            "warnings": [
              "warning one"
            ],
            "completeness": "local-journal-partial"
          }
        }
        """;

    [Fact]
    public void SnapshotGoldenJsonThroughClientJsonOptions()
    {
        var json = JsonSerializer.Serialize(Sample(), ClientJson.Options).Replace("\r\n", "\n");
        Assert.Equal(Golden.Replace("\r\n", "\n"), json);
    }

    [Fact]
    public void SnapshotRoundTripsAndReadsAnyPropertyCasing()
    {
        var back = JsonSerializer.Deserialize<CommanderSnapshot>(Golden, ClientJson.Options)!;
        Assert.Equal("Example", back.Name); Assert.Equal(1234567890123, back.Credits);
        Assert.Equal(new InventoryItem("gold", "Gold", 3), Assert.Single(back.Cargo));
        Assert.Equal(new MaterialItem("iron", "Iron", 10, "Raw"), Assert.Single(back.Materials));
        var ship = Assert.Single(back.Ships);
        Assert.Equal(("7", "sidewinder", "Name", "ID-1", true), (ship.Id, ship.ShipType, ship.Name, ship.Ident, ship.Active));
        Assert.Equal(2, ship.Modules.Count);
        Assert.Null(ship.Modules[0].Engineering); Assert.Equal(0.75, ship.Modules[0].Health);
        Assert.Equal(3, ship.Modules[1].Engineering!["Level"]!.GetValue<int>());
        Assert.Equal(new SourceFile("Journal.01.log", new string('a', 64), 42), Assert.Single(back.Source.Files));
        Assert.Equal("local-journal-partial", back.Source.Completeness);
        Assert.Equal(new DateTimeOffset(2026, 10, 17, 10, 0, 4, TimeSpan.Zero), back.Source.LastEventAt);
        var upper = JsonSerializer.Deserialize<InventoryItem>("""{"ID":"x","NAME":"y","Quantity":"5"}""", ClientJson.Options)!;
        Assert.Equal(new InventoryItem("x", "y", 5), upper);
    }

    [Fact]
    public void OptionsAreWebDefaultsPlusIndentationAndOneSharedInstance()
    {
        var options = ClientJson.Options;
        Assert.Same(options, ClientJson.Options);
        Assert.True(options.WriteIndented); Assert.True(options.PropertyNameCaseInsensitive);
        Assert.Same(JsonNamingPolicy.CamelCase, options.PropertyNamingPolicy);
        Assert.Equal(System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString, options.NumberHandling);
        Assert.Null(options.DictionaryKeyPolicy);
        Assert.Equal(System.Text.Json.Serialization.JsonIgnoreCondition.Never, options.DefaultIgnoreCondition);
    }

    [Fact]
    public void DefaultsNullableMembersAndPositionalOrder()
    {
        var module = new ModuleSnapshot("s", "i", 1, true, 1, 2);
        Assert.Null(module.Engineering);
        var source = new SnapshotSource("k", DateTimeOffset.UnixEpoch, null, null, [], []);
        Assert.Equal("local-journal-partial", source.Completeness); Assert.Null(source.LastEventAt); Assert.Null(source.GameVersion);
        var (name, credits, cargo, materials, ships, snapshotSource) = new CommanderSnapshot("n", 1, [], [], [], source);
        Assert.Equal(("n", 1L), (name, credits)); Assert.Empty(cargo); Assert.Empty(materials); Assert.Empty(ships); Assert.Same(source, snapshotSource);
        var (id, itemName, quantity) = new InventoryItem("a", "b", 3); Assert.Equal(("a", "b", 3L), (id, itemName, quantity));
        var (materialId, materialName, materialQuantity, category) = new MaterialItem("a", "b", 3, "c");
        Assert.Equal(("a", "b", 3L, "c"), (materialId, materialName, materialQuantity, category));
        var (slot, item, priority, enabled, health, value, engineering) = module;
        Assert.Equal(("s", "i", 1, true, 1d, 2L), (slot, item, priority, enabled, health, value)); Assert.Null(engineering);
        var (shipId, type, shipName, ident, active, modules) = new ShipSnapshot("1", "t", "n", "i", false, []);
        Assert.Equal(("1", "t", "n", "i", false), (shipId, type, shipName, ident, active)); Assert.Empty(modules);
        var (fileName, sha, length) = new SourceFile("f", "h", 9); Assert.Equal(("f", "h", 9L), (fileName, sha, length));
        var (kind, exported, last, version, files, warnings, completeness) = source;
        Assert.Equal(("k", DateTimeOffset.UnixEpoch, "local-journal-partial"), (kind, exported, completeness));
        Assert.Null(last); Assert.Null(version); Assert.Empty(files); Assert.Empty(warnings);
        Assert.Equal(new InventoryItem("a", "b", 3), new InventoryItem("a", "b", 3));
    }
}
