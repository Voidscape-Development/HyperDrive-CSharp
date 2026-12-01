using System.Globalization;
using System.Text.Json.Nodes;

namespace HyperDrive.Core.Tournament;

/// <summary>
/// A scoreboard's player stats (StatsUtil.py): the two players' recent sets against each other,
/// each player's last sets in the event and past placements, and the set's upset factor, in
/// score.N.recent_sets, last_sets, history_sets and upset_factor. Only for one player on each side
/// (singles()). The Get methods ask the provider; their answers come back through the Update ones.
/// </summary>
public sealed class StatsUtil(int scoreboardNumber, StateManager state, TournamentDataManager manager, Func<bool> singles)
{
    public int ScoreboardNumber { get; } = scoreboardNumber;
    string Score => $"score.{ScoreboardNumber}";

    bool Stats => singles() && manager.Provider is { SupportsStats: true };

    // =====================================================
    // RECENT SETS
    // =====================================================
    public void GetRecentSets()
    {
        if (Stats)
        {
            var p1 = state.Get($"{Score}.team.1.player.1.id");
            var p2 = state.Get($"{Score}.team.2.player.1.id");
            var videogame = state.Get("provider_videogame.id");
            if (Json.Truthy(p1) && Json.Truthy(p2) && Json.Serialize(p1) != Json.Serialize(p2) && Json.Truthy(videogame))
            {
                state.Set($"{Score}.recent_sets", new JsonObject { ["state"] = "loading", ["sets"] = new JsonArray() });
                manager.GetRecentSets(UpdateRecentSets, p1!, p2!, videogame);
                return;
            }
        }
        state.Set($"{Score}.recent_sets", new JsonObject { ["state"] = "done", ["sets"] = new JsonArray() });
    }

    /// <summary>An answer of GetRecentSets, unless a later request's was set already.</summary>
    public void UpdateRecentSets(JsonObject data)
    {
        var last = Json.Number(state.Get($"{Score}.recent_sets.request_time")) ?? 0;
        if ((Json.Number(data["request_time"]) ?? 0) > last)
            state.Set($"{Score}.recent_sets", new JsonObject
            {
                ["state"] = "done",
                ["sets"] = data["sets"]?.DeepClone(),
                ["request_time"] = data["request_time"]?.DeepClone(),
            });
    }

    // =====================================================
    // LAST SETS
    // =====================================================
    /// <summary>The player's (1 or 2) last sets in the event.</summary>
    public void GetLastSets(int player)
    {
        if (!singles()) return;
        var id = state.Get($"{Score}.team.{player}.player.1.id");
        if (Json.Truthy(id)) manager.GetLastSets(UpdateLastSets, id, player.ToString(CultureInfo.InvariantCulture));
        else state.Set($"{Score}.last_sets.{player}", new JsonObject());
    }

    public void UpdateLastSets(JsonObject data) => SetEntries(data["last_sets"], "last_sets", data["playerNumber"], LastSetEntry);

    /// <summary>Set as one object, which can be sent whole (entries past the new ones stay, as
    /// when they were set one by one).</summary>
    void SetEntries(JsonNode? entries, string name, JsonNode? playerNumber, Func<JsonObject, JsonObject> entry)
    {
        if (entries is not JsonArray { Count: > 0 } list) return;
        var path = $"{Score}.{name}.{Json.PyText(playerNumber)}";
        var sets = state.Get(path) as JsonObject ?? [];
        for (var i = 0; i < list.Count; i++) sets[(i + 1).ToString(CultureInfo.InvariantCulture)] = entry(list[i] as JsonObject ?? []);
        state.Set(path, sets);
    }

    static JsonNode? Field(JsonObject set, string key) => set[key]?.DeepClone();
    static JsonNode? FieldOrEmpty(JsonObject set, string key) => set.ContainsKey(key) ? set[key]?.DeepClone() : new JsonObject();

