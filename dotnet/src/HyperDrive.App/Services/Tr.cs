using Avalonia.Markup.Xaml;
using HyperDrive.Core.Locale;

namespace HyperDrive.App;

/// <summary>The program's text in its language, from the Qt Linguist .ts files: Tr.T("app",
/// "Scoreboard") in code, {app:Tr Scoreboard} in XAML ("app" context unless Context is given).
/// The language is read at startup; changing it takes effect on the next start, as in Python.</summary>
public static class Tr
{
    public static Translations? Source { get; set; }

    public static string T(string context, string text, int n = -1) => Source?.Translate(context, text, null, n) ?? text;
    public static string App(string text) => T("app", text);
}

public sealed class TrExtension(string text) : MarkupExtension
{
    public string Context { get; set; } = "app";

    public override object ProvideValue(IServiceProvider serviceProvider) => Tr.T(Context, text);
}
