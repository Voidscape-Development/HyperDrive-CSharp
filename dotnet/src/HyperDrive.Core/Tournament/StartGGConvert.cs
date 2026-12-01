using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HyperDrive.Core.Locale;
using HyperDrive.Core.Players;

namespace HyperDrive.Core.Tournament;

/// <summary>Reading start.gg's answers the way Python's dict helpers (deep_get, as_dict,
/// as_list) and truthiness read them.</summary>
internal static partial class J
{
    public static JsonNode? Get(JsonNode? node, string path, JsonNode? fallback = null) => JsonPath.Get(node, path, fallback);
    public static JsonObject Dict(JsonNode? node) => node as JsonObject ?? [];
    public static IEnumerable<JsonNode> List(JsonNode? node) => (node as JsonArray ?? []).OfType<JsonNode>();
    public static string? Str(JsonNode? node) => node is JsonValue v && v.TryGetValue(out string? s) ? s : null;
    public static JsonNode? C(JsonNode? node) => node?.DeepClone();
    /// <summary>Python's str().</summary>
    public static string Py(JsonNode? node) => Json.PyText(node);

    /// <summary>a or b, as Python's: a if it's truthy.</summary>
    public static JsonNode? Or(JsonNode? a, JsonNode? b) => Truthy(a) ? a!.DeepClone() : b;

    public static bool Truthy(JsonNode? node) => node switch
    {
        null => false,
        JsonObject o => o.Count > 0,
        JsonArray a => a.Count > 0,
        JsonValue v => v.GetValueKind() switch
        {
            JsonValueKind.False or JsonValueKind.Null => false,
            JsonValueKind.String => v.GetValue<string>() != "",
            JsonValueKind.Number => Json.Number(v) != 0,
            _ => true,
        },
        _ => true,
    };

    /// <summary>An id as start.gg sends it, a number or a text of one.</summary>
    public static long? Id(JsonNode? node) => Json.Number(node) is { } n ? (long)n
        : long.TryParse(Str(node), out var id) ? id : null;

    /// <summary>Python's ==: numbers by value.</summary>
    public static bool Eq(JsonNode? a, JsonNode? b) =>
        Json.Number(a) is { } x && Json.Number(b) is { } y ? x == y : Json.SameValue(a, b);

    public static JsonArray Array(IEnumerable<JsonNode?> items) => [.. items];

    /// <summary>Python's str.format with positional fields ({} or {0}); null is "None".</summary>
    public static string Format(string template, params JsonNode?[] args)
    {
        var next = 0;
        return Field().Replace(template, m =>
        {
            var i = m.Groups[1].Value == "" ? next++ : int.Parse(m.Groups[1].Value);
            return i < args.Length ? Py(args[i]) : m.Value;
        });
    }

    [GeneratedRegex(@"\{(\d*)\}")] private static partial Regex Field();

    /// <summary>Counter.most_common(): the values by how often they came, ties in first-seen order.</summary>
    public static List<(JsonNode? Value, int Count)> MostCommon(IEnumerable<JsonNode?> values)
    {
        var counts = new List<(string Key, JsonNode? Value, int Count)>();
        foreach (var v in values)
        {
            var key = Json.Serialize(v);
            var i = counts.FindIndex(c => c.Key == key);
            if (i < 0) counts.Add((key, v, 1));
            else counts[i] = (key, counts[i].Value, counts[i].Count + 1);
        }
        return [.. counts.OrderByDescending(c => c.Count).Select(c => (c.Value, c.Count))];
    }

    /// <summary>What Python's for loops go over: a list's items, an object's keys.</summary>
    public static IEnumerable<JsonNode?> Iter(JsonNode? node) => node switch
    {
        JsonArray a => a,
        JsonObject o => o.Select(p => (JsonNode?)p.Key),
        _ => throw new InvalidOperationException($"{node?.GetValueKind()} isn't iterable"),
    };

