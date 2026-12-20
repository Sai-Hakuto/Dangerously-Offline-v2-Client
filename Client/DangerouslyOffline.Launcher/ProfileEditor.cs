using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace DangerouslyOffline.Launcher;

public sealed class ProfileEditor(LaunchProfile value) : INotifyPropertyChanged
{
    public LaunchProfile Value { get; private set; } = value;
    public event PropertyChangedEventHandler? PropertyChanged;
    private void Change(LaunchProfile next, [CallerMemberName] string name = "")
    {
        if (Value == next) return; Value = next;
        PropertyChanged?.Invoke(this, new(name)); PropertyChanged?.Invoke(this, new(nameof(Initials))); PropertyChanged?.Invoke(this, new(nameof(ModeLabel)));
    }
    private DangerouslyOffline.OnlineClient.RemoteSoloProfile Server => Value.RemoteSolo ?? new("","","");
    public bool Remote { get => Value.RemoteSolo is not null; set => Change(Value with { RemoteSolo = value ? Server : null }); }
    public string Address { get => Server.Address; set => Change(Value with { RemoteSolo = Server with { Address=value } }); }
    public string Pin { get => Server.CertificateSha256; set => Change(Value with { RemoteSolo = Server with { CertificateSha256=value } }); }
    public string Email { get => Server.Email; set => Change(Value with { RemoteSolo = Server with { Email=value } }); }
    public string Name { get => Value.Name; set => Change(Value with { Name = value }); }
    public string BuildDirectory { get => Value.BuildDirectory; set => Change(Value with { BuildDirectory = value }); }
    public string Workspace { get => Value.Workspace; set => Change(Value with { Workspace = value }); }
    public string Account { get => Value.Account; set => Change(Value with { Account = value }); }
    public string GameExecutable { get => Value.GameExecutable; set => Change(Value with { GameExecutable = value }); }
    public string EconomyPack { get => Value.EconomyPack; set => Change(Value with { EconomyPack = value }); }
    public string ReferencePrices { get => Value.ReferencePrices; set => Change(Value with { ReferencePrices = value }); }
    public string EngineeringRecipes { get => Value.EngineeringRecipes; set => Change(Value with { EngineeringRecipes = value }); }
    public string PinnedStarsystems { get => Value.PinnedStarsystems; set => Change(Value with { PinnedStarsystems = value }); }
    public string PowerplayPack { get => Value.PowerplayPack; set => Change(Value with { PowerplayPack = value ?? "" }); }
    public string ModuleCatalogue { get => Value.ModuleCatalogue; set => Change(Value with { ModuleCatalogue = value ?? "" }); }
    public string PostGenerationOverrides { get => Value.PostGenerationOverrides; set => Change(Value with { PostGenerationOverrides = value ?? "" }); }
    public string SystemPoiOverlay { get => Value.SystemPoiOverlay; set => Change(Value with { SystemPoiOverlay = value ?? "" }); }
    public string ScenarioTemplates { get => Value.ScenarioTemplates; set => Change(Value with { ScenarioTemplates = value ?? "" }); }
    public string ConflictOverrides { get => Value.ConflictOverrides; set => Change(Value with { ConflictOverrides = value ?? "" }); }
    public string EngineerAccess { get => Value.EngineerAccess; set => Change(Value with { EngineerAccess = value }); }
    public int EngineerRank { get => Value.EngineerRank; set => Change(Value with { EngineerRank = value }); }
    public int EngineerInviteQuantity { get => Value.EngineerInviteQuantity; set => Change(Value with { EngineerInviteQuantity = value }); }
    public bool Telemetry { get => Value.Telemetry; set => Change(Value with { Telemetry = value }); }
    public string GameLanguage { get => Value.GameLanguage; set => Change(Value with { GameLanguage = value ?? "" }); }
    public string Initials => string.Concat((Name ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(2).Select(s => s[0])).ToUpperInvariant() is { Length: > 0 } text ? text : "ED";
    public string ModeLabel => Remote ? "Соло на сервере" : EngineerAccess switch { "open" => "Открытый · ранг " + EngineerRank, "simplified" => "Упрощённый · с ранга 1", "missions" => "Доступ через миссии", "progression" => "Прогрессия", "faithful" => "Как в игре · взнос и ранги", "easy" => "Лёгкий · взнос 100 кр", _ => "Настройте доступ" };
}
