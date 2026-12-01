using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using HyperDrive.Core.Helpers;

namespace HyperDrive.App.Controls;

/// <summary>
/// The questions the player database and player media ask (QMessageBox, QInputDialog,
/// QFileDialog), and the files dropped on them. Tests answer through <see cref="Answer"/> and
/// <see cref="TextAnswer"/> instead of a dialog.
/// </summary>
public static class Ask
{
    /// <summary>Answers questions without showing them: (title, text) → the button ("Yes", "Save"...).</summary>
    public static Func<string, string, string?>? Answer { get; set; }
    /// <summary>Answers text questions without showing them: (title, default) → the text, null to cancel.</summary>
    public static Func<string, string, string?>? TextAnswer { get; set; }

    /// <summary>Asks with these buttons (untranslated: "Yes", "No", "Save", "Discard", "Cancel",
    /// "OK"); the one clicked, or null when closed.</summary>
    public static async Task<string?> Question(Control from, string title, string text, params string[] buttons)
    {
        if (Answer is not null) return Answer(title, text);
        if (TopLevel.GetTopLevel(from) is not Window owner) return null;
        string? result = null;
        var window = Dialog(title);
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        foreach (var name in buttons)
        {
            var button = new Button { Content = Tr.App(name), IsDefault = name == buttons[0], IsCancel = name is "No" or "Cancel" };
            if (name == buttons[0]) button.Classes.Add("accent");
            button.Click += (_, _) => { result = name; window.Close(); };
            row.Children.Add(button);
        }
        window.Content = new StackPanel
        {
            Spacing = 16, Margin = new Thickness(16),
            Children = { new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap }, row },
        };
        await window.ShowDialog(owner);
        return result;
    }

    public static async Task<bool> YesNo(Control from, string title, string text) =>
        await Question(from, title, text, "Yes", "No") == "Yes";

    public static Task Error(Control from, string message) => Question(from, Tr.App("Player media"), message, "OK");

    /// <summary>A line of text, or null when cancelled.</summary>
    public static async Task<string?> Text(Control from, string title, string label, string text)
    {
        if (TextAnswer is not null) return TextAnswer(title, text);
        return TopLevel.GetTopLevel(from) is Window owner ? await Views.InputDialog.Ask(owner, title, label, text) : null;
    }

    static Window Dialog(string title) => new()
    {
        Title = title, SizeToContent = SizeToContent.WidthAndHeight, CanResize = false, MaxWidth = 520,
        WindowStartupLocation = WindowStartupLocation.CenterOwner,
    };

    /// <summary>Asks before replacing a file (a path from the program's folder).</summary>
    public static async Task<bool> Overwrite(Control from, MediaHelper media, string path) =>
        !File.Exists(media.Full(path)) || await YesNo(from, Tr.App("Replace file"),
            string.Format(Tr.App("{0} already exists. Replace it?"), Path.GetFileName(path)));

    // =====================================================
    // FILES
    // =====================================================
    public static FilePickerFileType Images => new(Tr.App("Images")) { Patterns = [.. MediaHelper.ImageExtensions.Select(e => "*" + e)] };

    /// <summary>The local files picked, none when cancelled.</summary>
    public static async Task<List<string>> OpenFiles(Control from, string title, bool many, params FilePickerFileType[] types)
    {
        if (TopLevel.GetTopLevel(from)?.StorageProvider is not { } storage) return [];
        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title, AllowMultiple = many, FileTypeFilter = types.Length > 0 ? types : null,
        });
        return [.. files.Select(f => f.TryGetLocalPath()).OfType<string>()];
    }

    /// <summary>Opens a folder of the program's in the file manager, making it first.</summary>
    public static void OpenFolder(Control from, string fullPath)
    {
        Directory.CreateDirectory(fullPath);
        _ = TopLevel.GetTopLevel(from)?.Launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(fullPath));
    }

    /// <summary>Accepts local files dropped on control, and passes their paths to dropped
    /// (FileDropFilter). With imagesOnly, only images.</summary>
    public static void OnFilesDropped(Control control, Action<List<string>> dropped, bool imagesOnly = false, Func<bool>? enabled = null)
    {
        List<string> Paths(DragEventArgs e) => enabled?.Invoke() == false ? [] : [.. (e.DataTransfer.TryGetFiles() ?? [])
            .Select(f => f.TryGetLocalPath()).OfType<string>()
            .Where(p => File.Exists(p) && (!imagesOnly || MediaHelper.IsImage(p)))];
        DragDrop.SetAllowDrop(control, true);
        void Over(object? _, DragEventArgs e) => e.DragEffects = Paths(e).Count > 0 ? DragDropEffects.Copy : DragDropEffects.None;
        control.AddHandler(DragDrop.DragEnterEvent, Over);
        control.AddHandler(DragDrop.DragOverEvent, Over);
        control.AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            var paths = Paths(e);
            if (paths.Count == 0) return;
            e.Handled = true;
            dropped(paths);
        });
    }
}

/// <summary>Following what a text field holds as soon as it's set: TextChanged comes later, once
/// the code that set it is over.</summary>
public static class TextFields
{
    public static void OnTextSet(this TextBox box, Action changed) =>
        box.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) changed(); };

    public static void OnTextSet(this AutoCompleteBox box, Action changed) =>
        box.PropertyChanged += (_, e) => { if (e.Property == AutoCompleteBox.TextProperty) changed(); };
}
