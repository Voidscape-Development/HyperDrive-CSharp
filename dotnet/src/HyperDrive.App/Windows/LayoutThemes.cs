using System.Runtime.CompilerServices;
using Avalonia.Controls;
using HyperDrive.App.Services;
using ThemeStore = HyperDrive.Core.Layouts.LayoutThemes;

namespace HyperDrive.App.Windows;

/// <summary>The layout themes window (LayoutOptions/), in LayoutThemes/.</summary>
public static partial class AppWindows
{
    static readonly ConditionalWeakTable<AppServices, ThemeStore> LayoutThemeStores = [];

    /// <summary>The program's layout themes, loaded from user_data/layout_themes.json the first time,
    /// which also sends the theme in use to the layouts (HyperDrive.py does both at startup).</summary>
    public static ThemeStore LayoutThemes(AppServices app) => LayoutThemeStores.GetValue(app, a =>
    {
        var themes = new ThemeStore(a.Root, a.State, a.Translations, a.Log);
        themes.Load();
        themes.ExportToState();
        return themes;
    });

    public static void OpenLayoutThemes(AppServices app, Window owner) => new LayoutThemeWindow(app, LayoutThemes(app)).Show(owner);
}