    /// <summary>The number for Python's sum of two values that may be missing (0) or null (fails).</summary>
    public static double Score(JsonObject o, string key) =>
        !o.TryGetPropertyValue(key, out var v) ? 0 : Json.Number(v) ?? throw new InvalidOperationException($"{key} isn't a number");
}

/// <summary>
/// Turns start.gg's answers into HyperDrive's data, for StartGGDataProvider (StartGGConvert.py):
/// round names, players (ProcessEntrantData), a set's games and the older API's set data, the
/// bracket's sets and slots.
/// </summary>
public static class StartGGConvert
{
    /// <summary>"tournament/&lt;slug&gt;" from a league's start.gg link (any of its pages) or slug.</summary>
    public static string LeagueSlug(string link)
    {
        var parts = link.Split("start.gg/")[^1].Split('?')[0].Split('/').Where(p => p != "").ToList();
        if (parts.Count > 0 && parts[0] is "tournament" or "league") parts.RemoveAt(0);
        return parts.Count > 0 ? $"tournament/{parts[0]}" : "";
    }

    /// <summary>URL of the first image of that type ("profile", "banner"), or "".</summary>
    public static string ImageUrl(JsonNode? images, string imageType) =>
        J.List(images).OfType<JsonObject>().Where(i => J.Str(i["type"]) == imageType && J.Truthy(i["url"]))
            .Select(i => J.Py(i["url"])).FirstOrDefault() ?? "";

    static readonly Dictionary<string, string> RoundMapping = new()
    {
        ["Grand Final Reset"] = "grand_final_reset",
        ["Grand Final"] = "grand_final",
        ["Winners Final"] = "winners_final",
        ["Winners Semi-Final"] = "winners_semi_final",
        ["Winners Quarter-Final"] = "winners_quarter_final",
        ["Losers Final"] = "losers_final",
        ["Losers Semi-Final"] = "losers_semi_final",
        ["Losers Quarter-Final"] = "losers_quarter_final",
        ["Final"] = "single_elim_final",
        ["Semi-Final"] = "single_elim_semi_final",
        ["Quarter-Final"] = "single_elim_quarter_final",
    };

    /// <summary>start.gg's round name in the user's tournament terms.</summary>
    public static string TranslateRoundName(string? name, LocaleService locale)
    {
        if (name is null) return "";
        var names = locale.MatchNames;
        if (RoundMapping.TryGetValue(name, out var key) && names.GetValueOrDefault(key) is { Length: > 0 } translated) return translated;
        var roundNumber = name.Split(' ')[^1];
        var term = name.Contains("Winners") ? "winners_round" : name.Contains("Losers") ? "losers_round" : name.StartsWith("Round ") ? "round" : null;
        return term is not null && names.GetValueOrDefault(term) is { } format ? J.Format(format, roundNumber) : name;
    }

    /// <summary>The set's games reported on start.gg, in slot order: [{"winner": slot or null,
    /// "stage": codename, "characters": [[slot 0's], [slot 1's]]}].</summary>
    public static JsonArray ParseSetGames(JsonObject set, IReadOnlyList<string?> entrantIds, IGameAssets games)
    {
        var result = new JsonArray();
        foreach (var game in J.List(set["games"]).OfType<JsonObject>().OrderBy(g => Json.Number(g["orderNum"]) ?? 0))
        {
            JsonNode? winner = null;
            if (game["winnerId"] is { } winnerId && entrantIds.Contains(J.Py(winnerId))) winner = entrantIds.ToList().IndexOf(J.Py(winnerId));
            JsonNode? stage = null;
            if (J.Id(J.Get(game, "stage.id")) is { } stageId && games.GetStageFromStartGGId(stageId) is { } found)
                stage = J.C(found.Stage["codename"]);
            var characters = new List<JsonNode?>[] { [], [] };
            foreach (var selection in J.List(game["selections"]))
            {
                var entrantId = J.Py(J.Get(selection, "entrant.id"));
                if (!entrantIds.Contains(entrantId) || selection["selectionValue"] is null) continue;
                if (J.Id(selection["selectionValue"]) is { } id && games.GetCharacterFromStartGGId(id) is { } character)
                    characters[entrantIds.ToList().IndexOf(entrantId)].Add(character.Key);
            }
            result.Add(new JsonObject
            {
                ["winner"] = winner, ["stage"] = stage, ["characters"] = J.Array(characters.Select(c => (JsonNode)J.Array(c))),
            });
        }
        return result;
    }

