using System.Security.Cryptography;
using System.Text.Json;
using DangerouslyOffline.Client;
using Xunit;

namespace DangerouslyOffline.Client.Tests.Contracts;

/// <summary>docs/contracts/client/JournalSnapshotReader.md. Every journal line here is synthetic.</summary>
public sealed class JournalSnapshotReaderContractTests
{
    private const string Login = """{"timestamp":"2026-10-17T10:00:00Z","event":"LoadGame","Commander":"Example","Credits":1000,"Ship":"sidewinder","ShipID":1}""";
    private static string At(int second, string eventName, string members = "")
        => $$"""{"timestamp":"2026-10-17T10:00:{{second:D2}}Z","event":"{{eventName}}"{{(members.Length > 0 ? "," + members : "")}}}""";
    private static string Sha(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

    [Fact]
    public void DefaultDirectoryIsTheSavedGamesJournalFolderOfTheProfile()
        => Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Saved Games", "Frontier Developments", "Elite Dangerous"),
            JournalSnapshotReader.DefaultDirectory);

    [Fact]
    public async Task MissingFolderNetworkPathAndMissingLoginHaveDistinctErrors()
    {
        using var language = AppText.UseLanguage("en-US");
        using var fixture = new ScratchFolder();
        var missing = await Assert.ThrowsAsync<DirectoryNotFoundException>(() => new JournalSnapshotReader().ReadAsync(Path.Combine(fixture.Root, "absent")));
        Assert.Equal(AppText.Get("JournalSnapshotReader.Text024"), missing.Message);
        await Assert.ThrowsAsync<ArgumentException>(() => new JournalSnapshotReader().ReadAsync(@"\\server\share\journals"));
        Assert.Equal(AppText.Get("JournalSnapshotReader.Text027"), (await Assert.ThrowsAsync<InvalidDataException>(fixture.ReadSnapshot)).Message);
        fixture.WriteJournal("01", """{"timestamp":"2026-10-17T10:00:00Z","event":"LoadGame","Commander":"  ","Credits":1,"Ship":"sidewinder","ShipID":1}""");
        fixture.WriteSidecar("Other", """{"timestamp":"2026-10-17T10:00:00Z","event":"LoadGame","Commander":"Example"}""");
        File.WriteAllText(Path.Combine(fixture.Root, "Journal.log"), Login);
        Assert.Equal(AppText.Get("JournalSnapshotReader.Text027"), (await Assert.ThrowsAsync<InvalidDataException>(fixture.ReadSnapshot)).Message);
    }

