using System.Globalization;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HyperDrive.Core.Locale;

/// <summary>
/// The program's text in its language, read from the Qt Linguist files the team keeps translating
/// (src/i18n/HyperDrive_&lt;lang&gt;.ts) instead of the .qm Qt compiles from them. Translates like
/// QTranslator with lrelease's defaults: obsolete and vanished messages and empty translations
/// are left out, so the source text is shown; unfinished ones that have a translation are kept.
/// </summary>
public sealed class Translations(string root, LocaleService locale, ILogger? logger = null)
{
    readonly ILogger _log = logger ?? NullLogger.Instance;
    Dictionary<(string Context, string Source, string Comment), string[]> _messages = [];

    /// <summary>The language of the file in use ("fr", "pt-BR"), null when there's none.</summary>
    public string? Language { get; private set; }

    /// <summary>The file for a locale: its own ("pt-BR"), else its language's ("fr" for "fr-FR").</summary>
    public string? FileFor(string programLocale)
    {
        var languages = locale.ProgramLanguages();
        var language = languages.FirstOrDefault(l => l == programLocale)
            ?? languages.FirstOrDefault(l => l == programLocale.Split('-')[0]);
        return language is null ? null : Path.Combine(root, "src", "i18n", $"HyperDrive_{language}.ts");
    }

    /// <summary>Loads the translations of LocaleService.ProgramLocale.</summary>
    public void Load()
    {
        var messages = new Dictionary<(string, string, string), string[]>();
        var file = FileFor(locale.ProgramLocale);
        Language = null;
        if (file is not null)
            try
            {
                foreach (var context in XDocument.Load(file).Root!.Elements("context"))
                {
                    var name = (string?)context.Element("name") ?? "";
                    foreach (var message in context.Elements("message"))
                    {
                        var translation = message.Element("translation");
                        if (translation is null || (string?)translation.Attribute("type") is "obsolete" or "vanished") continue;
                        var forms = (string?)message.Attribute("numerus") == "yes"
                            ? translation.Elements("numerusform").Select(f => f.Value).ToArray()
                            : [translation.Value];
                        if (forms.Length == 0 || forms.All(f => f == "")) continue;
                        messages.TryAdd((name, (string?)message.Element("source") ?? "", (string?)message.Element("comment") ?? ""), forms);
                    }
                }
                Language = Path.GetFileNameWithoutExtension(file)["HyperDrive_".Length..];
            }
            catch (Exception e) { _log.LogError(e, "Could not read the translations {File}", file); }
        _messages = messages;
    }

    /// <summary>QCoreApplication.translate: the translation of source in context, or source. With
    /// n, picks the plural form and replaces %n with n.</summary>
    public string Translate(string context, string source, string? disambiguation = null, int n = -1)
    {
        if (!_messages.TryGetValue((context, source, disambiguation ?? ""), out var forms)
            && (disambiguation ?? "") != "")
            _messages.TryGetValue((context, source, ""), out forms);
        var text = forms is null ? source : forms[Math.Min(PluralForm(n), forms.Length - 1)];
        if (text == "") text = source;
        return n >= 0 ? text.Replace("%n", n.ToString(CultureInfo.InvariantCulture)) : text;
    }

    // Two forms, singular and plural, as in most of the program's languages; French and Brazilian
    // Portuguese use the singular for 0 too. Languages without plurals have a single form.
    int PluralForm(int n) => n < 0 ? 0 : Language is "fr" or "pt-BR" ? (n > 1 ? 1 : 0) : (n == 1 ? 0 : 1);
}
