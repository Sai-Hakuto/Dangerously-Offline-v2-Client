using System.Text.Json;

namespace DangerouslyOffline.Launcher;

public sealed record LaunchProfile
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DangerouslyOffline.OnlineClient.RemoteSoloProfile? RemoteSolo { get; init; }
    public string Name { get; init; } = "Offline";
    public string BuildDirectory { get; init; } = "";
    public string Workspace { get; init; } = "";
    public string Account { get; init; } = "";
    public string GameExecutable { get; init; } = "";
    public string EconomyPack { get; init; } = "";
    public string ReferencePrices { get; init; } = "";
    public string EngineeringRecipes { get; init; } = "";
    public string PinnedStarsystems { get; init; } = "";
    /// <summary>Optional private Powerplay digest pack directory (EDO_POWERPLAY_PACK); "" serves the empty digests.</summary>
    public string PowerplayPack { get; init; } = "";
    /// <summary>Optional private module catalogue file (EDO_MODULE_CATALOGUE, edo-module-catalogue/1); "" keeps the server's fallbacks
    /// (stored loads only, rearm free).</summary>
    public string ModuleCatalogue { get; init; } = "";
    /// <summary>Optional private RPC67 post-generation override pack directory (EDO_POSTGEN_OVERRIDES, edo-postgen-overrides/1);
    /// "" answers the empty override list for every system (colony stations then stay absent).</summary>
    public string PostGenerationOverrides { get; init; } = "";
    /// <summary>Optional private captured RPC18 marker overlay file (EDO_SYSTEM_POI_OVERLAY, edo-system-poi/1); "" uses the marker rules only.</summary>
    public string SystemPoiOverlay { get; init; } = "";
    /// <summary>Optional private scenario recorded-start template file (EDO_SCENARIO_TEMPLATES, edo-scenario-templates/1); "" sends the opener only.</summary>
    public string ScenarioTemplates { get; init; } = "";
    /// <summary>Optional war/civil war override file (EDO_CONFLICT_OVERRIDES, edo-conflict-overrides/1); "" uses the economy pack's faction states only.</summary>
    public string ConflictOverrides { get; init; } = "";
    public string EngineerAccess { get; init; } = "simplified";
    public int EngineerRank { get; init; } = 5;
    public int EngineerInviteQuantity { get; init; } = 3;
    /// <summary>Engineer coin prices (EDO_ENGINEER_PRICING): "coins" debits the commander's merc coin balance (default); "credits" converts
    /// one coin to 1,000,000 credits (X-157).</summary>
    public string EngineerPricing { get; init; } = "coins";
    /// <summary>Merc coins per successful pirate-kill mission turn-in (EDO_MERC_COINS_PER_PIRATE_MISSION, 0..1000; 0 = no award).</summary>
    public int MercCoinsPerPirateMission { get; init; } = 3;
    public const int MaximumMercCoinsPerMission = 1000;
    public bool Telemetry { get; init; }
    /// <summary>The original game's journals folder of this player (<see cref="PilotSaves"/>), when it is not the default one; null = the Windows
    /// "Saved Games" known folder + Frontier Developments\Elite Dangerous. Never in profiles.json (older launchers reject unknown profile
    /// fields) and never taken from the sidecar API's profile body: it lives in launcher-state.json (<see cref="LauncherStateFile.PilotSaveFolders"/>)
    /// and <see cref="ProfileRepository"/> fills it in when it hands a profile out.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? PilotSaveFolder { get; init; }
    /// <summary>The server's active mod set this launch mounted (docs/mods/SERVER-MODS-S1.md): its <c>gameplaySetId</c>, handed to the bootstrapper
    /// (<see cref="DangerouslyOffline.OnlineClient.RemoteSoloLogin.ModSetId"/>) for the connect call. Set by the launcher host for one start only;
    /// never stored and never taken from the sidecar API's profile body.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? ServerModSetId { get; init; }
    /// <summary>Original game before Play selected a modded installation. Never saved or accepted from profile JSON.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? SettingsSourceExecutable { get; init; }
    /// <summary>Game interface language as a launcher culture code (GameLanguage.Values); "" keeps the game's default.</summary>
    public string GameLanguage { get; init; } = "";
    /// <summary>Optional EDO_LOG_PACKETS value: "full" logs every per-packet runtime event; "" aggregates them into 10 s summaries.</summary>
    public string PacketLogging { get; init; } = "";
    /// <summary>Optional test policy (EDO_TECHBROKER_PRICE_CREDITS, 1..1,000,000,000): technology broker unlocks cost this many credits
    /// instead of materials. Null (default) leaves the variable unset: the broker keeps its material prices. See TEST-CHEATS.md.</summary>
    public long? TechBrokerPriceCredits { get; init; }
    public const long MaximumTechBrokerPriceCredits = 1_000_000_000;
    /// <summary>Optional settings without a dedicated profile field (name to value). The launcher strips every inherited EDO_* variable, so these reach the game only through the
    /// profile. The launcher does not know gameplay names: it hands on any well-formed name with a bounded printable value, and the build's own registry decides what reaches the
    /// game (docs/REMOTE-SOLO-CUTOVER.md "Adding a server setting"). A remote-solo profile hands on client hooks only, gameplay is the server's. Anything else stays in the
    /// profile and is ignored with a log line (<see cref="IgnoredTestOptIns"/>); it never affects the other entries.</summary>
    public IReadOnlyDictionary<string, string>? TestOptIns { get; init; }
    /// <summary>Members of a saved profile this launcher does not know: a newer build wrote them before the player went back to this one
    /// (docs/release/TEST-CHANNEL-SPEC.md). Kept and written back unchanged, never used, never shown to the window and never taken from it
    /// (<see cref="ProfileRepository.Update(string, LaunchProfile)"/> carries them over an edit).</summary>
    [System.Text.Json.Serialization.JsonExtensionData]
    public Dictionary<string, JsonElement>? NewerMembers { get; init; }
    public const int MaximumTestOptIns = 128;
    public const int MaximumTestOptInLength = 256;
    public const int MaximumMissionOptInLength = 512;
    /// <summary>A ';'-separated list of pack files (docs/CUSTOM-ENGINEERING.md section 4): the bound verify_staged_server.py applies to a setting.</summary>
    public const int MaximumEngineeringPackOptInLength = 4096;

    /// <summary>The entries that will not be passed on, as "name: reason", for the launch log.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<string> IgnoredTestOptIns => ClassifiedTestOptIns().Where(row => row.Reason is not null).Select(row => Printable(row.Name) + ": " + row.Reason).ToArray();

    private IEnumerable<(string Name, string Value, string? Reason)> ClassifiedTestOptIns()
    {
        if (TestOptIns is null) yield break;
        var dedicated = DedicatedEnvironment();
        var accepted = 0;
        foreach (var (name, value) in TestOptIns)
        {
            var reason = !DangerouslyOffline.Client.OfflineLaunchEnvironment.WellFormedName(name) ? "not an EDO_* setting name"
                : dedicated.ContainsKey(name) || name == "EDO_TECHBROKER_PRICE_CREDITS" ? "set by its own profile field"
                : value is null || value.Length > (name == "EDO_MISSION_OPTIN" ? MaximumMissionOptInLength : name == "EDO_ENGINEERING_PACK" ? MaximumEngineeringPackOptInLength : MaximumTestOptInLength) || !value.All(c => c is >= ' ' and <= '~') ? "invalid value"
                : RemoteSolo is not null && !DangerouslyOffline.Client.OfflineLaunchEnvironment.RemoteClientSetting(name) ? "gameplay settings live on the server"
                : ++accepted > MaximumTestOptIns ? "too many settings"
                : null;
            yield return (name, value!, reason);
        }
    }
    private static string Printable(string name) => new(name.Take(64).Select(c => c is >= ' ' and <= '~' ? c : '?').ToArray());

    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyDictionary<string, string> Environment => WithTestPolicy(DedicatedEnvironment());
    private Dictionary<string, string> DedicatedEnvironment() => new()
    {
        ["EDO_ECONOMY_PACK"] = EconomyPack, ["EDO_REFERENCE_PRICES"] = ReferencePrices,
        ["EDO_ENGINEERING_RECIPES"] = EngineeringRecipes, ["EDO_PINNED_STARSYSTEMS"] = PinnedStarsystems, ["EDO_POWERPLAY_PACK"] = PowerplayPack,
        ["EDO_MODULE_CATALOGUE"] = ModuleCatalogue, ["EDO_POSTGEN_OVERRIDES"] = PostGenerationOverrides, ["EDO_SYSTEM_POI_OVERLAY"] = SystemPoiOverlay,
        ["EDO_SCENARIO_TEMPLATES"] = ScenarioTemplates, ["EDO_CONFLICT_OVERRIDES"] = ConflictOverrides,
        ["EDO_ENGINEER_ACCESS"] = EngineerAccess, ["EDO_ENGINEER_OPEN_RANK"] = EngineerRank.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["EDO_ENGINEER_INVITE_QTY"] = EngineerInviteQuantity.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["EDO_ENGINEER_PRICING"] = EngineerPricing,
        ["EDO_MERC_COINS_PER_PIRATE_MISSION"] = MercCoinsPerPirateMission.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["EDO_LOG_PACKETS"] = PacketLogging
    };
    private Dictionary<string, string> WithTestPolicy(Dictionary<string, string> values)
    {
        if (TechBrokerPriceCredits is { } price) values["EDO_TECHBROKER_PRICE_CREDITS"] = price.ToString(System.Globalization.CultureInfo.InvariantCulture);
        foreach (var (name, value, reason) in ClassifiedTestOptIns()) if (reason is null) values[name] = value;
        return values;
    }
}

