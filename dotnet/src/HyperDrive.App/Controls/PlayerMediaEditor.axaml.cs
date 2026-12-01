using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using HyperDrive.App.Services;
using HyperDrive.Core.Helpers;

namespace HyperDrive.App.Controls;

/// <summary>
/// A person's avatar, sponsor logos and custom data, by sponsor and tag (PlayerMediaTabs.py's
/// PlayerMediaTab, without its list of people). Works for anyone, saved in the player database or
/// not. Files are where MediaHelper and DynamicExport look for them, in user_data.
/// </summary>
public partial class PlayerMediaEditor : UserControl
{
    // The files edited as text: DynamicExport's text files, and JSON
    static readonly string[] TextExtensions = [".txt", ".csv", ".xml", ".html", ".md", ".json"];

    /// <summary>A custom data file: its name and path from the program's folder.</summary>
    public sealed record FileItem(string Name, string Path)
    {
        public override string ToString() => Name;
    }

    readonly AppServices _app;
    readonly ImagePreview _avatarPreview = new(160, Tr.App("No avatar.\nDrop an image here."));
    readonly ImagePreview _filePreview = new(220);
    readonly DispatcherTimer _reloadTimer = new() { Interval = TimeSpan.FromMilliseconds(300) };
    bool _loadingText, _selecting;

    /// <summary>The file whose text is edited (a path from the program's folder), or null.</summary>
    public string? EditingFile { get; private set; }
    /// <summary>The edited text isn't saved.</summary>
    public bool Dirty { get; private set; }

    MediaHelper Media => _app.Media;

    public PlayerMediaEditor() : this(null!) { }

    public PlayerMediaEditor(AppServices app)
    {
        _app = app;
        InitializeComponent();
        if (app is null) return;
        AvatarHolder.Children.Add(_avatarPreview);
        PreviewHolder.Children.Add(_filePreview);
        FileList.ItemTemplate = new FuncDataTemplate<FileItem>((item, _) => FileRow(item));

        // Reloads once typing stops
        _reloadTimer.Tick += (_, _) =>
        {
            _reloadTimer.Stop();
            _ = LoadPerson();
        };
        SponsorBox.OnTextSet(() => Typed());
        TagBox.OnTextSet(() => Typed());

        Ask.OnFilesDropped(_avatarPreview, paths => _ = SetAvatar(paths[0]), imagesOnly: true, enabled: () => Person().Name != "");
        Ask.OnFilesDropped(FileList, paths => _ = AddFiles(paths), enabled: () => Person().Name != "");
        AvatarChooseButton.Click += async (_, _) =>
        {
            if ((await Ask.OpenFiles(this, Tr.App("Choose an avatar"), false, Ask.Images)).FirstOrDefault() is { } path) await SetAvatar(path);
        };
        AvatarRemoveButton.Click += (_, _) => _ = RemoveAvatar();
        SponsorAddButton.Click += async (_, _) =>
        {
            var team = Person().Team;
            if (team == "") return;
            if ((await Ask.OpenFiles(this, string.Format(Tr.App("Choose the logo of {0}"), team), false, Ask.Images)).FirstOrDefault() is { } path)
                await SetSponsorLogo(path);
        };
        FileList.SelectionChanged += (_, _) =>
        {
            if (!_selecting) _ = FileSelected(FileList.SelectedItem as FileItem);
        };
        NewTextButton.Click += (_, _) => _ = NewTextFile();
        AddFilesButton.Click += async (_, _) =>
        {
            var paths = await Ask.OpenFiles(this, Tr.App("Add files"), true);
            if (paths.Count > 0) await AddFiles(paths);
        };
        RenameButton.Click += (_, _) => _ = RenameFile();
        DeleteButton.Click += (_, _) => _ = DeleteFile();
        OpenFolderButton.Click += (_, _) =>
        {
            if (CustomFolder() is { } folder) Ask.OpenFolder(this, Media.Full(folder));
        };
        TextEdit.OnTextSet(() => TextChanged());
        TextSaveButton.Click += (_, _) => SaveText();
        TextEdit.KeyDown += (_, e) =>
        {
            if (e.Key == Key.S && e.KeyModifiers.HasFlag(KeyModifiers.Control)) SaveText();
        };
        _ = LoadPerson();
    }

    bool _settingPerson;

    void Typed()
    {
        if (_settingPerson) return;
        _reloadTimer.Stop();
        _reloadTimer.Start();
    }