    /// <summary>A set of a player's last sets, as in score.N.last_sets.</summary>
    public static JsonObject LastSetEntry(JsonObject set) => new()
    {
        ["phase_id"] = Field(set, "phase_id"),
        ["phase_name"] = Field(set, "phase_name"),
        ["round_name"] = Field(set, "round_name"),
        ["player_score"] = Field(set, "player1_score"),
        ["player_seed"] = Field(set, "player1_seed"),
        ["player_team"] = Field(set, "player1_team"),
        ["player_name"] = Field(set, "player1_name"),
        ["player_char"] = FieldOrEmpty(set, "player_char"),
        ["oponent_score"] = Field(set, "player2_score"),
        ["oponent_seed"] = Field(set, "player2_seed"),
        ["oponent_team"] = Field(set, "player2_team"),
        ["oponent_name"] = Field(set, "player2_name"),
        ["oponent_char"] = FieldOrEmpty(set, "oponent_char"),
    };

    // =====================================================
    // PLACEMENT HISTORY
    // =====================================================
    /// <summary>The player's (1 or 2) placements in past events.</summary>
    public void GetPlayerHistoryStandings(int player)
    {
        if (!Stats) return;
        var id = state.Get($"{Score}.team.{player}.player.1.id");
        if (Json.Truthy(id))
            manager.GetPlayerHistoryStandings(UpdateHistorySets, id, player.ToString(CultureInfo.InvariantCulture), state.Get("provider_videogame.id"));
        else state.Set($"{Score}.history_sets.{player}", new JsonObject());
    }

    public void UpdateHistorySets(JsonObject data) => SetEntries(data["history_sets"], "history_sets", data["playerNumber"], HistorySetEntry);

    /// <summary>A placement of a player's past events, as in score.N.history_sets. Its date is
    /// in local time, the month's name in English.</summary>
    public static JsonObject HistorySetEntry(JsonObject set)
    {
        var date = DateTimeOffset.FromUnixTimeMilliseconds((long)((Json.Number(set["event_date"]) ?? 0) * 1000)).ToLocalTime();
        string D(string format) => date.ToString(format, CultureInfo.InvariantCulture);
        return new()
        {
            ["placement"] = Field(set, "placement"),
            ["event_name"] = Field(set, "event_name"),
            ["tournament_name"] = Field(set, "tournament_name"),
            ["tournament_picture"] = Field(set, "tournament_picture"),
            ["entrants"] = Field(set, "entrants"),
            ["seed"] = Field(set, "seed"),
            ["bracket_type"] = Field(set, "bracket_type"),
            // Placement rounds above (positive) or below the seed
            ["spr"] = SeedPerformance.SeedPerformanceRating((string?)(set["bracket_type"] as JsonValue), set["seed"], set["placement"]),
            ["event_date_month"] = D("MMMM"),
            ["event_date_day"] = D("dd"),
            ["event_date_year"] = D("yyyy"),
        };
    }

    // =====================================================
    // UPSET FACTOR
    // =====================================================
    public void GetSetUpsetFactor()
    {
        if (!singles())
        {
            // Not the scoreboard's own key, as in Python
            state.Set("score.upset_factor", 0);
            return;
        }
        var bracketType = (string?)(state.Get("score.bracket_type", "DOUBLE_ELIMINATION") as JsonValue);
        var p1 = state.Get($"{Score}.team.1.player.1.seed");
        var p2 = state.Get($"{Score}.team.2.player.1.seed");
        if (Json.Truthy(p1) && Json.Truthy(p2) && SeedPerformance.ToInt(p1) is { } s1 && SeedPerformance.ToInt(p2) is { } s2)
            state.Set($"{Score}.upset_factor", Math.Abs(CalculatePlacementMath(bracketType, s1) - CalculatePlacementMath(bracketType, s2)));
    }

    /// <summary>Placement rounds of a seed or placement, see SeedPerformance.</summary>
    public static int CalculatePlacementMath(string? bracketType, int x) => SeedPerformance.PlacementRounds(bracketType, x);
}
