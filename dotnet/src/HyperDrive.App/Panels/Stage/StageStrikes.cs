using System.Text.Json.Nodes;
using Avalonia.Threading;
using HyperDrive.App.Services;
using HyperDrive.Core;
using HyperDrive.Core.Helpers;
using Microsoft.Extensions.Logging;

namespace HyperDrive.App.Panels.Stage;

/// <summary>
/// The stage strike of each scoreboard and the ruleset editor's state, without its view
/// (ScoreboardStageWidget.py). Each scoreboard strikes with the shared ruleset unless it was
/// given its own. The form is the ruleset being edited (<see cref="EditTarget"/>'s): every change
/// to it is applied to the scoreboards using that ruleset right away.
/// </summary>
public sealed class StageStrikes
{
    public const string StartGGRulesetsUrl = "https://www.start.gg/api/-/gg_api./rulesets";
    const string UserRulesets = "./user_data/rulesets.json";
    const string StartGGRulesetsFile = "./assets/rulesets.json";

    /// <summary>A ruleset that can be loaded: one of the user's or of start.gg's for the game.</summary>
    public sealed record Choice(string Name, bool StartGG, StageRuleset Ruleset);

    readonly AppServices _app;
    readonly Dictionary<int, StageStrikeLogic> _logics = [];
    bool _loadingForm;

    public StageStrikes(AppServices app)
    {
        _app = app;
        StartGGRulesets = Rulesets.ReadList(Path.Combine(app.Root, StartGGRulesetsFile));
        app.Scoreboards.Added += ScoreboardAdded;
        app.Scoreboards.Removed += ScoreboardRemoved;
        app.Scoreboards.NamesChanged += () => Changed?.Invoke();
        app.Games.GameLoaded += () => OnUi(SetupOptions);
        StrikeStateUpdated += n =>
        {
            // The stage strike pages show it (WebServer.ws_ruleset), and the scoreboard its stages
            _app.Server?.BroadcastAction("ruleset", new JsonObject { ["scoreboardNumber"] = n });
            _app.Scoreboards.Get(n)?.GamesEdited();
        };

        app.State.Set("score.ruleset", null);
        // A game may be loaded already
        SetupOptions();
        // The scoreboards made before this
        foreach (var n in app.Scoreboards.Numbers) ScoreboardAdded(n);
    }