    static string? StageCodename(IGameAssets games, JsonNode? id) =>
        J.Id(id) is { } i && games.GetStageFromStartGGId(i) is { } s ? (string?)s.Stage["codename"] : null;

    /// <summary>The set's stage strikes, characters and scores from start.gg's older API (the
    /// set's tasks).</summary>
    public static JsonObject ParseMatchDataOldApi(JsonNode? respTasks, IGameAssets games)
    {
        var entities = J.Dict(J.Dict(respTasks)["entities"]);
        var sets = J.Dict(entities["sets"]);
        var tasks = J.List(entities["setTask"]).Select(J.Dict).Select(t => (Action: J.Str(t["action"]), Active: J.Truthy(t["active"]),
            Metadata: J.Dict(t["metadata"]))).Reverse().ToList();
        var entrant1Id = J.Py(sets["entrant1Id"]);
        var entrant2Id = J.Py(sets["entrant2Id"]);

        var selectedCharMap = new List<(string Entrant, JsonNode? Chars)>();
        foreach (var task in tasks)
        {
            if (task.Action is "setup_character" or "setup_strike" or "setup_ban")
            {
                selectedCharMap = [.. J.Dict(task.Metadata["charSelections"]).Select(p => (p.Key, p.Value))];
                if (selectedCharMap.Count > 0) break;
            }
            else if (task.Action == "report" && J.Get(task.Metadata, "report.selections") is JsonArray allSelections)
            {
                foreach (var selection in J.List(allSelections))
                    if (J.Str(J.Dict(selection)["selectionType"]) == "character")
                    {
                        var entrant = J.Py(selection["entrantId"]);
                        selectedCharMap.RemoveAll(c => c.Entrant == entrant);
                        selectedCharMap.Add((entrant, new JsonArray(J.C(selection["selectionValue"]))));
                    }
                if (selectedCharMap.Count > 0) break;
            }
        }
        var selectedChars = new JsonNode?[] { new JsonArray(), new JsonArray() };
        foreach (var (entrant, chars) in selectedCharMap)
        {
            if (entrant == entrant1Id) selectedChars[0] = chars;
            if (entrant == entrant2Id) selectedChars[1] = chars;
        }

        long? latestWinner = null;
        foreach (var task in tasks)
        {
            if (task.Metadata.Count == 0 || task.Active) continue;
            if (J.Get(task.Metadata, "report.winnerId") is { } w)
            {
                latestWinner = J.Id(w);
                break;
            }
        }
        var latestWinnerText = latestWinner is { } lw ? lw.ToString() : "None";
        JsonNode? lastWinnerSlot = null;
        if (latestWinner is not (null or 0))
        {
            if (latestWinnerText == entrant1Id) lastWinnerSlot = 0;
            if (latestWinnerText == entrant2Id) lastWinnerSlot = 1;
        }

        JsonNode? allStages = null, strikedStages = null, selectedStage = null;
        var strikedBy = new List<string?>[] { [], [] };
        var stageWins = new List<string?>[] { [], [] };
        var currPlayer = 0;
        bool dsr = false, mdsr = false;
        foreach (var task in tasks)
        {
            if (task.Action is not ("setup_strike" or "setup_stage" or "setup_character" or "setup_ban" or "report")) continue;
            if (task.Metadata.Count == 0) continue;
            var b = task.Action == "report" ? J.Dict(task.Metadata["report"]) : task.Metadata;
            JsonNode? Field(string key) => b[key] is { } v && v.GetValueKind() != JsonValueKind.Null ? v : null;

            if (Field("strikeStages") is { } ss) allStages = ss;
            else if (Field("banStages") is { } bs) allStages = bs;
            if (Field("strikeList") is { } sl) strikedStages = sl;
            else if (Field("banList") is { } bl) strikedStages = bl;
            if (Field("stageSelection") is { } sel) selectedStage = sel;
            else if (Field("stageId") is { } sid) selectedStage = sid;

            // Stages previously won in
            stageWins = [[], []];
            if (J.Truthy(b["stageWins"]))
                foreach (var (entrantId, stageCodes) in J.Dict(b["stageWins"]))
                {
                    var stages = J.List(stageCodes).Select(c => StageCodename(games, c)).Where(c => c is not null).ToList();
                    if (entrantId == entrant1Id) stageWins[0] = stages;
                    if (entrantId == entrant2Id) stageWins[1] = stages;
                }
            if (J.Truthy(b["useMDSR"])) mdsr = true;
            if (J.Truthy(b["useDSR"])) dsr = true;

            if (J.Truthy(b["strikeList"]))
            {
                foreach (var (stageCode, entrant) in b["strikeList"] as JsonObject ?? throw new InvalidOperationException("strikeList isn't an object"))
                    if (StageCodename(games, stageCode) is { } codename)
                    {
                        if (J.Py(entrant) == entrant1Id) strikedBy[0].Add(codename);
                        if (J.Py(entrant) == entrant2Id) strikedBy[1].Add(codename);
                    }
            }
            else
            {
                var banPlayer = latestWinnerText == entrant2Id ? 1 : 0;
                if (Field("banList") is { } banList)
                    foreach (var code in J.Iter(banList))
                        if (code is not null && StageCodename(games, code) is { } codename) strikedBy[banPlayer].Add(codename);
            }

            if (latestWinner is not (null or 0)) currPlayer = latestWinnerText == entrant1Id ? 1 : 0;
            else if (J.Truthy(b["turn"]))
                foreach (var (entrant, value) in J.Dict(b["turn"]))
                {
                    var isTrue = value?.GetValueKind() == JsonValueKind.True || Json.Number(value) == 1;
                    if (entrant == entrant1Id && isTrue) currPlayer = 1;
                    if (entrant == entrant2Id && isTrue) currPlayer = 0;
                }

            if (allStages is null) continue;
            break;
        }

        JsonObject stageStrikeState, rulesetState;
        try
        {
            var allStagesFinal = J.Iter(allStages).Select(st => J.Id(st) is { } id ? games.GetStageFromStartGGId(id) : null)
                .Where(s => s is not null).Select(s => (JsonNode?)s!.Value.Stage.DeepClone()).ToList();
            var striked = strikedStages is null ? [] : J.Iter(strikedStages).Select(s => StageCodename(games, s)).Where(s => s is not null).ToList();
            var selected = selectedStage is null ? "" : StageCodename(games, selectedStage) ?? "";
            stageStrikeState = new JsonObject
            {
                ["strikedBy"] = Lists(strikedBy),
                ["strikedStages"] = new JsonArray(J.Array(striked.Select(s => (JsonNode?)s))),
                ["stagesWon"] = Lists(stageWins),
                ["selectedStage"] = selected,
                ["currPlayer"] = currPlayer,
                ["lastWinner"] = J.C(lastWinnerSlot),
                ["currGame"] = Json.ToNode(Num(J.Score(sets, "entrant1Score") + J.Score(sets, "entrant2Score"))),
            };
            rulesetState = new JsonObject { ["neutralStages"] = J.Array(allStagesFinal), ["useDSR"] = dsr, ["useMDSR"] = mdsr };
        }
        catch (InvalidOperationException)
        {
            // No stage strike info found
            strikedBy = [[], []];
            currPlayer = 0;
            stageStrikeState = [];
            rulesetState = [];
        }

        var entrants = new JsonArray[] { [], [] };
        for (var i = 0; i < 2; i++)
            // Characters the game's assets don't have are left out
            foreach (var c in J.List(selectedChars[i]))
                if (J.Id(c) is { } id && games.GetCharacterFromStartGGId(id) is { } character)
                    entrants[i].Add(new JsonObject { ["mains"] = new JsonArray(character.Key, 0) });
        // Without mains from the selection data, the characterIds attribute
        for (var i = 0; i < 2; i++)
            if (entrants[i].Count == 0)
                foreach (var c in J.Get(sets, $"entrant{i + 1}CharacterIds") as JsonArray ?? [])
                    if (J.Id(c) is { } id && games.GetCharacterFromStartGGId(id) is { } character)
                        entrants[i] = [new JsonObject { ["mains"] = new JsonArray(character.Key, 0) }];

        bool team1losers = false, team2losers = false;
        if (J.Truthy(sets["isGF"]))
        {
            team1losers = (J.Str(sets["fullRoundText"]) ?? "").Contains("Reset");
            team2losers = true;
        }
        JsonNode? Score(string key) => sets.TryGetPropertyValue(key, out var v) ? J.C(v) : 0;
        return new JsonObject
        {
            ["stage_strike"] = stageStrikeState,
            ["ruleset"] = rulesetState,
            ["strikedBy"] = Lists(strikedBy),
            ["entrants"] = J.Array(entrants),
            ["team1score"] = Score("entrant1Score"),
            ["team2score"] = Score("entrant2Score"),
            ["bestOf"] = J.C(sets["bestOf"]),
            ["roundDivision"] = J.C(sets["roundDivision"]),
            ["team1losers"] = team1losers,
            ["team2losers"] = team2losers,
            ["currPlayer"] = currPlayer,
            ["winnerProgression"] = J.C(sets["wProgressingName"]),
            ["loserProgression"] = J.C(sets["lProgressingName"]),
        };
    }

