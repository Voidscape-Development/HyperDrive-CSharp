using HyperDrive.Core.Locale;

namespace HyperDrive.Tests;

/// <summary>The program's text, from the translation files in src/i18n.</summary>
public class TranslationsTests
{
    static Translations Load(TempDir dir, string language)
    {
        var (locale, _) = Repo.Load(dir, language);
        var translations = new Translations(Repo.Root, locale);
        translations.Load();
        return translations;
    }

    [Fact]
    public void TranslatesByContextAndSource()
    {
        using var dir = new TempDir();
        // fr-FR has no file of its own: French's
        var fr = Load(dir, "fr-FR");
        Assert.Equal("fr", fr.Language);
        Assert.Equal("À propos du programme", fr.Translate("About", "About"));
        // Entities decoded; the same text in another context has its own translation
        Assert.Equal("Nom de l'Équipe", fr.Translate("Form", "Team Name"));
        Assert.Equal("Échanger les équipes", fr.Translate("settings.hotkeys", "Swap teams"));
        // Obsolete: not translated
        Assert.Equal("Team Name", fr.Translate("app", "Team Name"));
        // Unfinished: kept when there's a translation (lrelease's default), else the source text
        Assert.Equal("Nom du Règlement", fr.Translate("app", "Ruleset Name"));
        Assert.Equal("Source code", fr.Translate("About", "Source code"));
        // Unknown text or context
        Assert.Equal("Nothing like this", fr.Translate("About", "Nothing like this"));
        Assert.Equal("About", fr.Translate("NoSuchContext", "About"));
    }

    [Fact]
    public void PicksTheFileLikeLocaleService()
    {
        using var dir = new TempDir();
        Assert.Equal("pt-BR", Load(dir, "pt-BR").Language);
        Assert.Equal("pt-PT", Load(dir, "pt-PT").Language);
        Assert.Equal("zh-TW", Load(dir, "zh-TW").Language);
        Assert.Equal("de", Load(dir, "de-AT").Language);
        // No translation for the OS's language: English
        var none = Load(dir, "xx-YY");
        Assert.Equal("en", none.Language);
        Assert.Equal("About", none.Translate("About", "About"));
    }

    [Fact]
    public void EveryFileLoads()
    {
        using var dir = new TempDir();
        var (locale, _) = Repo.Load(dir);
        Assert.NotEmpty(locale.ProgramLanguages());
        foreach (var language in locale.ProgramLanguages())
        {
            var translations = Load(dir, language);
            Assert.Equal(language, translations.Language);
            if (language != "en") Assert.NotEqual("About", translations.Translate("About", "About"));
        }
    }

    [Fact]
    public void Plurals()
    {
        using var dir = new TempDir();
        // A copy of the files LocaleService reads, with a French file with plurals
        var i18n = Directory.CreateDirectory(Path.Combine(dir.Path, "src", "i18n")).FullName;
        Directory.CreateDirectory(Path.Combine(dir.Path, "assets"));
        Directory.CreateDirectory(Path.Combine(i18n, "tournament_term"));
        File.Copy(Path.Combine(Repo.Root, "src", "i18n", "mapping.json"), Path.Combine(i18n, "mapping.json"));
        File.Copy(Path.Combine(Repo.Root, "assets", "data_countries.json"), Path.Combine(dir.Path, "assets", "data_countries.json"));
        File.Copy(Path.Combine(Repo.Root, "src", "i18n", "tournament_term", "en.json"), Path.Combine(i18n, "tournament_term", "en.json"));
        File.WriteAllText(Path.Combine(i18n, "HyperDrive_fr.ts"), """
            <?xml version="1.0" encoding="utf-8"?>
            <!DOCTYPE TS>
            <TS version="2.1" language="fr_FR">
            <context>
                <name>app</name>
                <message numerus="yes">
                    <source>%n set(s)</source>
                    <translation><numerusform>%n match</numerusform><numerusform>%n matchs</numerusform></translation>
                </message>
                <message>
                    <source>Open</source>
                    <comment>file</comment>
                    <translation>Ouvrir</translation>
                </message>
            </context>
            </TS>
            """);
        var settings = new HyperDrive.Core.SettingsManager(Path.Combine(dir.Path, "settings.json"));
        settings.Load();
        var locale = new LocaleService(dir.Path, settings);
        locale.Load(["fr-FR"]);
        var translations = new Translations(dir.Path, locale);
        translations.Load();
        Assert.Equal("0 match", translations.Translate("app", "%n set(s)", n: 0));
        Assert.Equal("1 match", translations.Translate("app", "%n set(s)", n: 1));
        Assert.Equal("3 matchs", translations.Translate("app", "%n set(s)", n: 3));
        Assert.Equal("3 other(s)", translations.Translate("app", "%n other(s)", n: 3));
        // Disambiguation
        Assert.Equal("Ouvrir", translations.Translate("app", "Open", "file"));
        Assert.Equal("Open", translations.Translate("app", "Open"));
    }
}
