using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using HyperDrive.App.Theming;
using HyperDrive.Core;
using HyperDrive.App.Controls;

namespace HyperDrive.App.Windows.Settings;

public enum SettingType { Toggle, Number, Text, Password, Color, Dropdown }

/// <summary>
/// A setting saved with SettingsManager, shown as a row of a settings page whose control saves it
/// as it's changed (Settings/SettingsWidget.py). key is its full key ("general.webserver_port").
/// invert shows a setting stored as "disable X" as an "X" switch, without changing what's saved.
/// callback runs after each save. restart marks a setting that takes effect on restart.
/// </summary>
public sealed class Setting
{
    const int NumberWidth = 120, TextWidth = 280;

    readonly SettingsManager _settings;
    readonly Action? _callback;
    readonly bool _invert;
    readonly TextBlock? _statusBadge;
    bool _filling;

    public string Key { get; }
    public SettingType Type { get; }
    public JsonNode? Default { get; }
    public bool Restart { get; }
    public Control Control { get; }
    public SettingRow Row { get; }
    /// <summary>What it was when the window was made (HyperDrive's start), to tell if a restart is due.</summary>
    public JsonNode? StartValue { get; }

    public event Action? Changed;
    /// <summary>After the control is filled in from the saved value.</summary>
    public event Action? Filled;

    public Setting(SettingsManager settings, string key, SettingType type, JsonNode? @default, string title, string? description = null,
        Action? callback = null, int minimum = 1, int maximum = 99999, string? suffix = null, bool invert = false, bool restart = false,
        bool indent = false, (JsonNode Value, string Label)[]? options = null, bool status = false, string? placeholder = null)
    {
        _settings = settings;
        Key = key;
        Type = type;
        Default = @default;
        _callback = callback;
        _invert = invert;
        Restart = restart;

        Control row;
        switch (type)
        {
            case SettingType.Toggle:
                var toggle = new ToggleSwitch { OnContent = null, OffContent = null, MinWidth = 0 };
                toggle.IsCheckedChanged += (_, _) => Save();
                row = Control = toggle;
                break;
            case SettingType.Number:
                var number = new NumericUpDown { Minimum = minimum, Maximum = maximum, Increment = 1, FormatString = "0", Width = NumberWidth };
                number.ValueChanged += (_, _) => Save();
                Control = number;
                row = suffix is null ? number : S.Row(number, new TextBlock { Text = suffix, VerticalAlignment = VerticalAlignment.Center, Classes = { "muted" } });
                break;
            case SettingType.Text or SettingType.Password:
                var text = new TextBox { Width = TextWidth, PlaceholderText = placeholder };
                if (type == SettingType.Password)
                {
                    text.PasswordChar = '•';
                    var show = new ToggleButton { Content = new Icon { Kind = "eye" }, Background = Avalonia.Media.Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(6, 2) };
                    ToolTip.SetTip(show, S.T("Show"));
                    show.IsCheckedChanged += (_, _) => text.RevealPassword = show.IsChecked == true;
                    text.InnerRightContent = show;
                }
                text.PropertyChanged += (_, e) =>
                {
                    if (e.Property == TextBox.TextProperty) Save();
                };
                row = Control = text;
                break;
            case SettingType.Color:
                var color = new ColorButton();
                color.ColorChanged += _ => Save();
                row = Control = color;
                break;
            case SettingType.Dropdown:
                var dropdown = new ComboBox { MinWidth = NumberWidth };
                foreach (var (value, label) in options ?? []) dropdown.Items.Add(new ComboBoxItem { Content = label, Tag = value });
                dropdown.SelectionChanged += (_, _) => Save();
                row = Control = dropdown;
                break;
            default:
                throw new ArgumentException($"Unknown setting type {type}");
        }
        Row = new SettingRow(title, row, description, restart, indent);
        Row.ResetClicked += Reset;
        if (status)
        {
            _statusBadge = S.Badge("");
            Row.TitleLine.Children.Add(_statusBadge);
        }
        Load();
        StartValue = Value();
    }

    // =====================================================
    // VALUES
    // =====================================================
    /// <summary>The saved value.</summary>
    public JsonNode? Value() => _settings.Get(Key, Default?.DeepClone());

    JsonNode? ControlValue() => Control switch
    {
        ToggleSwitch t => (t.IsChecked == true) != _invert,
        NumericUpDown n => (int)(n.Value ?? 0),
        ColorButton c => c.Color,
        ComboBox d => (d.SelectedItem as ComboBoxItem)?.Tag is JsonNode v ? v.DeepClone() : null,
        TextBox t => t.Text ?? "",
        _ => null,
    };

    void Fill(JsonNode? value)
    {
        _filling = true;
        try
        {
            switch (Control)
            {
                case ToggleSwitch t: t.IsChecked = (value is JsonValue v && v.TryGetValue(out bool b) && b) != _invert; break;
                case NumericUpDown n: n.Value = (decimal)(Json.Number(value) ?? 0); break;
                case ColorButton c: c.SetColor(Json.PyText(value), notify: false); break;
                case ComboBox d:
                    var index = d.Items.Cast<ComboBoxItem>().ToList().FindIndex(i => Json.SameValue(i.Tag as JsonNode, value));
                    d.SelectedIndex = Math.Max(index, 0);
                    break;
                case TextBox t: t.Text = value is null ? "" : Json.PyText(value); break;
            }
        }
        finally { _filling = false; }
        UpdateState();
        Filled?.Invoke();
    }

    public void Load() => Fill(Value());

    public bool IsDefault() => Json.SameValue(Value(), Default);

    void UpdateState()
    {
        Row.SetChanged(!IsDefault());
        if (_statusBadge is not null)
            _statusBadge.Text = Value() is JsonValue v && v.TryGetValue(out string? s) && s != "" ? S.T("Set") : S.T("Not set");
    }

    // =====================================================
    // SAVING
    // =====================================================
    void Save()
    {
        if (_filling) return;
        _settings.Set(Key, ControlValue());
        UpdateState();
        _callback?.Invoke();
        Changed?.Invoke();
    }

    public void Reset()
    {
        Fill(Default);
        Save();
    }

    /// <summary>Only editable while the toggle setting is on.</summary>
    public Setting EnabledBy(Setting toggle)
    {
        void Update() => Row.IsEnabled = ((ToggleSwitch)toggle.Control).IsChecked == true;
        toggle.Changed += Update;
        toggle.Filled += Update;
        Update();
        return this;
    }
}