    static JsonArray Lists(IEnumerable<List<string?>> lists) => J.Array(lists.Select(l => (JsonNode?)J.Array(l.Select(s => (JsonNode?)s))));

    static object Num(double n) => n == Math.Floor(n) && Math.Abs(n) < long.MaxValue ? (long)n : n;

    /// <summary>The slot of the set's winner, if start.gg has one.</summary>
    public static int? SetWinnerSlot(JsonObject set)
    {
        if (set["winnerId"] is not { } winnerId) return null;
        var slots = J.List(set["slots"]).ToList();
        var i = slots.FindIndex(slot => J.Get(slot, "entrant.id") is { } id && J.Py(id) == J.Py(winnerId));
        return i < 0 ? null : i;
    }

    /// <summary>The phase group's sets in the bracket model's format, with players as their 1-based
    /// entrant index (by seed).</summary>
    public static JsonArray BuildGraphSets(IReadOnlyList<JsonObject> seeds, IEnumerable<JsonObject> sets)
    {
        var seedIndex = new Dictionary<string, int>();
        var entrantIndex = new Dictionary<string, int>();
        for (var i = 0; i < seeds.Count; i++)
        {
            if (seeds[i]["id"] is { } id) seedIndex[J.Py(id)] = i + 1;
            if (J.Get(seeds[i], "entrant.id") is { } entrantId) entrantIndex[J.Py(entrantId)] = i + 1;
        }
        var graphSets = new JsonArray();
        foreach (var s in sets)
        {
            var slots = new JsonArray();
            foreach (var node in s["slots"] as JsonArray ?? [])
            {
                var slot = J.Dict(node);
                var seedId = J.Get(slot, "seed.id");
                // A seed slot's prereq is the seed itself
                if (seedId is null && J.Str(slot["prereqType"]) == "seed") seedId = slot["prereqId"];
                var entrantId = J.Get(slot, "entrant.id");
                int? player = seedId is not null && seedIndex.TryGetValue(J.Py(seedId), out var p) ? p : null;
                if (player is null && entrantId is not null && entrantIndex.TryGetValue(J.Py(entrantId), out var e)) player = e;
                slots.Add(new JsonObject
                {
                    ["prereqType"] = J.C(slot["prereqType"]),
                    ["prereqId"] = slot["prereqId"] is { } prereq ? J.Py(prereq) : null,
                    ["placement"] = J.C(slot["prereqPlacement"]),
                    ["player"] = player,
                    ["entrantId"] = entrantId is not null ? J.Py(entrantId) : null,
                });
            }
            graphSets.Add(new JsonObject
            {
                ["id"] = J.Py(s["id"]),
                ["round"] = (int)(Json.Number(s["round"]) ?? 0),
                ["identifier"] = J.C(s["identifier"]),
                ["name"] = J.C(s["fullRoundText"]),
                ["score"] = new JsonArray(J.C(s["entrant1Score"]), J.C(s["entrant2Score"])),
                ["finished"] = Json.Number(s["state"]) == 3,
                ["winnerSlot"] = SetWinnerSlot(s),
                ["slots"] = slots,
            });
        }
        return graphSets;
    }