public static class ProfileStore
{
    // Disallow still guards the nested blocks (a password can never hide in remoteSolo); the profile itself keeps newer members.
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true, UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow };
    public static JsonSerializerOptions Options => Json;
    public static LaunchProfile[] Load(string path)
    {
        if (!File.Exists(path)) return [];
        if (new FileInfo(path).Length > 256 * 1024) throw new InvalidDataException("Profile list exceeds its size limit.");
        var profiles = JsonSerializer.Deserialize<LaunchProfile[]>(File.ReadAllBytes(path), Json) ?? throw new InvalidDataException("Profile list is empty.");
        if (profiles.Length > 64 || profiles.Any(p => !IsValid(p)))
            throw new InvalidDataException("Profile list contains an unsupported policy or out-of-range value.");
        return profiles;
    }

    /// <summary>The per-profile rule of <see cref="Load"/>: a profile failing it would make the whole saved list unreadable.</summary>
    public static bool IsValid(LaunchProfile? p) => p is not null && p.EngineerAccess is "open" or "simplified" or "missions" or "progression" or "faithful" or "easy"
            && p.EngineerRank is >= 1 and <= 5 && p.EngineerInviteQuantity is >= 1 and <= 100
            && p.TechBrokerPriceCredits is null or (>= 1 and <= LaunchProfile.MaximumTechBrokerPriceCredits)
            && p.EngineerPricing is "coins" or "credits" && p.MercCoinsPerPirateMission is >= 0 and <= LaunchProfile.MaximumMercCoinsPerMission
            && DangerouslyOffline.Client.GameLanguage.IsValid(p.GameLanguage);

    public static void Save(string path, IReadOnlyList<LaunchProfile> profiles)
    {
        if (profiles.Count > 64) throw new InvalidDataException("At most 64 profiles are supported.");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(profiles, Json);
        if (bytes.Length > 256 * 1024) throw new InvalidDataException("Profile list exceeds its size limit.");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, bytes);
            if (File.Exists(path)) File.Copy(path, path + ".previous", true);
            File.Move(temporary, path, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
