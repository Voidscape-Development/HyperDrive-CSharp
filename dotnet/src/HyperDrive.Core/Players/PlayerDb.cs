using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HyperDrive.Core.Players;

/// <summary>
/// The local player database (PlayerDB.py, PlayerDBModels.py): the players in memory, as
/// {tag: player} with tag = prefix + gamerTag, saved to user_data/players.db (SQLite, the
/// table SQLModel made). Players are added from worker threads while the UI reads them: every
/// access holds a lock, and every player handed out is a copy.
/// </summary>
public sealed class PlayerDb(string root, SettingsManager settings, ILogger? logger = null)
{
    public const string DbPath = "user_data/players.db";
    // Where the players were saved before the SQLite database
    public const string LegacyJsonPath = "user_data/local_players.json";
    public const string LegacyCsvPath = "user_data/local_players.csv";

    /// <summary>The columns saved from the players (all but id and tag), in the table's order.
    /// The players' other fields (id, avatar, seed...) are only kept while the program runs.</summary>
    public static readonly string[] Fields =
        ["prefix", "gamerTag", "name", "twitter", "socials", "country_code", "state_code", "mains", "pronoun", "custom_textbox"];

    // Saved as JSON, the other fields as strings
    static readonly HashSet<string> JsonFields = ["mains", "socials"];

    /// <summary>The table as SQLModel creates it from PlayerDBModels.Player.</summary>
    public const string CreateTableSql = """
        CREATE TABLE players (
        	id INTEGER NOT NULL,
        	tag VARCHAR NOT NULL,
        	prefix VARCHAR,
        	"gamerTag" VARCHAR NOT NULL,
        	name VARCHAR,
        	twitter VARCHAR,
        	socials JSON,
        	country_code VARCHAR,
        	state_code VARCHAR,
        	mains JSON,
        	pronoun VARCHAR,
        	custom_textbox VARCHAR,
        	PRIMARY KEY (id)
        )
        """;

    public const string CreateIndexSql = "CREATE UNIQUE INDEX ix_players_tag ON players (tag)";

    readonly ILogger _log = logger ?? NullLogger.Instance;
    readonly OrderedDictionary<string, JsonObject> _database = [];
    readonly Lock _lock = new();
    // Held from taking the copy to save until it's written, so an older copy can't be written
    // after a newer one. Taken before _lock.
    readonly Lock _saveLock = new();
    readonly Lock _tableLock = new();
    bool _tableReady;

    public string Path { get; } = System.IO.Path.Combine(root, DbPath);

    /// <summary>After players were added, changed, deleted or reloaded (db_updated).</summary>
    public event Action? DbUpdated;

    // =====================================================
    // LOADING
    // =====================================================
    public void LoadDB()
    {
        try
        {
            var players = ReadDB();
            if (players.Count == 0) players = MigrateLegacyFiles();
            lock (_lock)
                foreach (var (tag, player) in players)
                    _database.TryAdd(tag, player);
            SaveDB();
            DbUpdated?.Invoke();
        }
        catch (Exception e) { _log.LogError(e, "Couldn't load the player database"); }
    }

