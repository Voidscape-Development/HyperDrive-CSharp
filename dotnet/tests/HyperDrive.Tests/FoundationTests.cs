using System.Text.Json.Nodes;
using HyperDrive.Core;
using HyperDrive.Core.Locale;
using HyperDrive.Core.Players;
using HyperDrive.Core.Tournament;

namespace HyperDrive.Tests;

/// <summary>The repository's root, for its assets and src/i18n.</summary>
public static class Repo
{
    public static readonly string Root = FindRoot(AppContext.BaseDirectory);

    static string FindRoot(string dir) =>
        Directory.Exists(Path.Combine(dir, "assets")) && Directory.Exists(Path.Combine(dir, "src", "i18n"))
            ? dir : FindRoot(Path.GetDirectoryName(dir) ?? throw new DirectoryNotFoundException("Repository root"));

    /// <summary>The locale and countries of the repository, with settings in a temp folder.</summary>
    public static (LocaleService Locale, Countries Countries) Load(TempDir dir, string language = "en-US")
    {
        var settings = new SettingsManager(Path.Combine(dir.Path, "settings.json"));
        settings.Load();
        var locale = new LocaleService(Root, settings);
        locale.Load([language]);
        var countries = new Countries(Root, locale);
        countries.Load();
        return (locale, countries);
    }
}

public class FoundationTests
{
    [Fact]
    public void PlacementRoundsMatchPython()
    {
        int[] de = [1, 2, 3, 4, 5, 7, 9, 13, 17, 25, 33, 49, 65];
        Assert.Equal(Enumerable.Range(0, 13), de.Select(x => SeedPerformance.PlacementRounds(SeedPerformance.DoubleElimination, x)));
        int[] se = [1, 2, 3, 5, 9, 17, 33];
        Assert.Equal([0, 0, 1, 2, 3, 4, 5], se.Select(x => SeedPerformance.PlacementRounds(SeedPerformance.SingleElimination, x)));
        Assert.Equal(0, SeedPerformance.PlacementRounds("ROUND_ROBIN", 9));
        Assert.Equal(SeedPerformance.SingleElimination, SeedPerformance.EventBracketType([null, "SINGLE_ELIMINATION", "ROUND_ROBIN"]));
        Assert.Equal(SeedPerformance.DoubleElimination, SeedPerformance.EventBracketType(["ROUND_ROBIN"]));
        Assert.Equal(2, SeedPerformance.SeedPerformanceRating(null, "5", 3));
        Assert.Null(SeedPerformance.SeedPerformanceRating(null, 0, 3));
        Assert.Equal(4, CompletedSets.UpsetFactor(null, 9, 3));
        Assert.Equal(0, CompletedSets.UpsetFactor(null, 3, 9));
    }

    [Fact]
    public void SocialsAndTags()
    {
        var fromStartGG = Socials.FromStartGG(JsonNode.Parse("""
            [{"type":"TWITCH","externalUsername":" tv "},{"type":"TWITTER","externalUsername":"@b"},
             {"type":"mixer","externalUsername":"x"},{"type":"twitch","externalUsername":"other"}]
            """));
        Assert.Equal("""{"twitter":"@b","twitch":"tv"}""", fromStartGG.ToJsonString());
        var player = JsonNode.Parse("""{"twitter":"","socials":{"twitter":"a","zz":"q","Kick":" k "}}""")!.AsObject();
        Assert.Equal("""{"kick":"k","zz":"q"}""", Socials.Get(player).ToJsonString());
        Assert.Equal("https://x.com/b", Socials.Url("twitter", "@b"));
        Assert.Equal("Beast A", Tags.MakeTag(" Beast ", "A "));
        Assert.Equal("A", Tags.MakeTag(null, "A"));
    }

    [Fact]
    public void CountriesAndStates()
    {
        using var dir = new TempDir();
        var (_, countries) = Repo.Load(dir);
        Assert.Equal(250, countries.All.Count);
        var us = countries.GetBasicCountryInfo("US");
        Assert.Equal("./assets/country_flag/us.svg", (string?)us["asset"]);
        Assert.Equal("US", (string?)us["code"]);
        Assert.Empty(countries.GetBasicCountryInfo("??"));
        Assert.Equal("MN", countries.FindState("US", "Aastad"));
        Assert.Equal("CA", countries.FindState("US", "Somewhere, CA"));
        Assert.Equal("SP", countries.FindState("BR", "São Paulo - São Paulo"));
        Assert.Null(countries.FindState("US", "Nowhere"));
    }

    [Fact]
    public void Terms()
    {
        using var dir = new TempDir();
        var (locale, _) = Repo.Load(dir, "pt-BR");
        Assert.Equal("pt-BR", locale.FgTermLocale);
        Assert.NotEmpty(locale.MatchNames);
        Assert.NotEmpty(locale.PhaseNameOptions());
        var options = locale.MatchNameOptions();
        Assert.Contains(options, o => o.Contains('5')); // Best of 5

        var terms = TournamentTerms.Normalize(JsonNode.Parse("""{"match":{"a":"A","b":" "},"custom_phase":[" P ","P",3]}"""));
        Assert.Equal(new Dictionary<string, string> { ["a"] = "A" }, terms.Match);
        Assert.Equal(["P"], terms.CustomPhase);
    }
}