    static void OnUi(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess()) action();
        else Dispatcher.UIThread.Post(action);
    }

    /// <summary>The form or the lists changed: the view shows them again.</summary>
    public event Action? Changed;
    /// <summary>A scoreboard's stage strike state changed, with its number.</summary>
    public event Action<int>? StrikeStateUpdated;

    // =====================================================
    // THE FORM
    // =====================================================
    public string Name { get; private set; } = "";
    /// <summary>The stages in the ruleset, by codename, in order.</summary>
    public List<string> Neutral { get; private set; } = [];
    public List<string> Counterpick { get; private set; } = [];
    /// <summary>"none", "dsr" or "mdsr".</summary>
    public string Clause { get; private set; } = "none";
    public List<int> StrikeOrder { get; private set; } = [.. Rulesets.DefaultStrikeOrder];
    /// <summary>"fixed" (BanCount after every game) or "bestOf" (BestOfBans).</summary>
    public string BanMode { get; private set; } = "fixed";
    public int BanCount { get; private set; }
    public List<(int Games, int Bans)> BestOfBans { get; private set; } = [];
    /// <summary>The form was changed since its ruleset was loaded or saved.</summary>
    public bool Dirty { get; private set; }
    /// <summary>Scoreboard whose ruleset the form shows, 0 for the shared one.</summary>
    public int EditTarget { get; private set; }

    /// <summary>The game's stages, sorted by name as in the stage list.</summary>
    public IReadOnlyList<Core.Assets.AssetItem> Stages { get; private set; } = [];

    public string StateOf(string? codename) =>
        codename is null ? Rulesets.Off : Neutral.Contains(codename) ? Rulesets.Neutral : Counterpick.Contains(codename) ? Rulesets.Counterpick : Rulesets.Off;

    public void SetName(string name) => Edit(() => Name = name);

    public void SetClause(string clause) => Edit(() => Clause = clause);

    public void SetStrikeOrder(IEnumerable<int> order) => Edit(() => StrikeOrder = Normalized(order));

    static List<int> Normalized(IEnumerable<int> order) => [.. order.Select(n => Math.Clamp(n, 1, 20)).DefaultIfEmpty(1)];

    public void SetBanCount(int count) => Edit(() => BanCount = Math.Clamp(count, 0, 20));

    public void SetBestOfBans(IEnumerable<(int Games, int Bans)> rows) =>
        Edit(() => BestOfBans = [.. rows.Select(r => (Math.Clamp(r.Games, 1, 99), Math.Clamp(r.Bans, 0, 20)))]);

    /// <summary>Bans the same every set, or by the set's best-of; switching to best-of without any
    /// gives Bo3 and Bo5 the current count.</summary>
    public void SetBanMode(string mode) => Edit(() =>
    {
        if (mode == "bestOf" && BestOfBans.Count == 0) BestOfBans = [(3, BanCount), (5, BanCount)];
        BanMode = mode;
    });

    /// <summary>A best-of after the last one, with its bans.</summary>
    public void AddBestOf()
    {
        var games = Math.Min(BestOfBans.Select(r => r.Games).DefaultIfEmpty(1).Max() + 2, 99);
        SetBestOfBans([.. BestOfBans, (games, BestOfBans.Count > 0 ? BestOfBans[^1].Bans : BanCount)]);
    }

    /// <summary>Puts a stage in the ruleset (neutral, counterpick) or out of it (off). Added stages
    /// are kept in alphabetical order, like the lists were.</summary>
    public void SetStageState(string? codename, string state)
    {
        if (string.IsNullOrEmpty(codename) || StateOf(codename) == state) return;
        Edit(() =>
        {
            Neutral.Remove(codename);
            Counterpick.Remove(codename);
            if (state == Rulesets.Neutral) Neutral = [.. Neutral.Append(codename).OrderBy(DisplayName, StringComparer.CurrentCulture)];
            else if (state == Rulesets.Counterpick) Counterpick = [.. Counterpick.Append(codename).OrderBy(DisplayName, StringComparer.CurrentCulture)];
        });
    }

    /// <summary>What a click does: not used → neutral → counterpick → not used.</summary>
    public void Cycle(string? codename) => SetStageState(codename, StateOf(codename) switch
    {
        Rulesets.Off => Rulesets.Neutral,
        Rulesets.Neutral => Rulesets.Counterpick,
        _ => Rulesets.Off,
    });

    public string DisplayName(string codename) => Stage(codename)?.Text ?? "";

    Core.Assets.AssetItem? Stage(string? codename) => Stages.FirstOrDefault(s => Rulesets.Codename(s.Data) == codename);

    void Edit(Action change)
    {
        change();
        if (!_loadingForm)
        {
            Dirty = true;
            ExportCurrentRuleset();
        }
        Changed?.Invoke();
    }

    // =====================================================
    // VALIDATION
    // =====================================================
    public int UnusedCount => Math.Max(Stages.Count - Neutral.Count - Counterpick.Count, 0);
    public string? StrikeIssue => Rulesets.StrikeIssue(StrikeOrder, Neutral.Count);
    public IReadOnlyList<string> Issues => StrikeIssue is { } issue ? [issue] : [];

    /// <summary>"bad" with issues, "" without stages, else "ok".</summary>
    public string Status => Issues.Count > 0 ? "bad" : Neutral.Count == 0 && Counterpick.Count == 0 ? "" : "ok";

    public string StatusText => Status switch
    {
        "bad" => Issues.Count == 1 ? Tr.App("1 issue to fix") : string.Format(Tr.App("{0} issues to fix"), Issues.Count),
        "" => Tr.App("No stages yet"),
        _ => Tr.App("The current ruleset is valid!"),
    };

    // =====================================================
    // THE CURRENT RULESET
    // =====================================================
    public StageRuleset GetCurrentRuleset(bool forSaving = false)
    {
        List<JsonObject> StagesOf(List<string> codenames) =>
            [.. codenames.Select(Stage).OfType<Core.Assets.AssetItem>().Select(s => s.Data.DeepClone().AsObject())];
        return new()
        {
            Videogame = Text(_app.Games.SelectedGame["codename"]),
            Name = Name,
            NeutralStages = StagesOf(Neutral),
            CounterpickStages = StagesOf(Counterpick),
            UseDSR = Clause == "dsr",
            UseMDSR = Clause == "mdsr",
            BanCount = BanMode == "fixed" ? BanCount : 0,
            BanByMaxGames = BanMode == "fixed" ? [] : BestOfBans.GroupBy(r => r.Games).ToDictionary(g => g.Key.ToString(), g => g.Last().Bans),
            StrikeOrder = [.. StrikeOrder],
        };
    }

    static string Text(JsonNode? node) => node is null ? "" : Json.PyText(node);

    void ExportCurrentRuleset()
    {
        if (_loadingForm) return;
        try
        {
            var ruleset = GetCurrentRuleset();
            if (Custom.ContainsKey(EditTarget))
            {
                Custom[EditTarget] = ruleset;
                ApplyRuleset(EditTarget);
            }
            else
            {
                Shared = ruleset;
                _app.State.Set("score.ruleset", Rulesets.ToState(ruleset));
                foreach (var n in _app.Scoreboards.Numbers.Where(n => !Custom.ContainsKey(n))) ApplyRuleset(n);
            }
        }
        catch (Exception e) { _app.Log.LogError(e, "Exporting the ruleset failed"); }
    }

    void LoadIntoForm(StageRuleset data)
    {
        // Setting the fields would export the half loaded ruleset otherwise
        _loadingForm = true;
        try
        {
            Name = data.Name;
            Clause = data.UseDSR ? "dsr" : data.UseMDSR ? "mdsr" : "none";
            StrikeOrder = data.StrikeOrder.Count > 0 ? Normalized(data.StrikeOrder) : [.. Rulesets.DefaultStrikeOrder];
            // A fixed count when it has one or there's no count by best-of
            var rows = data.BanByMaxGames.Select(p => (Ok: int.TryParse(p.Key, out var g), Games: g, Bans: p.Value))
                .Where(r => r.Ok).Select(r => (r.Games, r.Bans)).OrderBy(r => r.Games).ThenBy(r => r.Bans).ToList();
            BanCount = Math.Clamp(data.BanCount, 0, 20);
            BestOfBans = rows;
            BanMode = data.BanCount == 0 && rows.Count > 0 ? "bestOf" : "fixed";
            List<string> Found(List<JsonObject> stages) =>
                [.. stages.Select(Rulesets.Codename).OfType<string>().Where(c => Stage(c) is not null)];
            Neutral = Found(data.NeutralStages).Distinct().ToList();
            Counterpick = [.. Found(data.CounterpickStages).Distinct().Where(c => !Neutral.Contains(c))];
        }
        finally { _loadingForm = false; }
    }

    // =====================================================
    // STAGE STRIKE LOGIC
    // =====================================================
    public StageRuleset Shared { get; private set; } = new();
    /// <summary>The scoreboards that have a ruleset of their own.</summary>
    public Dictionary<int, StageRuleset> Custom { get; } = [];

    public StageRuleset RulesetFor(int number) => Custom.GetValueOrDefault(number) ?? Shared;

    /// <summary>Scoreboard n's stage strike.</summary>
    public StageStrikeLogic GetLogic(int number)
    {
        if (_logics.TryGetValue(number, out var logic)) return logic;
        logic = new StageStrikeLogic(_app.State, number, n => _app.Scoreboards.Get(n)?.Games, _app.Log);
        logic.StateUpdated += () => StrikeStateUpdated?.Invoke(number);
        _logics[number] = logic;
        logic.SetRuleset(RulesetFor(number));
        return logic;
    }

    /// <summary>Gives the scoreboard its ruleset, restarting its stage strike only if its rules changed.</summary>
    void ApplyRuleset(int number)
    {
        var ruleset = RulesetFor(number);
        if (!_logics.TryGetValue(number, out var logic)) GetLogic(number);
        else if (logic.Ruleset is null || Rulesets.Signature(logic.Ruleset) != Rulesets.Signature(ruleset)) logic.SetRuleset(ruleset);
        else
        {
            // Only its name or game changed
            logic.Ruleset.Name = ruleset.Name;
            logic.Ruleset.Videogame = ruleset.Videogame;
        }
        _app.State.Set($"score.{number}.ruleset", Rulesets.ToState(ruleset));
        StrikeStateUpdated?.Invoke(number);
    }

    /// <summary>Gives the scoreboard being edited a ruleset of its own (a copy of the shared one), or
    /// back the shared one.</summary>
    public void SetOwnRuleset(bool own)
    {
        var target = EditTarget;
        if (target == 0) return;
        if (own) Custom[target] = Rulesets.Copy(Shared);
        else Custom.Remove(target);
        ApplyRuleset(target);
        SetEditTarget(target);
    }

    /// <summary>Restarts the stage strike of the scoreboard being edited, or of every scoreboard.</summary>
    public void ResetStrike()
    {
        foreach (var n in EditTarget != 0 ? [EditTarget] : _app.Scoreboards.Numbers) GetLogic(n).Initialize();
    }

    // =====================================================
    // SCOREBOARDS
    // =====================================================
    /// <summary>Edits scoreboard n's ruleset (its own, or the shared one it uses), 0 for the shared one.</summary>
    public void SetEditTarget(int number)
    {
        EditTarget = _app.Scoreboards.Get(number) is null ? 0 : number;
        LoadIntoForm(EditTarget != 0 ? RulesetFor(EditTarget) : Shared);
        Dirty = false;
        Changed?.Invoke();
    }

    void ScoreboardAdded(int number)
    {
        Custom.Remove(number);
        DropLogic(number);
        ApplyRuleset(number);
        // The previous set's strikes would come back on the next action
        if (_app.Scoreboards.Get(number) is { } scoreboard)
            scoreboard.NewSetLoaded += () => { if (_logics.TryGetValue(number, out var logic)) logic.Initialize(); };
        Changed?.Invoke();
    }

    void ScoreboardRemoved(int number)
    {
        Custom.Remove(number);
        DropLogic(number);
        if (EditTarget == number) SetEditTarget(0);
        Changed?.Invoke();
    }

    void DropLogic(int number) => _logics.Remove(number);

    /// <summary>The address of the stage strike page for the scoreboard being edited, and of the
    /// character select page (each team picks once per score; &amp;team=1 or 2 for one team's).</summary>
    public (string StageStrike, string Characters) WebappUrls(string host)
    {
        var url = $"http://{host}:{_app.Settings.Get("general.webserver_port", 5500)}";
        return (EditTarget != 0 ? $"{url}/stage-strike-app?scoreboard={EditTarget}" : url,
            $"{url}/character-select?scoreboard={(EditTarget != 0 ? EditTarget : 1)}");
    }

    // =====================================================
    // SAVED RULESETS
    // =====================================================
    public List<JsonObject> UserRulesetsData { get; private set; } = [];
    /// <summary>start.gg's rulesets, for every game (LoadRulesets lists them again).</summary>
    public List<JsonObject> StartGGRulesets { get; set; }
    /// <summary>The rulesets for the game: the user's, then start.gg's.</summary>
    public List<Choice> Choices { get; private set; } = [];
    /// <summary>The name of the ruleset picked, "" for none.</summary>
    public string Selected { get; private set; } = "";

    string Game => Text(_app.Games.SelectedGame["codename"]);

    JsonObject? Saved(string name) => UserRulesetsData.FirstOrDefault(r => Text(r["videogame"]) == Game && Text(r["name"]) == name);

    /// <summary>Whether saving updates a saved ruleset (else it saves a new one).</summary>
    public bool IsSaved => Saved(Name) is not null;
    public bool CanSave => Name.Trim() != "";

    /// <summary>Lists the user's rulesets and start.gg's for the game, keeping the one picked.</summary>
    public void LoadRulesets()
    {
        var stages = _app.Games.SelectedGame["stage_to_codename"] as JsonObject ?? [];
        UserRulesetsData = Rulesets.ReadList(Path.Combine(_app.Root, UserRulesets));
        var choices = UserRulesetsData.Where(r => Game != "" && Text(r["videogame"]) == Game)
            .Select(r => new Choice(Text(r["name"]), false, Rulesets.FromSaved(r, ByName(stages)))).ToList();
        var gameId = Text(_app.Games.SelectedGame["smashgg_game_id"]);
        choices.AddRange(StartGGRulesets.Where(r => gameId != "" && Text(r["videogameId"]) == gameId)
            .Select(r => new Choice(Text(r["name"]), true, Rulesets.FromStartGG(r, stages))));
        Choices = choices;
        if (Choices.All(c => c.Name != Selected)) Selected = "";
        Changed?.Invoke();
    }

    // The game's stages by name, with the names the stage list has
    JsonObject ByName(JsonObject stageToCodename) => new(stageToCodename.Select(p =>
        KeyValuePair.Create(p.Key, Stage(Rulesets.Codename(p.Value))?.Data.DeepClone() ?? p.Value?.DeepClone())));

    /// <summary>Loads a ruleset into the form ("" for an empty one).</summary>
    public void Select(string name)
    {
        Selected = Choices.Any(c => c.Name == name) ? name : "";
        LoadRuleset();
    }

    /// <summary>Loads the ruleset picked into the form again, dropping the changes.</summary>
    public void LoadRuleset()
    {
        LoadIntoForm(Choices.FirstOrDefault(c => c.Name == Selected)?.Ruleset ?? new StageRuleset());
        ExportCurrentRuleset();
        Dirty = false;
        Changed?.Invoke();
    }

    public void SaveRuleset()
    {
        if (!CanSave) return;
        if (Saved(Name) is { } found) UserRulesetsData.Remove(found);
        UserRulesetsData.Add(Rulesets.ToSaved(GetCurrentRuleset(forSaving: true)));
        WriteUserRulesets();
        // The saved ruleset is the one picked: reverting goes back to it
        if (Choices.Any(c => c.Name == Name)) Selected = Name;
        Dirty = false;
        Changed?.Invoke();
    }

    public void DeleteRuleset()
    {
        if (Saved(Name) is not { } found) return;
        UserRulesetsData.Remove(found);
        WriteUserRulesets();
    }

    void WriteUserRulesets()
    {
        try { Rulesets.WriteList(Path.Combine(_app.Root, UserRulesets), UserRulesetsData); }
        catch (Exception e) { _app.Log.LogError(e, "Saving the rulesets failed"); }
        LoadRulesets();
    }

    /// <summary>A game was loaded: its stages, rulesets and an empty form. Scoreboards' own
    /// rulesets go, as their stages were the previous game's.</summary>
    void SetupOptions()
    {
        Custom.Clear();
        EditTarget = 0;
        Stages = [.. _app.Games.StageItems.OrderBy(s => s.Text, StringComparer.CurrentCulture)];
        Selected = "";
        LoadRuleset();
        LoadRulesets();
    }

    /// <summary>Downloads start.gg's rulesets to assets/rulesets.json, in the background. Retrying
    /// without a pause hammered start.gg when it was down, so it gives up after a few spaced out
    /// attempts.</summary>
    public async Task DownloadStartGGRulesetsAsync()
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            if (attempt > 0) await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt)));
            try
            {
                using var response = await _app.Http.GetAsync(StartGGRulesetsUrl);
                if (!response.IsSuccessStatusCode) continue;
                var rulesets = JsonNode.Parse(await response.Content.ReadAsStringAsync())?["entities"]?["ruleset"] as JsonArray;
                if (rulesets is null) return;
                await File.WriteAllTextAsync(Path.Combine(_app.Root, StartGGRulesetsFile), rulesets.ToJsonString(Json.Indented));
                var list = rulesets.OfType<JsonObject>().Select(r => r.DeepClone().AsObject()).ToList();
                _app.Log.LogInformation("start.gg rulesets downloaded");
                OnUi(() =>
                {
                    StartGGRulesets = list;
                    LoadRulesets();
                });
                return;
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException or System.Text.Json.JsonException)
            {
                _app.Log.LogWarning("Could not download start.gg rulesets: {Error}", e.Message);
            }
        }
    }
}
