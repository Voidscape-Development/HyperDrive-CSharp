using System.Text.Json.Nodes;
using HyperDrive.Core.Locale;

namespace HyperDrive.Core.Tournament;

/// <summary>
/// The loaded game, as the tournament data providers and the helpers use it (GameAssetManager.py).
/// Characters and stages are the game's JSON objects, by key (a character's key is its en_name).
/// </summary>
public interface IGameAssets
{
    /// <summary>The loaded game's object ({} without one), e.g. its "smashgg_game_id".</summary>
    JsonObject SelectedGame { get; }
    JsonObject Characters { get; }
    JsonObject Stages { get; }

    /// <summary>The character start.gg knows by that id, with its key, or null.</summary>
    (string Key, JsonObject Character)? GetCharacterFromStartGGId(long id);
    (string Key, JsonObject Stage)? GetStageFromStartGGId(long id);
    long? GetStartGGCharacterId(string key);
    long? GetStartGGStageId(string codename);

    /// <summary>A character skin's images in each asset pack, as sent to the layouts.</summary>
    JsonObject GetCharacterAssets(string codename, int skin, string? assetPack = null);
}

/// <summary>What a tournament data provider needs from the program (ProviderContext.py): the
/// loaded game, the countries and languages, and the local player database.</summary>
public interface IProviderContext
{
    IGameAssets Games { get; }
    Countries Countries { get; }
    LocaleService Locale { get; }

    /// <summary>The program's folder: asset paths ("./assets/...") are relative to it.</summary>
    string Root { get; }

    /// <summary>Profile fields (Twitter, pronouns, location...) come from the local player
    /// database instead of the provider (setting general.local_player_data).</summary>
    bool UseLocalPlayerData();

    /// <summary>The player saved in the local player database under tag, or null.</summary>
    JsonObject? GetSavedPlayer(string tag);

    void SavePlayers(IEnumerable<JsonObject> players);
}
