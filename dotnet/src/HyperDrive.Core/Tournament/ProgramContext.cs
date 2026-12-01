using System.Text.Json.Nodes;
using HyperDrive.Core.Assets;
using HyperDrive.Core.Locale;
using HyperDrive.Core.Players;

namespace HyperDrive.Core.Tournament;

/// <summary>What the providers get of the program (ProviderContext.py's AppContext): the loaded
/// game, the countries and languages, the local player database and the "local player data"
/// setting. The tests' providers get stand-ins instead.</summary>
public sealed class ProgramContext(GameAssetManager games, PlayerDb playerDb, Countries countries, LocaleService locale,
    SettingsManager settings, string root) : IProviderContext
{
    public GameAssetManager GameAssets { get; } = games;
    public PlayerDb PlayerDb { get; } = playerDb;
    public IGameAssets Games => GameAssets;
    public Countries Countries { get; } = countries;
    public LocaleService Locale { get; } = locale;
    public string Root { get; } = root;

    public bool UseLocalPlayerData() => Json.Truthy(settings.Get("general.local_player_data"));
    public JsonObject? GetSavedPlayer(string tag) => PlayerDb.GetPlayer(tag);
    public void SavePlayers(IEnumerable<JsonObject> players) => PlayerDb.AddPlayers(players);
}