    /// <summary>Where a set's winner goes on to, out of its phase group: the phase, and its group
    /// when it has several ("Top 64", "R2 Pools - B2").</summary>
    public static string ProgressionName(JsonNode? set)
    {
        var group = J.Dict(J.Get(set, "winnerProgressionSeed.phaseGroup"));
        var name = J.Truthy(J.Get(group, "phase.name")) ? J.Py(J.Get(group, "phase.name")) : "";
        if (name != "" && (J.Truthy(J.Get(group, "phase.groupCount")) ? Json.Number(J.Get(group, "phase.groupCount")) ?? 1 : 1) > 1
            && J.Truthy(group["displayIdentifier"]))
            name += $" - {J.Py(group["displayIdentifier"])}";
        return name;
    }

    /// <summary>The slot player 1 is in if the set is the two players facing each other one on
    /// one, otherwise null.</summary>
    public static int? RecentSetPlayer1Slot(JsonObject set, string pid1, string pid2)
    {
        var players = new List<string>();
        foreach (var slot in set["slots"] as JsonArray ?? [])
        {
            if (J.Get(slot, "entrant.participants") is not JsonArray { Count: 1 } participants) return null;
            players.Add(J.Py(J.Get(participants[0], "player.id")));
        }
        if (players.Count != 2 || !new HashSet<string>(players).SetEquals([pid1, pid2])) return null;
        return players.IndexOf(pid1);
    }