    [Fact]
    public async Task CancelledTokenStopsTheRead()
    {
        using var fixture = new ScratchFolder(); fixture.WriteJournal("01", Login);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new JournalSnapshotReader().ReadAsync(fixture.Root, new CancellationToken(true)));
    }

    [Fact]
    public async Task SourceListsFilesHashesWarningsAndVersionInADefinedOrder()
    {
        using var language = AppText.UseLanguage("en-US");
        using var fixture = new ScratchFolder();
        fixture.WriteJournal("B", string.Join("\n",
            """{"timestamp":"2026-10-17T10:00:00Z","event":"Fileheader","gameversion":"4.0.0.1"}""",
            """{"timestamp":"2026-10-17T10:00:01Z","event":"LoadGame","Commander":"Example","Credits":10,"Ship":"sidewinder","ShipID":1}"""));
        fixture.WriteJournal("a", string.Join("\r\n",
            """{"timestamp":"2026-10-16T10:00:00Z","event":"Fileheader","gameversion":"3.9.9.9"}""",
            "[1,2]",
            """{"event":"NoTimestamp"}""",
            "   ",
            """{"timestamp":"not a time","event":"X"}""",
            """{"timestamp":20261017,"event":"X"}"""));
        fixture.WriteSidecar("Cargo", """{"timestamp":"2026-10-17T10:00:05Z","event":"Cargo","Inventory":[{"Name":"gold","Count":2}]}""");
        fixture.WriteSidecar("ShipLocker", """{"timestamp":"2026-10-17T10:00:00Z","event":"ShipLocker","Items":[{"Name":"stale","Count":9}]}""");
        fixture.WriteSidecar("Backpack", "[]");
        fixture.WriteSidecar("Outfitting", """{"timestamp":"2026-10-17T10:00:06Z","event":"Outfitting","Items":[]}""");
        fixture.WriteSidecar("Shipyard", "{");
        fixture.WriteSidecar("Market", """{"timestamp":"2026-10-17T10:00:07Z","event":"Cargo","Inventory":[{"Name":"ignoredfile","Count":1}]}""");
        var before = DateTimeOffset.UtcNow;
        var snapshot = await fixture.ReadSnapshot();
        var after = DateTimeOffset.UtcNow;

        Assert.Equal("Example", snapshot.Name); Assert.Equal(10, snapshot.Credits);
        Assert.Equal(new InventoryItem("gold", "gold", 2), Assert.Single(snapshot.Cargo)); Assert.Empty(snapshot.Materials);
        var source = snapshot.Source;
        Assert.Equal("elite-journal", source.Kind); Assert.Equal("local-journal-partial", source.Completeness);
        Assert.InRange(source.ExportedAt, before, after); Assert.Equal(TimeSpan.Zero, source.ExportedAt.Offset);
        Assert.Equal(new DateTimeOffset(2026, 10, 17, 10, 0, 5, TimeSpan.Zero), source.LastEventAt);
        Assert.Equal("4.0.0.1", source.GameVersion);
        string[] names = ["Journal.a.log", "Journal.B.log", "Cargo.json", "ShipLocker.json", "Backpack.json", "Outfitting.json"];
        Assert.Equal(names, source.Files.Select(file => file.Name));
        Assert.All(source.Files, file =>
        {
            var path = Path.Combine(fixture.Root, file.Name);
            Assert.Equal(new FileInfo(path).Length, file.Length); Assert.Equal(Sha(path), file.Sha256);
        });
        Assert.Equal(new[]
        {
            AppText.Format("JournalSnapshotReader.Text025", "Journal.a.log", 2),
            AppText.Format("JournalSnapshotReader.Text025", "Journal.a.log", 3),
            AppText.Format("JournalSnapshotReader.Text025", "Journal.a.log", 5),
            AppText.Format("JournalSnapshotReader.Text025", "Journal.a.log", 6),
            AppText.Format("JournalSnapshotReader.Text029", "ShipLocker.json"),
            AppText.Format("JournalSnapshotReader.Text028", "Backpack.json"),
            AppText.Format("JournalSnapshotReader.Text030", "Outfitting.json"),
            AppText.Format("JournalSnapshotReader.Text031", "Shipyard.json"),
            AppText.Get("JournalSnapshotReader.Text032"),
        }, source.Warnings);
    }

    [Fact]
    public async Task VersionIsAbsentWithoutAFileheaderAndTheDisclaimerIsAlwaysPresent()
    {
        using var language = AppText.UseLanguage("en-US");
        using var fixture = new ScratchFolder(); fixture.WriteJournal("01", Login);
        var source = (await fixture.ReadSnapshot()).Source;
        Assert.Null(source.GameVersion);
        Assert.Equal(new DateTimeOffset(2026, 10, 17, 10, 0, 0, TimeSpan.Zero), source.LastEventAt);
        Assert.Equal(AppText.Get("JournalSnapshotReader.Text032"), Assert.Single(source.Warnings));
    }

    [Fact]
    public async Task EventsReplayInTimestampOrderAcrossFilesWithReadOrderBreakingTies()
    {
        using var fixture = new ScratchFolder();
        fixture.WriteJournal("01", string.Join("\n", Login,
            At(10, "Cargo", """ "Inventory":[{"Name":"silver","Count":1}]"""),
            At(10, "Cargo", """ "Inventory":[{"Name":"copper","Count":2}]""")));
        fixture.WriteJournal("02", string.Join("\n",
            At(5, "Cargo", """ "Inventory":[{"Name":"gold","Count":9}]"""),
            """{"timestamp":"2026-10-17T12:00:11+02:00","event":"Cargo","Inventory":[{"Name":"tin","Count":4}]}""",
            """{"timestamp":"2026-10-17T10:00:12","event":"MarketBuy","Type":"gold","Count":1,"TotalCost":0}"""));
        var snapshot = await fixture.ReadSnapshot();
        Assert.Equal([new InventoryItem("gold", "gold", 1), new InventoryItem("tin", "tin", 4)], snapshot.Cargo);
        Assert.Equal(new DateTimeOffset(2026, 10, 17, 10, 0, 12, TimeSpan.Zero), snapshot.Source.LastEventAt);
    }

    [Fact]
    public async Task OwnershipFollowsCommanderEventsAndIsCaseSensitive()
    {
        using var fixture = new ScratchFolder();
        fixture.WriteJournal("01", string.Join("\n",
            At(1, "Materials", """ "Raw":[{"Name":"orphan","Count":1}]"""),
            At(2, "Commander", """ "Name":"Example" """),
            At(3, "Materials", """ "Raw":[{"Name":"iron","Count":4}]"""),
            At(4, "LoadGame", """ "Commander":"example","Credits":5,"Ship":"eagle","ShipID":2"""),
            At(5, "MaterialCollected", """ "Category":"Raw","Name":"lead","Count":7"""),
            At(6, "LoadGame", """ "Commander":"Example","Credits":77,"Ship":"sidewinder","ShipID":1"""),
            At(7, "LoadGame", """ "Credits":1,"Ship":"hauler","ShipID":3"""),
            At(8, "Commander", """ "Name":"Visitor" """),
            At(9, "MaterialCollected", """ "Category":"Raw","Name":"zinc","Count":9""")));
        var snapshot = await fixture.ReadSnapshot();
        // The newest LoadGame (10:00:07) has no Commander member, so it still belongs to "Example".
        Assert.Equal("Example", snapshot.Name); Assert.Equal(1, snapshot.Credits);
        Assert.Equal(new MaterialItem("iron", "iron", 4, "Raw"), Assert.Single(snapshot.Materials));
        Assert.Equal(["1", "3"], snapshot.Ships.Select(ship => ship.Id));
        Assert.Equal("3", snapshot.Ships.Single(ship => ship.Active).Id);
        Assert.Equal(new DateTimeOffset(2026, 10, 17, 10, 0, 7, TimeSpan.Zero), snapshot.Source.LastEventAt);
    }

    [Fact]
    public async Task NewCommanderClearsEverythingReplayedBefore()
    {
        using var fixture = new ScratchFolder();
        fixture.WriteJournal("01", string.Join("\n", Login,
            At(1, "Cargo", """ "Inventory":[{"Name":"gold","Count":5}]"""),
            At(2, "Materials", """ "Raw":[{"Name":"iron","Count":4}]"""),
            At(3, "NewCommander", """ "Name":"Example" """),
            At(4, "RedeemVoucher", """ "Amount":500"""),
            At(5, "LoadGame", """ "Commander":"Example","Ship":"eagle","ShipID":2"""),
            At(6, "RedeemVoucher", """ "Amount":500""")));
        var snapshot = await fixture.ReadSnapshot();
        // Without a Credits member no balance baseline exists, so later credit events are ignored.
        Assert.Equal(0, snapshot.Credits); Assert.Empty(snapshot.Cargo); Assert.Empty(snapshot.Materials);
        Assert.Equal("eagle", Assert.Single(snapshot.Ships).ShipType);
    }

    [Fact]
    public async Task SymbolsAreNormalisedAndDisplayNamesPreferLocalisedText()
    {
        using var fixture = new ScratchFolder();
        fixture.WriteJournal("01", string.Join("\n", Login,
            At(1, "Cargo", """ "Inventory":[{"Name":" $Silver_Name; ","Name_Localised":"Silver Bars","Count":1},{"Name":"$Gold_NAME;","Count":2},{"Name":"","Count":5},{"Count":5}]"""),
            At(2, "EjectCargo", """ "Type":"SILVER","Count":0"""),
            At(3, "MarketBuy", """ "Type":"gold","Type_Localised":"Gold","Count":1""")));
        var snapshot = await fixture.ReadSnapshot();
        Assert.Equal([new InventoryItem("gold", "Gold", 3), new InventoryItem("silver", "Silver Bars", 1)], snapshot.Cargo);
    }

    [Fact]
    public async Task CargoDeltasApplyOnlyStrictlyAfterTheLastInventorySnapshot()
    {
        using var fixture = new ScratchFolder();
        fixture.WriteJournal("01", string.Join("\n", Login,
            At(1, "CollectCargo", """ "Type":"early","Count":3"""),
            At(2, "Cargo", """ "Inventory":[{"Name":"gold","Count":2}]"""),
            At(2, "CollectCargo", """ "Type":"gold","Count":50"""),
            At(3, "Cargo", """ "Vessel":"Ship","Count":2"""),
            At(4, "CollectCargo", """ "Type":"gold" """),
            At(5, "MarketBuy", """ "Type":"tin","Type_Localised":"Tin","Count":4,"TotalCost":40"""),
            At(6, "MarketSell", """ "Type":"tin","Count":1,"TotalSale":15"""),
            At(7, "EjectCargo", """ "Type":"gold","Count":10"""),
            At(8, "CollectCargo", """ "Type":"zinc","Count":"3" """),
            At(9, "MarketBuy", """ "Type":"lead","Count":2.5"""),
            At(10, "MarketSell", """ "Type":"absent","Count":1""")));
        var snapshot = await fixture.ReadSnapshot();
        Assert.Equal([new InventoryItem("tin", "Tin", 3), new InventoryItem("zinc", "zinc", 1)], snapshot.Cargo);
        Assert.Equal(975, snapshot.Credits);
    }

    public static TheoryData<string, string, long> CreditEvents()
    {
        var data = new TheoryData<string, string, long>();
        void Add(string names, string members, long delta) { foreach (var name in names.Split(' ')) data.Add(name, members, delta); }
        Add("MarketBuy BuyDrones", "\"TotalCost\":10", -10);
        Add("MarketSell SellDrones", "\"TotalSale\":10", 10);
        Add("ModuleBuy", "\"BuyPrice\":30,\"SellPrice\":10", -20);
        Add("ModuleSell ModuleSellRemote", "\"SellPrice\":10", 10);
        Add("ShipyardBuy", "\"ShipPrice\":30,\"SellPrice\":10", -20);
        Add("ShipyardSell SellShipOnRebuy", "\"ShipPrice\":10", 10);
        Add("BuySuit BuyWeapon BuyMicroResources", "\"Price\":10", -10);
        Add("SellSuit SellWeapon SellMicroResources", "\"Price\":10", 10);
        Add("MissionCompleted", "\"Reward\":30,\"Donated\":10", 20);
        Add("RedeemVoucher", "\"Amount\":10", 10);
        Add("PayFines PayBounties PayLegacyFines", "\"Amount\":10", -10);
        Add("SellExplorationData MultiSellExplorationData", "\"TotalEarnings\":10", 10);
        Add("Resurrect Repair RepairAll RefuelAll RefuelPartial BuyAmmo BuyTradeData BuyExplorationData FetchRemoteModule ModuleStore ModuleRetrieve "
            + "MassModuleStore ShipyardTransfer RestockVehicle BookTaxi BookDropship", "\"Cost\":10", -10);
        Add("CancelTaxi CancelDropship", "\"Refund\":10", 10);
        Add("Bounty Died CommunityGoalReward marketbuy", "\"Reward\":10,\"Cost\":10,\"Amount\":10,\"TotalCost\":10", 0);
        Add("RedeemVoucher", "\"Amount\":\"10\"", 0);
        Add("RedeemVoucher", "\"Amount\":10.5", 0);
        Add("RedeemVoucher", "\"amount\":10", 0);
        Add("MissionCompleted", "\"Reward\":30", 30);
        return data;
    }

    [Theory]
    [MemberData(nameof(CreditEvents))]
    public async Task CreditEventsApplyTheirDocumentedAmountMembers(string eventName, string members, long delta)
    {
        using var fixture = new ScratchFolder(); fixture.WriteJournal("01", Login + "\n" + At(1, eventName, members));
        Assert.Equal(1000 + delta, (await fixture.ReadSnapshot()).Credits);
    }

    [Fact]
    public async Task LoadGameResetsTheBalanceAndOverflowIsReportedOnce()
    {
        using var language = AppText.UseLanguage("en-US");
        using var fixture = new ScratchFolder();
        fixture.WriteJournal("01", string.Join("\n", Login,
            At(1, "RedeemVoucher", """ "Amount":5"""),
            At(2, "LoadGame", """ "Commander":"Example","Credits":9223372036854775807,"Ship":"sidewinder","ShipID":1"""),
            At(3, "RedeemVoucher", """ "Amount":1"""),
            At(4, "RedeemVoucher", """ "Amount":2"""),
            At(5, "PayFines", """ "Amount":7""")));
        var snapshot = await fixture.ReadSnapshot();
        Assert.Equal(long.MaxValue - 7, snapshot.Credits);
        Assert.Equal([AppText.Get("JournalSnapshotReader.Text033"), AppText.Get("JournalSnapshotReader.Text032")], snapshot.Source.Warnings);
    }

    [Fact]
    public async Task ShipLifecycleEventsMaintainTheOwnedList()
    {
        using var fixture = new ScratchFolder();
        fixture.WriteJournal("01", string.Join("\n", Login,
            At(1, "ShipyardBuy", """ "ShipType":"cobramkiii","ShipPrice":0,"SellShipID":1"""),
            At(2, "ShipyardNew", """ "ShipType":"$CobraMkIII_Name;","NewShipID":5"""),
            At(3, "ShipyardSwap", """ "ShipType":"asp","ShipID":6"""),
            At(4, "SetUserShipName", """ "Ship":"asp","ShipID":6,"UserShipName":"Wanderer","UserShipId":"AS-01" """),
            At(5, "ShipyardSwap", """ "ShipType":"eagle","ShipID":8"""),
            At(6, "ShipyardSwap", """ "ShipType":"asp","ShipID":6"""),
            At(7, "SellShipOnRebuy", """ "SellShipID":6,"ShipPrice":0"""),
            At(8, "SellShipOnRebuy", """ "SellShipId":8,"ShipPrice":0"""),
            At(9, "ShipyardNew", """ "ShipType":"hauler","NewShipID":11"""),
            At(10, "ShipyardSwap", """ "ShipType":"asp","ShipID":6"""),
            At(11, "ShipyardSell", """ "ShipType":"hauler","SellShipID":11,"ShipPrice":0""")));
        var before = await fixture.ReadSnapshot();
        Assert.Equal([("5", "cobramkiii", "", "", false), ("6", "asp", "Wanderer", "AS-01", true)],
            before.Ships.Select(ship => (ship.Id, ship.ShipType, ship.Name, ship.Ident, ship.Active)));

        fixture.WriteJournal("02", At(20, "StoredShips", """ "ShipsHere":[{"ShipID":9,"ShipType":"python","Name":"Stored"},{"ShipID":12,"ShipType":"testbuggy"},{"ShipID":13,"ShipType":"unknown"},{"ShipType":"noid"}],"ShipsRemote":[{"ShipID":"10","ShipType":"Vulture"}]"""));
        var after = await fixture.ReadSnapshot();
        Assert.Equal([("10", "vulture", "", "", false), ("6", "asp", "Wanderer", "AS-01", true), ("9", "python", "Stored", "", false)],
            after.Ships.Select(ship => (ship.Id, ship.ShipType, ship.Name, ship.Ident, ship.Active)));
    }

    [Fact]
    public async Task ModuleEventsEditTheLoadoutOfTheNamedShip()
    {
        using var fixture = new ScratchFolder();
        const string ship = "\"Ship\":\"sidewinder\",\"ShipID\":1";
        fixture.WriteJournal("01", string.Join("\n", Login,
            At(1, "Loadout", ship + ""","ShipName":"Name","ShipIdent":"ID","Modules":[{"Slot":"Slot01","Item":"$Int_A_Name;","Priority":2,"On":false,"Health":0.5,"Value":100},{"Slot":"Slot02","Item":"int_b"},{"Slot":"","Item":"x"},{"Slot":"Slot03","Item":""},{"Slot":"Slot04","Item":"null"},{"Slot":"Slot08","Item":"int_h","Priority":"2","On":"no","Health":"0.1","Value":1.5}]"""),
            At(2, "ModuleBuy", ship + ""","Slot":"Slot05","BuyItem":"Int_C","BuyPrice":50"""),
            At(3, "ModuleSell", ship + ""","Slot":"Slot02","SellPrice":5"""),
            At(4, "ModuleStore", ship + ""","Slot":"Slot01","ReplacementItem":"int_d" """),
            At(5, "ModuleRetrieve", ship + ""","Slot":"Slot06","RetrievedItem":"int_e" """),
            At(6, "ModuleSwap", ship + ""","FromSlot":"Slot05","ToSlot":"Slot07" """),
            At(7, "MassModuleStore", ship + ""","Items":[{"Slot":"Slot06"},{"Slot":"Nowhere"}]"""),
            At(8, "ModuleSell", ship + ""","Slot":"SLOT01","SellPrice":0"""),
            At(9, "ModuleBuy", """ "Ship":"eagle","ShipID":2,"Slot":"Slot01","BuyItem":"int_z","BuyPrice":0""")));
        var snapshot = await fixture.ReadSnapshot();
        Assert.Equal(1000 - 50 + 5, snapshot.Credits);
        var active = snapshot.Ships.Single(item => item.Active);
        Assert.Equal(("1", "Name", "ID"), (active.Id, active.Name, active.Ident));
        Assert.Equal([new ModuleSnapshot("Slot07", "int_c", 0, true, 1, 50), new ModuleSnapshot("Slot08", "int_h", 0, true, 1, 0)], active.Modules);
        // A module event naming another ship creates that ship without making it active.
        var other = snapshot.Ships.Single(item => !item.Active);
        Assert.Equal(("2", "eagle"), (other.Id, other.ShipType));
        Assert.Equal(new ModuleSnapshot("Slot01", "int_z", 0, true, 1, 0), Assert.Single(other.Modules));
    }

    [Fact]
    public async Task LoadoutReplacesModulesAndKeepsOnlyWhitelistedEngineeringMembers()
    {
        using var fixture = new ScratchFolder();
        const string ship = "\"Ship\":\"sidewinder\",\"ShipID\":1";
        fixture.WriteJournal("01", string.Join("\n", Login,
            At(1, "Loadout", ship + ""","Modules":[{"Slot":"Old","Item":"gone"}]"""),
            At(2, "Loadout", ship + ""","Modules":[{"Slot":"B","Item":"plain","Engineering":{"Engineer":{"x":1},"Level":null,"Secret":"s","Modifiers":"none"}},{"Slot":"C","Item":"odd","Engineering":"text"},{"Slot":"A","Item":"tuned","Engineering":{"Modifiers":[7,{"Hidden":1,"LessIsGood":0,"OriginalValue":1,"ValueStr":"s","Value":1.5,"Label":"L"},{}],"Secret":"s","ExperimentalEffect_Localised":"FX","ExperimentalEffect":"fx","Quality":0.5,"Level":5,"BlueprintName":"B","BlueprintID":2,"EngineerID":1,"Engineer":"E"}}]"""),
            At(3, "EngineerCraft", """ "Slot":"A","Module":"$Tuned_Name;","Level":6,"ApplyExperimentalEffect":"fx2","Secret":"s" """),
            At(4, "EngineerCraft", """ "Slot":"B","Module":"other","Level":9"""),
            At(5, "EngineerCraft", """ "Slot":"C","Module":"odd","Level":2,"Engineer":"New" """)));
        var modules = (await fixture.ReadSnapshot()).Ships.Single().Modules;
        Assert.Equal(["A", "B", "C"], modules.Select(module => module.Slot));
        Assert.Equal("""{"Engineer":"E","EngineerID":1,"BlueprintID":2,"BlueprintName":"B","Level":6,"Quality":0.5,"ExperimentalEffect":"fx2","ExperimentalEffect_Localised":"FX","Modifiers":[{"Label":"L","Value":1.5,"ValueStr":"s","OriginalValue":1,"LessIsGood":0},{}]}""",
            modules[0].Engineering!.ToJsonString());
        Assert.Null(modules[1].Engineering);
        Assert.Equal("""{"Engineer":"New","Level":2}""", modules[2].Engineering!.ToJsonString());
    }

    [Fact]
    public async Task MaterialsAreKeyedByCategoryAndSortedByCategoryThenId()
    {
        using var fixture = new ScratchFolder();
        fixture.WriteJournal("01", string.Join("\n", Login,
            At(1, "Materials", """ "Raw":[{"Name":"zinc","Count":2},{"Name":"iron","Name_Localised":"Iron","Count":10}],"Encoded":[{"Name":"scandata","Count":1}]"""),
            At(2, "MaterialCollected", """ "Name":"mystery","Count":2"""),
            At(3, "MaterialCollected", """ "Category":"Manufactured","Name":"$Steel_Name;","Count":1"""),
            At(4, "MaterialDiscarded", """ "Category":"Raw","Name":"zinc","Count":5"""),
            At(5, "MaterialDiscarded", """ "Category":"Raw","Name":"iron","Count":1"""),
            At(6, "Synthesis", """ "Materials":[{"Name":"iron","Count":3},{"Name":"notheld","Count":1}]"""),
            At(7, "MaterialTrade", """ "Paid":{"Material":"scandata","Category":"Encoded","Quantity":1},"Received":{"Material":"newdata","Material_Localised":"New Data","Category":"Encoded","Quantity":3}"""),
            At(8, "Backpack", """ "Items":[{"Name":"tool","Count":1}],"Data":[{"Name":"file","Count":2}]"""),
            At(9, "ShipLocker", """ "Consumables":[{"Name":"medkit","Count":3}]"""),
            At(10, "Materials", """ "Encoded":[]""")));
        var snapshot = await fixture.ReadSnapshot();
        Assert.Equal(
        [
            new MaterialItem("file", "file", 2, "Backpack.Data"), new MaterialItem("tool", "tool", 1, "Backpack.Items"),
            new MaterialItem("steel", "$Steel_Name;", 1, "Manufactured"), new MaterialItem("iron", "Iron", 6, "Raw"),
            new MaterialItem("medkit", "medkit", 3, "ShipLocker.Consumables"), new MaterialItem("mystery", "mystery", 2, "Unknown"),
        ], snapshot.Materials);
    }

    [Fact]
    public async Task SidecarAtTheLoginInstantIsCurrentAndModulesInfoOnlyAdjustsPriority()
    {
        using var fixture = new ScratchFolder();
        fixture.WriteJournal("01", string.Join("\n", Login,
            At(1, "Loadout", """ "Ship":"sidewinder","ShipID":1,"Modules":[{"Slot":"A","Item":"int_a","Priority":1},{"Slot":"B","Item":"int_b","Priority":1}]""")));
        fixture.WriteSidecar("Cargo", """{"timestamp":"2026-10-17T10:00:00Z","event":"Cargo","Inventory":[{"Name":"gold","Count":2}]}""");
        fixture.WriteSidecar("ModulesInfo", """{"timestamp":"2026-10-17T10:00:01Z","event":"ModuleInfo","Modules":[{"Slot":"a","Item":"$Int_A_Name;","Priority":3},{"Slot":"B","Item":"different","Priority":4},{"Slot":"C","Item":"int_c","Priority":0}]}""");
        fixture.WriteSidecar("Backpack", """{"timestamp":"2026-10-17T10:00:02Z","event":"Backpack","Items":[{"Name":"tool","Count":1}]}""");
        var snapshot = await fixture.ReadSnapshot();
        Assert.Equal(["gold"], snapshot.Cargo.Select(item => item.Id));
        Assert.Equal([("A", 3), ("B", 1)], snapshot.Ships.Single().Modules.Select(module => (module.Slot, module.Priority)));
        Assert.Equal(new MaterialItem("tool", "tool", 1, "Backpack.Items"), Assert.Single(snapshot.Materials));
        Assert.Equal(["Journal.01.log", "Cargo.json", "Backpack.json", "ModulesInfo.json"], snapshot.Source.Files.Select(file => file.Name));
    }

    [Fact]
    public async Task LoadoutMembersAreReadAsGivenASwapExchangesTwoModulesAndModulesInfoChangesOnlyThePriority()
    {
        using var fixture = new ScratchFolder();
        const string ship = "\"Ship\":\"Sidewinder\",\"ShipID\":1";
        fixture.WriteJournal("01", string.Join("\n", Login,
            At(1, "Loadout", ship + ""","ShipName":"Kestrel","ShipIdent":"KS-7","Modules":[{"Slot":"Thrusters","Item":"int_engine_x","Priority":3,"On":false,"Health":0.625,"Value":4200},{"Slot":"Plant","Item":"int_plant_y"}]"""),
            At(2, "ModuleSwap", ship + ""","FromSlot":"Thrusters","ToSlot":"Plant" """)));
        fixture.WriteSidecar("ModulesInfo", """{"timestamp":"2026-10-17T10:00:03Z","event":"ModuleInfo","Modules":[{"Slot":"Plant","Item":"int_engine_x","Priority":4},{"Slot":"Spare","Item":"int_unowned","Priority":1}]}""");
        var owned = Assert.Single((await fixture.ReadSnapshot()).Ships);
        Assert.Equal(("1", "sidewinder", "Kestrel", "KS-7", true), (owned.Id, owned.ShipType, owned.Name, owned.Ident, owned.Active));
        // The module that came from "Thrusters" keeps everything the loadout said about it, except the priority.
        Assert.Equal([new ModuleSnapshot("Plant", "int_engine_x", 4, false, 0.625, 4200), new ModuleSnapshot("Thrusters", "int_plant_y", 0, true, 1, 0)], owned.Modules);
    }

    [Fact]
    public async Task EngineerCraftSpendsItsIngredientsAndOverwritesWhatItNamesAndATradeMayCrossCategories()
    {
        using var fixture = new ScratchFolder();
        const string ship = "\"Ship\":\"sidewinder\",\"ShipID\":1";
        fixture.WriteJournal("01", string.Join("\n", Login,
            At(1, "Materials", """ "Raw":[{"Name":"nickel","Count":8}],"Manufactured":[{"Name":"heatvanes","Count":2}],"Encoded":[{"Name":"shieldscans","Count":6}]"""),
            At(2, "Loadout", ship + ""","Modules":[{"Slot":"Drive","Item":"int_drive","Engineering":{"Engineer":"E","BlueprintName":"Drive_Long","Level":2,"Quality":0.5,"ExperimentalEffect":"fx_keep","Modifiers":[{"Label":"Range","Value":10.5,"OriginalValue":9,"LessIsGood":0}]}}]"""),
            At(3, "MaterialTrade", """ "Paid":{"Material":"nickel","Category":"Raw","Quantity":3},"Received":{"Material":"heatvanes","Category":"Manufactured","Quantity":4}"""),
            At(4, "EngineerCraft", """ "Slot":"Drive","Module":"int_drive","Level":3,"Quality":0.25,"Ingredients":[{"Name":"nickel","Count":2},{"Name":"shieldscans","Count":5},{"Name":"absent","Count":1}],"Modifiers":[{"Label":"Range","Value":12.25,"OriginalValue":9,"LessIsGood":0}]""")));
        var snapshot = await fixture.ReadSnapshot();
        Assert.Equal(
        [
            new MaterialItem("shieldscans", "shieldscans", 1, "Encoded"), new MaterialItem("heatvanes", "heatvanes", 6, "Manufactured"),
            new MaterialItem("nickel", "nickel", 3, "Raw"),
        ], snapshot.Materials);
        Assert.Equal("""{"Engineer":"E","BlueprintName":"Drive_Long","Level":3,"Quality":0.25,"ExperimentalEffect":"fx_keep","Modifiers":[{"Label":"Range","Value":12.25,"OriginalValue":9,"LessIsGood":0}]}""",
            snapshot.Ships.Single().Modules.Single().Engineering!.ToJsonString());
    }

    [Fact]
    public async Task ACargoSidecarReplacesTheJournalCargoAndSortsAfterAJournalLineOfTheSameInstant()
    {
        using var fixture = new ScratchFolder();
        fixture.WriteJournal("01", string.Join("\n", Login,
            At(1, "Cargo", """ "Inventory":[{"Name":"gold","Count":6}]"""),
            At(2, "Cargo", """ "Inventory":[{"Name":"gold","Count":7}]"""),
            At(3, "Cargo", """ "Vessel":"Ship","Count":1"""),
            At(4, "CollectCargo", """ "Type":"relic" """)));
        // Same instant as the second journal inventory: the sidecar is replayed after it and therefore wins.
        fixture.WriteSidecar("Cargo", """{"timestamp":"2026-10-17T10:00:02Z","event":"Cargo","Inventory":[{"Name":"relic","Name_Localised":"Old Relic","Count":1}]}""");
        Assert.Equal(new InventoryItem("relic", "Old Relic", 2), Assert.Single((await fixture.ReadSnapshot()).Cargo));
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("zh-CN")]
    public async Task ACutOffJournalLineAndAnUnreadableSidecarAreReportedInTheLanguageInEffectAndTheRestIsKept(string language)
    {
        using var scope = AppText.UseLanguage(language);
        using var fixture = new ScratchFolder();
        fixture.WriteJournal("01", Login);
        fixture.WriteJournal("02", At(1, "Materials", """ "Raw":[{"Name":"iron","Count":3}]""") + "\n" + """{"timestamp":"2026-10-17T10:00:02Z","event":"Mat""" + "\n");
        fixture.WriteSidecar("Cargo", """{"timestamp":""");
        var snapshot = await fixture.ReadSnapshot();
        Assert.Equal(new MaterialItem("iron", "iron", 3, "Raw"), Assert.Single(snapshot.Materials));
        Assert.Empty(snapshot.Cargo);
        var texts = AppText.Catalog(language);
        Assert.Equal(new[]
        {
            string.Format(texts["JournalSnapshotReader.Text026"], "Journal.02.log", 2),
            string.Format(texts["JournalSnapshotReader.Text031"], "Cargo.json"),
            texts["JournalSnapshotReader.Text032"],
        }, snapshot.Source.Warnings);
        // The sidecar that could not be parsed is not evidence; the journals are, cut-off line included.
        Assert.Equal(["Journal.01.log", "Journal.02.log"], snapshot.Source.Files.Select(file => file.Name));
        Assert.All(snapshot.Source.Files, file => Assert.Equal(Sha(Path.Combine(fixture.Root, file.Name)), file.Sha256));
    }

    [Fact]
    public async Task ShopCataloguesAddNeitherShipsNorModules()
    {
        using var scope = AppText.UseLanguage("en-US");
        using var fixture = new ScratchFolder(); fixture.WriteJournal("01", Login);
        fixture.WriteSidecar("Outfitting", """{"timestamp":"2026-10-17T10:00:04Z","event":"Outfitting","Items":[{"id":1,"Name":"int_shieldgenerator_size6_class3","BuyPrice":5}]}""");
        fixture.WriteSidecar("Shipyard", """{"timestamp":"2026-10-17T10:00:05Z","event":"Shipyard","PriceList":[{"id":2,"ShipType":"python","ShipPrice":7}]}""");
        var snapshot = await fixture.ReadSnapshot();
        var owned = Assert.Single(snapshot.Ships);
        Assert.Equal("sidewinder", owned.ShipType); Assert.Empty(owned.Modules);
        Assert.Equal(1000, snapshot.Credits); Assert.Empty(snapshot.Cargo);
        Assert.Equal(new[]
        {
            AppText.Format("JournalSnapshotReader.Text030", "Outfitting.json"), AppText.Format("JournalSnapshotReader.Text030", "Shipyard.json"),
            AppText.Get("JournalSnapshotReader.Text032"),
        }, snapshot.Source.Warnings);
        // A file that parsed is listed as evidence even though nothing is taken from it.
        Assert.Equal(["Journal.01.log", "Outfitting.json", "Shipyard.json"], snapshot.Source.Files.Select(file => file.Name));
    }

    [Fact]
    public async Task OnlyTheMembersTheRulesNameReachTheSerializedSnapshot()
    {
        using var fixture = new ScratchFolder();
        fixture.WriteJournal("01", string.Join("\n",
            """{"timestamp":"2026-10-17T10:00:00Z","event":"LoadGame","Commander":"Example","FID":"HIDDEN-1","SessionToken":"HIDDEN-2","Credits":1000,"Ship":"sidewinder","ShipID":1}""",
            At(1, "ReceiveText", """ "From":"HIDDEN-3","Message":"HIDDEN-4","Channel":"HIDDEN-5" """),
            At(2, "Loadout", """ "Ship":"sidewinder","ShipID":1,"HullValue":"HIDDEN-6","Modules":[{"Slot":"A","Item":"int_a","Owner":"HIDDEN-7","Engineering":{"Level":1,"Notes":"HIDDEN-8","Modifiers":[{"Label":"L","Author":"HIDDEN-9"}]}}]"""),
            At(3, "Cargo", """ "Inventory":[{"Name":"gold","Count":1,"Seller":"HIDDEN-10"}]"""),
            At(4, "Materials", """ "Raw":[{"Name":"iron","Count":1,"Source":"HIDDEN-11"}]""")));
        var snapshot = await fixture.ReadSnapshot();
        var json = JsonSerializer.Serialize(snapshot, ClientJson.Options);
        // The snapshot was read in full ...
        Assert.Equal("""{"Level":1,"Modifiers":[{"Label":"L"}]}""", snapshot.Ships.Single().Modules.Single().Engineering!.ToJsonString());
        Assert.Single(snapshot.Cargo); Assert.Single(snapshot.Materials);
        // ... and nothing beyond the listed members came along: no other member, no other event, no folder name.
        foreach (var absent in new[] { "HIDDEN", "FID", "SessionToken", "ReceiveText", "HullValue", "Owner", "Notes", "Author", "Seller", Path.GetFileName(fixture.Root) })
            Assert.DoesNotContain(absent, json, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("combat_multicrew_srv_01", false, false)]
    [InlineData("TestBuggy", false, false)]
    [InlineData("flightsuit", false, false)]
    [InlineData("tacticalsuit_class1", false, false)]
    [InlineData("independent_fighter", false, false)]
    [InlineData("adder_taxi", false, false)]
    [InlineData("unknown", false, false)]
    [InlineData("vulture", true, false)]
    [InlineData("vulture", false, true)]
    public async Task ALoginInAVehicleASuitOrATaxiAddsNoShipAndLeavesTheActiveOne(string type, bool taxi, bool owned)
    {
        using var fixture = new ScratchFolder();
        fixture.WriteJournal("01", string.Join("\n", Login,
            At(1, "LoadGame", $""" "Commander":"Example","Credits":900,"Ship":"{type}","ShipID":9,"Taxi":{(taxi ? "true" : "false")}""")));
        var snapshot = await fixture.ReadSnapshot();
        Assert.Equal(900, snapshot.Credits);
        Assert.Equal(owned ? ["1", "9"] : new[] { "1" }, snapshot.Ships.Select(item => item.Id));
        Assert.Equal(owned ? "9" : "1", snapshot.Ships.Single(item => item.Active).Id);
    }

    [Fact]
    public async Task ArrayElementsThatAreNotObjectsAreSkipped()
    {
        using var fixture = new ScratchFolder();
        fixture.WriteJournal("01", string.Join("\n", Login,
            At(1, "Loadout", """ "Ship":"sidewinder","ShipID":1,"Modules":[7,"text",null,[1],true,{"Slot":"A","Item":"int_a"}]"""),
            At(2, "Materials", """ "Raw":[true,"text",null,{"Name":"iron","Count":2}]"""),
            At(3, "Cargo", """ "Inventory":[5,null,{"Name":"gold","Count":1}]""")));
        var snapshot = await fixture.ReadSnapshot();
        Assert.Equal(new ModuleSnapshot("A", "int_a", 0, true, 1, 0), Assert.Single(snapshot.Ships.Single().Modules));
        Assert.Equal(new MaterialItem("iron", "iron", 2, "Raw"), Assert.Single(snapshot.Materials));
        Assert.Equal(new InventoryItem("gold", "gold", 1), Assert.Single(snapshot.Cargo));
    }
}
