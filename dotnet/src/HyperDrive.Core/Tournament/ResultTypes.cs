using System.Text.Json;
using System.Text.Json.Nodes;

namespace HyperDrive.Core.Tournament;

/// <summary>
/// What tournament data providers return (ResultTypes.py): the contract every provider follows, so
/// the rest of the app doesn't depend on which one is in use. Results stay JSON, shaped like
/// Python's dicts; these describe the shapes as they are, including where methods disagree on the
/// same thing (a player's tag is gamerTag in a Set, name in a FutureSet and gamertag in a
/// CompletedSet). Many reach the layouts through the program state, so renaming a key can break
/// layouts.
/// <para>Each shape is a list of "key:type"; a key starting with ~ may be left out when there's no
/// value, a word without ":" is a shape it extends. Types: str, int, bool, list, dict, a shape's
/// name, [T] (a list of T), {T} (an object of T), T? (T or null) and T|U.</para>
/// </summary>
public static class ResultTypes
{
    public static readonly Dictionary<string, string> Shapes = new()
    {
        // Players
        ["Player"] = "gamerTag:str prefix:str? name:str? id:list socials:dict ~avatar:str ~twitter:str ~pronoun:str ~state_code:str",
        ["Entrant"] = "Player seed:int startgg_user_slug:str",
        ["CharacterExport"] = "name:str codename:str assets:dict",
        ["CharacterWithSkin"] = "CharacterExport ~en_name:str ~skin:int ~variant:dict",
        ["CharacterSlot"] = "character:{CharacterWithSkin}",
        // Tournament: Unix timestamps, locationType "offline", "online", "hybrid" or ""
        ["TournamentData"] = "tournamentName:str eventName:str numEntrants:int startAt:int endAt:int eventStartAt:int address:str "
            + "city:str state:str cityState:str locationType:str numAttendees:int timezone:str hashtag:str discord:str logo:str banner:str shortLink:str",
        // Phases and brackets: prereqType "seed", "set" or "bye"; winnerSlot 0 or 1; winners rounds
        // 1, 2..., losers rounds -1, -2...
        ["PhaseGroupRef"] = "id:int name:str bracketType:str",
        ["Phase"] = "id:int name:str groups:[PhaseGroupRef]",
        ["BracketSlotResult"] = "prereqType:str entrantId:str?",
        ["BracketSlot"] = "BracketSlotResult prereqId:str? player:int? placement:int?",
        ["BracketSetBase"] = "id:str score:list finished:bool winnerSlot:int?",
        ["BracketSetResult"] = "BracketSetBase slots:[BracketSlotResult]",
        ["BracketSet"] = "BracketSetBase slots:[BracketSlot] identifier:str name:str round:int",
        ["PhaseGroupEntrant"] = "players:[Player]",
        ["PhaseGroup"] = "~progressions:dict entrants:[PhaseGroupEntrant] entrantIds:list sets:[BracketSet] progressionsIn:int progressionsOut:int",
        ["PhaseGroupSets"] = "sets:[BracketSetResult]",
        // Sets: state 1 waiting, 2 in progress, 3 finished
        ["Game"] = "winner:int? stage:str? characters:list",
        ["SetPlayer"] = "Player ~mains:list ~city:str seed:int wins:int losses:int winPercentage:str",
        ["SetListPlayer"] = "gamerTag:str prefix:str? name:str? id:list wins:str losses:str winPercentage:str",
        ["SetBase"] = "id:int round:int round_name:str tournament_phase:str bracket_type:str state:int p1_name:str p2_name:str "
            + "team1score:int team2score:int entrant_ids:list games:[Game] isPools:bool stream:str?",
        ["SetListItem"] = "SetBase ~p1_seed:int? ~p2_seed:int? ~isOnline:bool? entrants:[[SetListPlayer]] station:int|str",
        ["Set"] = "SetBase ~has_selection_data:bool entrants:[[SetPlayer]] station:str p1_seed:int p2_seed:int isOnline:bool "
            + "team1losers:bool team2losers:bool bestOf:int? ruleset:dict stage_strike:dict strikedBy:list currPlayer:int",
        ["FuturePlayer"] = "name:str team:str? mergedName:str real_name:str? id:list twitter:str pronoun:str socials:dict country:dict state:dict online_avatar:str",
        ["FutureTeam"] = "teamName:str seed:int? losers:bool player:{FuturePlayer}",
        ["FutureSet"] = "id:int match:str phase:str event:str best_of:int best_of_text:str state:int station:int? isCurrentEvent:bool team:{FutureTeam}",
        // Streams and stations
        ["Station"] = "id:int identifier:int|str type:str stream:str",
        ["StreamRef"] = "id:int name:str",
        ["StationRef"] = "id:int number:int stream:str",
        ["StreamsAndStations"] = "streams:[StreamRef] stations:[StationRef]",
        // Set history
        ["CompletedPlayer"] = "gamertag:str sponsor:str? country:dict state:dict characters:{CharacterExport}",
        ["CompletedSet"] = "phase_id:str phase_name:str round_name:str bracket_type:str winner_score:int loser_score:int winner_seed:int? "
            + "loser_seed:int? winner_team_name:str loser_team_name:str winner_team:{CompletedPlayer} loser_team:{CompletedPlayer} upset_factor:int",
        ["SetDuration"] = "id:int startedAt:int? completedAt:int? totalGames:int? dq:bool",
        ["LastSet"] = "phase_id:str phase_name:str round_name:str player1_name:str player1_team:str? player1_score:int player1_seed:int? "
            + "player2_name:str player2_team:str? player2_score:int player2_seed:int? player_char:CharacterSlot oponent_char:CharacterSlot",
        ["LastSets"] = "playerNumber:str last_sets:[LastSet]",
        ["HistorySet"] = "placement:int seed:int? entrants:int event_name:str tournament_name:str tournament_picture:str event_date:int bracket_type:str",
        ["HistorySets"] = "playerNumber:str history_sets:[HistorySet]",
        ["RecentSet"] = "id:int tournament:str event:str phase_id:str phase_name:str round:str score:list winner:int online:bool timestamp:int "
            + "p1_char:CharacterSlot p2_char:CharacterSlot",
        ["RecentSets"] = "sets:[RecentSet] request_time:int",
        // Standings: mains {game codename: [[character name], ...]}, startggMains [[id, games played], ...]
        ["StandingPlayer"] = "Player seed:int mains:dict startggMains:list",
        ["Standing"] = "wins:int losses:int winPercentage:str players:[StandingPlayer]",
    };