    /// <summary>A start.gg participant (player and user) as a player of the player database.
    /// setData: the sets to count the player's characters in, else their own sets.nodes.</summary>
    public static JsonObject ProcessEntrantData(JsonNode? entrantNode, JsonNode? setData, IGameAssets games, Countries countries)
    {
        var entrant = J.Dict(entrantNode);
        var player = J.Dict(entrant["player"]);
        var user = entrant["user"];
        var playerData = new JsonObject();

        if (player.Count > 0)
        {
            playerData["prefix"] = J.C(player["prefix"]);
            playerData["gamerTag"] = J.C(player["gamerTag"]);
            playerData["name"] = J.C(player["name"]);
            // Main character
            var sets = J.Truthy(setData) ? J.List(setData) : J.List(J.Get(player, "sets.nodes"));
            var playerId = player["id"];
            var selections = new List<JsonNode?>();
            foreach (var set in sets)
                foreach (var game in J.List(J.Dict(set)["games"]))
                    foreach (var selection in J.List(J.Dict(game)["selections"]))
                    {
                        var participants = J.List(J.Get(selection, "entrant.participants")).ToList();
                        if (participants.Count == 0) continue;
                        var participantId = J.Get(participants[0], "player.id");
                        if (J.Truthy(participantId) && J.Eq(participantId, playerId)) selections.Add(selection["selectionValue"]);
                    }
            var mains = J.MostCommon(selections);
            if (mains.Count > 0) playerData["startggMains"] = J.Array(mains.Select(m => (JsonNode?)new JsonArray(J.C(m.Value), m.Count)));
        }

        if (J.Truthy(user) && user is JsonObject u)
        {
            playerData["id"] = new JsonArray(J.C(player["id"]), J.C(u["id"]));
            if (J.Truthy(u["slug"])) playerData["startgg_user_slug"] = J.C(u["slug"]);
            ParseUserSocials(u, playerData);
            if (J.Truthy(u["genderPronoun"])) playerData["pronoun"] = J.C(u["genderPronoun"]);
            if (J.List(u["images"]).FirstOrDefault() is { } image) playerData["avatar"] = J.C(J.Dict(image)["url"]);
            if (J.Truthy(u["location"]) && u["location"] is JsonObject location)
            {
                if (J.Truthy(location["country"]) && CountryCode(countries, J.Py(location["country"])) is { } code)
                    playerData["country_code"] = code;
                if (J.Truthy(location["state"])) playerData["state_code"] = J.C(location["state"]);
                else if (J.Truthy(location["city"]) && countries.FindState((string?)playerData["country_code"] ?? "", J.Py(location["city"])) is { Length: > 0 } state)
                    playerData["state_code"] = state;
            }
            if (J.Truthy(playerData["startggMains"]))
            {
                if (games.SelectedGame.Count > 0)
                {
                    var codename = J.Py(games.SelectedGame["codename"]);
                    var mains = playerData["startggMains"]!.AsArray()
                        .Select(m => J.Id(m![0]) is { } id ? games.GetCharacterFromStartGGId(id) : null)
                        .Where(c => c is not null).Select(c => (JsonNode?)new JsonArray(c!.Value.Key));
                    playerData["mains"] = new JsonObject { [codename == "None" ? "null" : codename] = J.Array(mains) };
                }
                else playerData["mains"] = new JsonObject();
            }
        }
        if (!playerData.ContainsKey("id")) playerData["id"] = new JsonArray(J.C(player["id"]), 0);
        return playerData;
    }