    Control FileRow(FileItem? item)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        if (item is null) return row;
        // The key layouts get it as
        ToolTip.SetTip(row, "custom." + System.IO.Path.GetFileNameWithoutExtension(item.Name).Trim().Replace('.', '_'));
        if (MediaHelper.IsImage(item.Name) && ImagePreview.Load(Media.Full(item.Path), 64) is { } image)
            row.Children.Add(new Image { Source = image, Width = 32, Height = 32 });
        row.Children.Add(new TextBlock { Text = item.Name, VerticalAlignment = VerticalAlignment.Center });
        return row;
    }

    // =====================================================
    // THE PERSON
    // =====================================================
    public (string Team, string Name) Person() => ((SponsorBox.Text ?? "").Trim(), (TagBox.Text ?? "").Trim());

    /// <summary>Shows the media of this person, e.g. from a player's Media button.</summary>
    public async Task SetPerson(string team, string name)
    {
        if (!await ConfirmDiscard()) return;
        _settingPerson = true;
        SponsorBox.Text = team;
        TagBox.Text = name;
        _settingPerson = false;
        _reloadTimer.Stop();
        await LoadPerson();
    }

    static string Rel(string path) => path.StartsWith("./user_data/", StringComparison.Ordinal) ? path["./user_data/".Length..] : path;

    public async Task LoadPerson()
    {
        if (!await ConfirmDiscard()) return;
        var (team, name) = Person();
        var hasName = name != "";

        // Avatar
        var avatar = hasName ? Media.FindAvatar(team, name) : null;
        _avatarPreview.SetImage(avatar is null ? null : Media.Full(avatar));
        var avatarText = !hasName ? Tr.App("Type a tag, or pick someone on the left.")
            : avatar is not null ? string.Format(Tr.App("From {0}"), Rel(avatar))
            : string.Format(Tr.App("Will be saved as {0}"), Rel(Media.NewAvatarPath(team, name)));
        if (hasName && team != "")
            avatarText += "\n" + string.Format(Tr.App("Looked for with the sponsor first ({0}), then the tag alone ({1}), so it works with any sponsor."),
                System.IO.Path.GetFileName(MediaHelper.AvatarPath(team, name)), System.IO.Path.GetFileName(MediaHelper.AvatarPath("", name)));
        AvatarLabel.Text = avatarText;
        AvatarChooseButton.IsEnabled = hasName;
        AvatarRemoveButton.IsEnabled = avatar is not null;

        // Sponsor logos
        SponsorLogos.Children.Clear();
        var (logo, logos) = _app.Sponsors.ValidSponsors(team);
        foreach (var path in logos.Count > 0 ? logos : logo is not null ? [logo] : [])
        {
            var preview = new ImagePreview(64) { Margin = new Avalonia.Thickness(0, 0, 6, 0) };
            preview.SetImage(Media.Full(path));
            ToolTip.SetTip(preview, System.IO.Path.GetFileName(path));
            SponsorLogos.Children.Add(preview);
        }
        SponsorLabel.Text = team == "" ? Tr.App("No sponsor.")
            : logo is not null ? Tr.App("Manage every logo in the Sponsor logos tab.")
            : string.Format(Tr.App("No logo for {0}."), team);
        SponsorAddButton.IsVisible = team != "";
        SponsorAddButton.Content = string.Format(Tr.App("Set the logo of {0}..."), team);

        // Custom data
        var folder = CustomFolder();
        var text = !hasName ? ""
            : Directory.Exists(Media.Full(folder!)) ? string.Format(Tr.App("Files in {0}"), Rel(folder!))
            : string.Format(Tr.App("No files yet. They will be saved in {0}"), Rel(folder!));
        if (!_app.Export.Enabled())
            text += "\n" + Tr.App("Custom data isn't sent to the layouts: it's turned off in Settings.");
        CustomLabel.Text = text.Trim('\n');
        foreach (var control in new Control[] { FileList, NewTextButton, AddFilesButton, OpenFolderButton }) control.IsEnabled = hasName;
        RefreshFiles();
    }

    // =====================================================
    // AVATAR AND SPONSOR LOGO
    // =====================================================
    public async Task SetAvatar(string source)
    {
        var (team, name) = Person();
        if (name == "") return;
        var destination = Media.NewAvatarPath(team, name);
        if (!await SaveImage(source, destination)) return;
        await LoadPerson();
    }

    public async Task RemoveAvatar()
    {
        var (team, name) = Person();
        if (Media.FindAvatar(team, name) is { } avatar) Media.Remove(avatar);
        Media.NotifyChanged();
        await LoadPerson();
    }

    public async Task SetSponsorLogo(string source)
    {
        var team = Person().Team;
        if (team == "" || !await SaveImage(source, MediaHelper.SponsorLogoPath(team))) return;
        await LoadPerson();
    }

    async Task<bool> SaveImage(string source, string destination)
    {
        if (!await Ask.Overwrite(this, Media, destination)) return false;
        try { Media.SaveImageAsPng(source, destination); }
        catch (IOException e)
        {
            await Ask.Error(this, e.Message);
            return false;
        }
        Media.NotifyChanged();
        return true;
    }

    // =====================================================
    // CUSTOM FILES
    // =====================================================
    /// <summary>The person's folder, or where it would be made (from the program's folder).</summary>
    public string? CustomFolder()
    {
        var (team, name) = Person();
        return name == "" ? null : _app.Export.FindCustomFolder(name, team) ?? MediaHelper.CustomFolderPath(name);
    }

    /// <summary>The files listed.</summary>
    public IReadOnlyList<FileItem> Files => FileList.ItemsSource as List<FileItem> ?? [];

    void RefreshFiles(string? select = null)
    {
        select ??= (FileList.SelectedItem as FileItem)?.Path;
        var folder = CustomFolder();
        var items = folder is not null && Directory.Exists(Media.Full(folder))
            ? _app.Export.Files(folder).Select(f => new FileItem(f.Name, $"{folder}/{f.Name}")).ToList() : [];
        _selecting = true;
        FileList.ItemsSource = items;
        FileList.SelectedItem = items.FirstOrDefault(i => i.Path == select);
        _selecting = false;
        _ = FileSelected(FileList.SelectedItem as FileItem);
    }

    async Task FileSelected(FileItem? item)
    {
        var path = item?.Path;
        if (path != EditingFile && !await ConfirmDiscard())
        {
            // Back to the file being edited
            _selecting = true;
            FileList.SelectedItem = Files.FirstOrDefault(i => i.Path == EditingFile);
            _selecting = false;
            return;
        }
        EditingFile = path;
        Dirty = false;
        RenameButton.IsEnabled = DeleteButton.IsEnabled = path is not null;
        Show(EditorEmpty);
        if (path is null) return;

        var full = Media.Full(path);
        if (TextExtensions.Contains(System.IO.Path.GetExtension(path).ToLowerInvariant()))
        {
            string text;
            try { text = File.ReadAllText(full); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                FileInfo.Text = e.Message;
                Show(FileInfo);
                return;
            }
            _loadingText = true;
            TextEdit.Text = text.TrimStart('﻿');
            _loadingText = false;
            SetStatus("");
            TextSaveButton.IsEnabled = false;
            Show(TextPage);
        }
        else if (MediaHelper.IsImage(path))
        {
            _filePreview.SetImage(full);
            Show(PreviewHolder);
        }
        else
        {
            FileInfo.Text = string.Format(Tr.App("Layouts get its path: {0}"), path);
            Show(FileInfo);
        }
    }

    void Show(Control page)
    {
        foreach (var control in new Control[] { EditorEmpty, TextPage, PreviewHolder, FileInfo }) control.IsVisible = control == page;
    }

    async Task<string?> AskFileName(string title, string @default)
    {
        var name = await Ask.Text(this, title, Tr.App("File name. Layouts get it by its name without the extension."), @default);
        name = MediaHelper.Sanitize((name ?? "").Trim());
        return name == "" ? null : name;
    }

    public async Task NewTextFile()
    {
        var folder = CustomFolder();
        var name = await AskFileName(Tr.App("New text"), "bio.txt");
        if (folder is null || name is null) return;
        if (System.IO.Path.GetExtension(name) == "") name += ".txt";
        var path = $"{folder}/{name}";
        if (File.Exists(Media.Full(path)))
        {
            await Ask.Error(this, string.Format(Tr.App("{0} already exists."), name));
            return;
        }
        Directory.CreateDirectory(Media.Full(folder));
        await File.WriteAllTextAsync(Media.Full(path), "");
        Media.NotifyChanged();
        await LoadPerson();
        RefreshFiles(path);
        TextEdit.Focus();
    }

    public async Task AddFiles(IEnumerable<string> paths)
    {
        var folder = CustomFolder();
        if (folder is null) return;
        Directory.CreateDirectory(Media.Full(folder));
        string? last = null;
        foreach (var source in paths)
        {
            var destination = $"{folder}/{System.IO.Path.GetFileName(source)}";
            if (System.IO.Path.GetFullPath(source) == Media.Full(destination) || !await Ask.Overwrite(this, Media, destination)) continue;
            try { File.Copy(source, Media.Full(destination), true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                await Ask.Error(this, e.Message);
                continue;
            }
            last = destination;
        }
        Media.NotifyChanged();
        await LoadPerson();
        if (last is not null) RefreshFiles(last);
    }

    public async Task RenameFile()
    {
        if (FileList.SelectedItem is not FileItem item || !await ConfirmDiscard()) return;
        var oldName = System.IO.Path.GetFileName(item.Path);
        var name = await AskFileName(Tr.App("Rename"), oldName);
        if (name is null || name == oldName) return;
        if (System.IO.Path.GetExtension(name) == "") name += System.IO.Path.GetExtension(oldName);
        var destination = $"{System.IO.Path.GetDirectoryName(item.Path)!.Replace('\\', '/')}/{name}";
        // Only the case changed: the same file on Windows and macOS
        if (!name.Equals(oldName, StringComparison.OrdinalIgnoreCase) && File.Exists(Media.Full(destination)))
        {
            await Ask.Error(this, string.Format(Tr.App("{0} already exists."), name));
            return;
        }
        try { File.Move(Media.Full(item.Path), Media.Full(destination), true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            await Ask.Error(this, e.Message);
            return;
        }
        Dirty = false;
        Media.NotifyChanged();
        RefreshFiles(destination);
    }

    public async Task DeleteFile()
    {
        if (FileList.SelectedItem is not FileItem item) return;
        if (!await Ask.YesNo(this, Tr.App("Delete"), string.Format(Tr.App("Delete {0}?"), item.Name))) return;
        Dirty = false;
        Media.Remove(item.Path);
        Media.NotifyChanged();
        RefreshFiles();
    }

    /// <summary>Selects a listed file by its name.</summary>
    public Task SelectFile(string name) => FileSelected((FileItem?)(FileList.SelectedItem = Files.FirstOrDefault(f => f.Name == name)));

    // =====================================================
    // TEXT EDITING
    // =====================================================
    public string EditedText
    {
        get => TextEdit.Text ?? "";
        set => TextEdit.Text = value;
    }

    public string Status => TextStatus.Text ?? "";

    void TextChanged()
    {
        if (_loadingText || EditingFile is null) return;
        Dirty = true;
        TextSaveButton.IsEnabled = true;
        SetStatus(Tr.App("Not saved"));
    }

    void SetStatus(string text, bool error = false)
    {
        TextStatus.Text = text;
        if (error) TextStatus.Foreground = new SolidColorBrush(Color.Parse("#f44336"));
        else TextStatus.ClearValue(TextBlock.ForegroundProperty);
    }

    public bool SaveText()
    {
        if (EditingFile is null || !Dirty) return true;
        var text = TextEdit.Text ?? "";
        if (EditingFile.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            try { using var _ = JsonDocument.Parse(text); }
            catch (JsonException e)
            {
                SetStatus(string.Format(Tr.App("Not valid JSON: {0}"), e.Message), error: true);
                return false;
            }
        }
        try { File.WriteAllText(Media.Full(EditingFile), text); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _ = Ask.Error(this, e.Message);
            return false;
        }
        Dirty = false;
        TextSaveButton.IsEnabled = false;
        SetStatus(Tr.App("Saved"));
        Media.NotifyChanged();
        return true;
    }

    /// <summary>Asks what to do with unsaved text. False to stay on it.</summary>
    public async Task<bool> ConfirmDiscard()
    {
        if (!Dirty) return true;
        var answer = await Ask.Question(this, Tr.App("Unsaved changes"),
            string.Format(Tr.App("Save the changes to {0}?"), System.IO.Path.GetFileName(EditingFile)), "Save", "Discard", "Cancel");
        if (answer == "Save") return SaveText();
        if (answer == "Discard")
        {
            Dirty = false;
            return true;
        }
        return false;
    }
}