    /// <summary>Where value doesn't have the shape type says, at path. Keys a shape doesn't list
    /// are allowed.</summary>
    public static List<string> Check(JsonNode? value, string type, string path = "result")
    {
        var errors = new List<string>();
        Conforms(value, type, path, errors);
        return errors;
    }

    static void Conforms(JsonNode? value, string type, string path, List<string> errors)
    {
        var options = Split(type.EndsWith('?') ? type[..^1] + "|none" : type);
        if (options.Count > 1)
        {
            if (options.Any(o => Check(value, o, path).Count == 0)) return;
            errors.Add($"{path}: {Kind(value)} matches none of {type}");
            return;
        }
        if (type.StartsWith('[') || type.StartsWith('{'))
        {
            var item = type[1..^1];
            if (type[0] == '[' && value is JsonArray a)
                for (var i = 0; i < a.Count; i++) Conforms(a[i], item, $"{path}[{i}]", errors);
            else if (type[0] == '{' && value is JsonObject o)
                foreach (var (k, v) in o) Conforms(v, item, $"{path}.{k}", errors);
            else errors.Add($"{path}: {Kind(value)}, expected {type}");
            return;
        }
        if (Shapes.ContainsKey(type))
        {
            if (value is not JsonObject obj)
            {
                errors.Add($"{path}: {Kind(value)}, expected {type}");
                return;
            }
            foreach (var (key, keyType, optional) in Fields(type))
                if (obj.TryGetPropertyValue(key, out var v)) Conforms(v, keyType, $"{path}.{key}", errors);
                else if (!optional) errors.Add($"{path}: no {key} ({type})");
            return;
        }
        var ok = type switch
        {
            "none" => value is null,
            "str" => value is JsonValue v && v.GetValueKind() == JsonValueKind.String,
            "int" => Json.Number(value) is { } n && n == Math.Floor(n) && !value!.ToJsonString().Contains('.'),
            "bool" => value?.GetValueKind() is JsonValueKind.True or JsonValueKind.False,
            "list" => value is JsonArray,
            "dict" => value is JsonObject,
            _ => throw new ArgumentException($"Unknown type {type}"),
        };
        if (!ok) errors.Add($"{path}: {Kind(value)} {Json.Serialize(value)[..Math.Min(40, Json.Serialize(value).Length)]}, expected {type}");
    }

    static IEnumerable<(string Key, string Type, bool Optional)> Fields(string shape)
    {
        foreach (var field in Shapes[shape].Split(' '))
        {
            if (!field.Contains(':'))
            {
                foreach (var inherited in Fields(field)) yield return inherited;
                continue;
            }
            var (key, type) = (field[..field.IndexOf(':')], field[(field.IndexOf(':') + 1)..]);
            yield return (key.TrimStart('~'), type, key.StartsWith('~'));
        }
    }

    /// <summary>The options of a union, not splitting inside [] or {}.</summary>
    static List<string> Split(string type)
    {
        var parts = new List<string>();
        int depth = 0, start = 0;
        for (var i = 0; i < type.Length; i++)
        {
            if (type[i] is '[' or '{') depth++;
            else if (type[i] is ']' or '}') depth--;
            else if (type[i] == '|' && depth == 0)
            {
                parts.Add(type[start..i]);
                start = i + 1;
            }
        }
        parts.Add(type[start..]);
        return parts;
    }

    static string Kind(JsonNode? value) => value?.GetValueKind().ToString() ?? "null";
}