    /// <summary>The players saved in the database, as {tag: player}.</summary>
    public Dictionary<string, JsonObject> ReadDB()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM players";
        using var reader = command.ExecuteReader();
        var players = new Dictionary<string, JsonObject>();
        while (reader.Read())
        {
            var row = Row(reader);
            players[Str(row["tag"]) ?? ""] = RowToPlayer(row);
        }
        return players;
    }

    JsonObject RowToPlayer(Dictionary<string, object?> row)
    {
        // Unset fields are left out, like they were in the JSON file
        var player = new JsonObject();
        foreach (var field in Fields)
        {
            if (row.GetValueOrDefault(field) is not { } value) continue;
            var text = Str(value)!;
            if (!JsonFields.Contains(field)) player[field] = text;
            else
                try
                {
                    if (JsonNode.Parse(text) is { } node) player[field] = node;
                }
                catch (JsonException) { _log.LogError("Player {Tag}: {Field} isn't JSON: {Text}", row["tag"], field, text); }
        }
        // The admin page edits twitter on its own
        return Socials.Normalize(player);
    }

    /// <summary>Loads the players again after the database was edited elsewhere (the admin page).
    /// Fields that aren't saved are kept.</summary>
    public void ReloadDB()
    {
        Dictionary<string, JsonObject> saved;
        try { saved = ReadDB(); }
        catch (Exception e)
        {
            _log.LogError(e, "Couldn't read the player database");
            return;
        }
        lock (_lock)
        {
            foreach (var tag in _database.Keys.Where(t => !saved.ContainsKey(t)).ToList()) _database.Remove(tag);
            foreach (var (tag, player) in saved)
            {
                if (!_database.TryGetValue(tag, out var entry)) _database[tag] = player;
                else
                {
                    foreach (var field in Fields) entry.Remove(field);
                    foreach (var (k, v) in player) entry[k] = v?.DeepClone();
                }
            }
        }
        DbUpdated?.Invoke();
    }

    // =====================================================
    // IMPORT AND EXPORT
    // =====================================================
    /// <summary>Imports local_players.json (or the older local_players.csv) into an empty
    /// database. The file is kept, renamed to .bak.</summary>
    public Dictionary<string, JsonObject> MigrateLegacyFiles()
    {
        var players = new Dictionary<string, JsonObject>();
        string path;
        if (File.Exists(System.IO.Path.Combine(root, LegacyJsonPath)))
        {
            path = System.IO.Path.Combine(root, LegacyJsonPath);
            _log.LogInformation("Importing the player database from local_players.json");
            players = ReadJSON(path);
        }
        else if (File.Exists(System.IO.Path.Combine(root, LegacyCsvPath)))
        {
            path = System.IO.Path.Combine(root, LegacyCsvPath);
            _log.LogInformation("Importing from the previous version of the player database");
            var rows = ReadCsv(File.ReadAllText(path, Encoding.UTF8)).ToList();
            foreach (var values in rows.Skip(1))
            {
                var player = new JsonObject();
                for (var i = 0; i < rows[0].Count; i++) player[rows[0][i]] = i < values.Count ? values[i] : null;
                var tag = GetTag(player);
                if (players.ContainsKey(tag)) continue;
                players[tag] = player;
                try { player["mains"] = JsonNode.Parse((string?)player["mains"] ?? "{}"); }
                catch (JsonException)
                {
                    player["mains"] = new JsonObject();
                    _log.LogError("No mains found for: {Tag}", tag);
                }
            }
        }
        else return players;

        WriteDB(players);

        var backup = path + ".bak";
        if (File.Exists(backup)) backup = $"{path}.{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}.bak";
        try
        {
            File.Move(path, backup);
            _log.LogInformation("Imported {Count} players, the old file is now {Backup}", players.Count, backup);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _log.LogError(e, "Couldn't rename {Path}", path); }
        return players;
    }

    /// <summary>Players from a JSON file in the format of local_players.json.</summary>
    public Dictionary<string, JsonObject> ReadJSON(string path)
    {
        var players = new Dictionary<string, JsonObject>();
        var list = JsonNode.Parse(File.ReadAllBytes(path)) as JsonArray ?? [];
        var objects = list.OfType<JsonObject>().ToList();
        list.Clear();
        foreach (var player in objects)
        {
            var tag = GetTag(player);
            if (tag == "" || players.ContainsKey(tag)) continue;
            if (player["mains"] is JsonValue v && v.GetValueKind() == JsonValueKind.String)
                try { player["mains"] = JsonNode.Parse(v.GetValue<string>()); }
                catch (JsonException)
                {
                    player["mains"] = new JsonObject();
                    _log.LogError("No mains found for: {Tag}", tag);
                }
            players[tag] = Socials.Normalize(player);
        }
        return players;
    }

    /// <summary>Adds the players of a local_players.json file. Returns how many.</summary>
    public int ImportJSON(string path)
    {
        var players = ReadJSON(path).Values.ToList();
        AddPlayers(players);
        return players.Count;
    }

    /// <summary>Saves the players to a file in the format of local_players.json.</summary>
    public void ExportJSON(string path)
    {
        var list = new JsonArray([.. Snapshot().Values.Select(p =>
            new JsonObject(p.Where(f => Fields.Contains(f.Key)).Select(f => KeyValuePair.Create(f.Key, f.Value?.DeepClone()))))]);
        File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(list, Json.Indented));
    }

    // =====================================================
    // EDITING PLAYERS
    // =====================================================
    /// <summary>Adds the players, or merges them into the ones with the same tag. With
    /// overwrite, a player replaces the saved one, but for the mains of other games.</summary>
    public void AddPlayers(IEnumerable<JsonObject?> players, bool overwrite = false)
    {
        var list = players.OfType<JsonObject>().Select(p => p.DeepClone().AsObject()).ToList();
        _log.LogInformation("Adding players to DB: {Count}", list.Count);
        lock (_lock)
            foreach (var player in list) AddPlayer(player, overwrite);
        SaveDB();
        DbUpdated?.Invoke();
    }

    /// <summary>Adds or merges one player. With _lock held.</summary>
    void AddPlayer(JsonObject player, bool overwrite)
    {
        // The same key every lookup and the saved rows use
        var tag = GetTag(player);
        if (tag.Trim() == "")
        {
            _log.LogWarning("Not adding a player without a tag: {Player}", player.ToJsonString());
            return;
        }
        Socials.Normalize(player);

        if (overwrite)
        {
            if (_database.TryGetValue(tag, out var saved) && player["mains"] is JsonObject incoming && saved["mains"] is JsonObject mains)
            {
                var merged = mains.DeepClone().AsObject();
                foreach (var (game, list) in incoming) merged[game] = list?.DeepClone();
                player["mains"] = merged;
            }
            _database[tag] = player;
            return;
        }

        var incomingMains = player["mains"] as JsonObject ?? [];
        if (!_database.TryGetValue(tag, out var entry))
        {
            foreach (var (_, list) in incomingMains)
                foreach (var main in list as JsonArray ?? [])
                    if (main is JsonArray { Count: 1 } m) m.Add(0);
            _database[tag] = player;
            return;
        }

        var dbMains = entry["mains"] switch
        {
            JsonObject o => o.DeepClone().AsObject(),
            JsonValue v when v.GetValueKind() == JsonValueKind.String => JsonNode.Parse(v.GetValue<string>()) as JsonObject ?? [],
            _ => [],
        };
        foreach (var (game, list) in incomingMains)
        {
            // Each game's own list: one shared by every game gave each game the mains of the ones before it too
            var newMains = new JsonArray();
            foreach (var main in list as JsonArray ?? [])
            {
                if (main is JsonArray { Count: 1 } m)
                {
                    var found = (dbMains[game] as JsonArray ?? []).OfType<JsonArray>()
                        .FirstOrDefault(d => d.Count > 1 && Json.SameValue(d[0], m[0]));
                    m.Add(found is null ? 0 : found[1]?.DeepClone());
                }
                newMains.Add(main?.DeepClone());
            }
            dbMains[game] = newMains;
        }

        // Merged platform by platform, so accounts typed in by hand aren't lost when start.gg doesn't know them
        var dbSocials = Socials.Get(entry);
        var incomingSocials = Socials.Get(player);
        JsonObject socials;
        if (settings.Get("general.disable_overwrite", false))
        {
            var kept = player.DeepClone().AsObject();
            foreach (var (k, v) in entry) kept[k] = v?.DeepClone();
            _database[tag] = entry = kept;
            socials = Socials.Merge(incomingSocials, dbSocials);
        }
        else
        {
            foreach (var (k, v) in player) entry[k] = v?.DeepClone();
            socials = Socials.Merge(dbSocials, incomingSocials);
        }
        entry["mains"] = dbMains;
        if (socials.Count > 0 || entry.ContainsKey("socials"))
        {
            entry["twitter"] = (string?)socials["twitter"] ?? "";
            entry["socials"] = socials;
        }
    }

    /// <summary>Saves an edited player, which may have been renamed. oldTag is the tag the player
    /// was saved under, or null for a new player. Fields the editor doesn't know about (id,
    /// avatar, seed...) are kept. Returns the player's new tag, or null if the new tag is empty
    /// or already used by another player.</summary>
    public string? UpdatePlayer(string? oldTag, JsonObject player)
    {
        var newTag = GetTag(player);
        if (newTag == "") return null;
        lock (_lock)
        {
            if (newTag != oldTag && _database.ContainsKey(newTag)) return null;
            var entry = oldTag is not null && _database.TryGetValue(oldTag, out var old) ? old.DeepClone().AsObject() : [];
            foreach (var (k, v) in player) entry[k] = v?.DeepClone();
            entry["prefix"] = Text(entry["prefix"]).Trim();
            entry["gamerTag"] = Text(entry["gamerTag"]).Trim();
            Socials.Normalize(entry);
            if (oldTag is not null && oldTag != newTag) _database.Remove(oldTag);
            _database[newTag] = entry;
        }
        SaveDB();
        DbUpdated?.Invoke();
        return newTag;
    }

    public void DeletePlayer(string tag) => DeletePlayers([tag]);

    public void DeletePlayers(IEnumerable<string> tags)
    {
        lock (_lock)
            foreach (var tag in tags) _database.Remove(tag);
        SaveDB();
        DbUpdated?.Invoke();
    }

    // =====================================================
    // LOOKUPS
    // =====================================================
    /// <summary>The key a player is saved under: prefix + gamerTag, or just gamerTag.</summary>
    public static string GetTag(JsonObject player) => Tags.MakeTag(Text(player["prefix"]), Text(player["gamerTag"]));

    static string Text(JsonNode? node) => node is null ? "" : Json.PyText(node);

    /// <summary>A copy of the player saved under tag (prefix + gamerTag), or null.</summary>
    public JsonObject? GetPlayer(string tag)
    {
        lock (_lock) return _database.TryGetValue(tag, out var player) ? player.DeepClone().AsObject() : null;
    }

    public bool HasPlayer(string tag)
    {
        lock (_lock) return _database.ContainsKey(tag);
    }

    public int Count
    {
        get { lock (_lock) return _database.Count; }
    }

    /// <summary>A copy of every player, {tag: player}, safe to go through while other threads add players.</summary>
    public Dictionary<string, JsonObject> Snapshot()
    {
        lock (_lock) return _database.ToDictionary(p => p.Key, p => p.Value.DeepClone().AsObject());
    }

    /// <summary>A copy of the first player whose gamerTag is tag, ignoring case, or null.</summary>
    public JsonObject? GetPlayerFromTag(string tag)
    {
        lock (_lock)
            return _database.Values.FirstOrDefault(p => string.Equals(Text(p["gamerTag"]), tag, StringComparison.OrdinalIgnoreCase))
                ?.DeepClone().AsObject();
    }

    // =====================================================
    // SAVING
    // =====================================================
    public void SaveDB()
    {
        try
        {
            // The copy is taken and written under _saveLock: two threads saving at once write in
            // the order they copied, so the one with the older copy can't delete rows the newer one added
            lock (_saveLock)
            {
                var players = new Dictionary<string, JsonObject>();
                foreach (var player in Snapshot().Values) players[GetTag(player)] = player;
                WriteDB(players);
            }
        }
        catch (Exception e) { _log.LogError(e, "Couldn't save the player database"); }
    }

    /// <summary>Makes the database hold exactly players ({tag: player}), in a single transaction.
    /// Only rows that changed are written.</summary>
    public void WriteDB(IReadOnlyDictionary<string, JsonObject> players)
    {
        lock (_saveLock)
        {
            using var connection = Open();
            using var transaction = connection.BeginTransaction();
            var rows = new Dictionary<string, (long Id, Dictionary<string, object?> Values)>();
            using (var select = connection.CreateCommand())
            {
                select.CommandText = "SELECT * FROM players";
                using var reader = select.ExecuteReader();
                while (reader.Read())
                {
                    var values = Row(reader);
                    rows[Str(values["tag"]) ?? ""] = (Convert.ToInt64(values["id"], CultureInfo.InvariantCulture), values);
                }
            }

            var writes = new List<(long? Id, Dictionary<string, string?> Values)>();
            foreach (var (tag, player) in players)
            {
                if (tag == "")
                {
                    _log.LogWarning("Not saving a player without a tag: {Player}", player.ToJsonString());
                    continue;
                }
                var values = Fields.ToDictionary(f => f, f => ColumnValue(f, player[f]));
                // As PlayerDBModels' before_insert/before_update: the tag follows prefix and gamerTag
                values["prefix"] = (values["prefix"] ?? "").Trim();
                values["gamerTag"] = (values["gamerTag"] ?? "").Trim();
                values["tag"] = Tags.MakeTag(values["prefix"], values["gamerTag"]);
                if (rows.Remove(tag, out var row))
                {
                    if (values.Any(v => Str(row.Values.GetValueOrDefault(v.Key)) != v.Value))
                        writes.Add((row.Id, values));
                }
                else writes.Add((null, values));
            }

            // Players no longer in the DB, renamed players' old tags included. First, so a tag
            // they leave is free for the others.
            foreach (var row in rows.Values) Execute(connection, "DELETE FROM players WHERE id = $id", new() { ["$id"] = row.Id });
            var columns = Fields.Append("tag").ToList();
            foreach (var (id, values) in writes)
            {
                var parameters = columns.ToDictionary(c => "$" + c, c => (object?)values[c]);
                if (id is null)
                    Execute(connection, $"INSERT INTO players ({string.Join(", ", columns.Select(c => $"\"{c}\""))}) VALUES ({string.Join(", ", parameters.Keys)})", parameters);
                else
                {
                    parameters["$id"] = id;
                    Execute(connection, $"UPDATE players SET {string.Join(", ", columns.Select(c => $"\"{c}\" = ${c}"))} WHERE id = $id", parameters);
                }
            }
            transaction.Commit();
        }
    }

    /// <summary>A field as SQLModel saves it: JSON for mains and socials ("null" when unset),
    /// text for the others.</summary>
    static string? ColumnValue(string field, JsonNode? value)
    {
        if (!JsonFields.Contains(field)) return value is null ? null : Json.PyText(value);
        if (value is JsonValue v && v.GetValueKind() == JsonValueKind.String)
            try { value = JsonNode.Parse(v.GetValue<string>()); }
            catch (JsonException) { value = new JsonObject(); }
        return PyJson(value);
    }

    static Dictionary<string, object?> Row(SqliteDataReader reader) =>
        Enumerable.Range(0, reader.FieldCount).ToDictionary(reader.GetName, i => reader.IsDBNull(i) ? null : reader.GetValue(i));

    static string? Str(object? value) => value is null ? null : Convert.ToString(value, CultureInfo.InvariantCulture);

    static void Execute(SqliteConnection connection, string sql, Dictionary<string, object?>? parameters = null)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters ?? []) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    /// <summary>A connection to the database, its table created on first use.</summary>
    SqliteConnection Open()
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
        // Not pooled, so the file isn't kept open between uses
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path, Pooling = false }.ToString());
        connection.Open();
        lock (_tableLock)
        {
            if (_tableReady) return connection;
            var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT name FROM pragma_table_info('players')";
                using var reader = command.ExecuteReader();
                while (reader.Read()) existing.Add(reader.GetString(0));
            }
            if (existing.Count == 0)
            {
                Execute(connection, CreateTableSql);
                Execute(connection, CreateIndexSql);
            }
            else
            {
                // Columns added to the table since the database was created
                foreach (var field in Fields.Where(f => !existing.Contains(f)))
                    Execute(connection, $"ALTER TABLE \"players\" ADD COLUMN \"{field}\" {(JsonFields.Contains(field) ? "JSON" : "VARCHAR")}");
            }
            _tableReady = true;
        }
        return connection;
    }

    /// <summary>JSON as Python's json.dumps writes it, as SQLAlchemy saves JSON columns:
    /// ", " and ": " separators, non-ASCII as \u escapes.</summary>
    public static string PyJson(JsonNode? node)
    {
        var b = new StringBuilder();
        Write(node);
        return b.ToString();

        void Write(JsonNode? n)
        {
            switch (n)
            {
                case null: b.Append("null"); break;
                case JsonObject o:
                    b.Append('{');
                    var first = true;
                    foreach (var (k, v) in o)
                    {
                        if (!first) b.Append(", ");
                        first = false;
                        String(k);
                        b.Append(": ");
                        Write(v);
                    }
                    b.Append('}');
                    break;
                case JsonArray a:
                    b.Append('[');
                    for (var i = 0; i < a.Count; i++)
                    {
                        if (i > 0) b.Append(", ");
                        Write(a[i]);
                    }
                    b.Append(']');
                    break;
                case JsonValue v:
                    switch (v.GetValueKind())
                    {
                        case JsonValueKind.String: String(v.GetValue<string>()); break;
                        case JsonValueKind.True: b.Append("true"); break;
                        case JsonValueKind.False: b.Append("false"); break;
                        case JsonValueKind.Number: b.Append(Json.PyText(v)); break;
                        default: b.Append("null"); break;
                    }
                    break;
            }
        }

        void String(string s)
        {
            b.Append('"');
            foreach (var c in s)
                b.Append(c switch
                {
                    '"' => "\\\"",
                    '\\' => "\\\\",
                    '\n' => "\\n",
                    '\r' => "\\r",
                    '\t' => "\\t",
                    '\b' => "\\b",
                    '\f' => "\\f",
                    _ when c < ' ' || c > '~' => $"\\u{(int)c:x4}",
                    _ => c.ToString(),
                });
            b.Append('"');
        }
    }

    /// <summary>The rows of a CSV file as Python's csv module reads it with quotechar "'".</summary>
    static IEnumerable<List<string>> ReadCsv(string text)
    {
        var row = new List<string>();
        var field = new StringBuilder();
        bool quoted = false, start = true;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c != '\'') field.Append(c);
                else if (i + 1 < text.Length && text[i + 1] == '\'') field.Append(text[++i]);
                else quoted = false;
                continue;
            }
            if (c == '\'' && start) (quoted, start) = (true, false);
            else if (c is ',' or '\n' or '\r')
            {
                row.Add(field.ToString());
                field.Clear();
                start = true;
                if (c == ',') continue;
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                // Blank lines are skipped
                if (row is not [""]) yield return row;
                row = [];
            }
            else
            {
                field.Append(c);
                start = false;
            }
        }
        if (field.Length > 0 || row.Count > 0)
        {
            row.Add(field.ToString());
            yield return row;
        }
    }
}