    /// <summary>The code of a country by its English name, as start.gg names them.</summary>
    public static string? CountryCode(Countries countries, string? enName) => string.IsNullOrEmpty(enName) ? null
        : countries.All.Values.FirstOrDefault(c => J.Str(c["en_name"]) == enName) is { } country ? J.Str(country["code"]) : null;

    /// <summary>Sets playerData's socials (and twitter) from the start.gg user's linked accounts.
    /// Only the accounts the user has are set, so ones typed in by hand are kept when merged with
    /// the local player database.</summary>
    public static void ParseUserSocials(JsonObject user, JsonObject playerData)
    {
        var socials = Socials.FromStartGG(user["authorizations"]);
        if (socials.Count == 0) return;
        playerData["socials"] = socials;
        if (J.Truthy(socials["twitter"])) playerData["twitter"] = J.C(socials["twitter"]);
    }

    /// <summary>(country code, state code) of a start.gg user location, the state found from the
    /// city when it isn't given.</summary>
    public static (string? Country, string? State) LocationCodes(JsonNode? location, Countries countries)
    {
        if (!J.Truthy(location) || location is not JsonObject l) return (null, null);
        var country = J.Truthy(l["country"]) ? CountryCode(countries, J.Py(l["country"])) : null;
        var state = J.Truthy(l["state"]) ? J.Py(l["state"]) : null;
        if (state is null && J.Truthy(l["city"])) state = countries.FindState(country ?? "", J.Py(l["city"]));
        return (country, string.IsNullOrEmpty(state) ? null : state);
    }
}
