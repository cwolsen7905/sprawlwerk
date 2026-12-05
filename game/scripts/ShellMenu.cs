using System.Collections.Generic;
using System.Linq;
using Godot;
using SprawlWerk.Sim;
using static SprawlWerk.UiKit;
using Ui = SprawlWerk.Palette.Ui;

namespace SprawlWerk;

/// <summary>
/// The minimal game shell over the city: a title menu (a sidebar over the demo
/// town: Continue when a save exists, New City, Load City, Settings, Quit), a
/// pause overlay (Resume, Save City, Settings, Quit) and a settings panel
/// (volumes from <see cref="AudioDirector"/>, interface size). Menu rows are
/// compact: a bold title, a small subtitle and the row's hotkey at the right
/// (Enter, N, L, S). Load and Save open the <see cref="SaveBrowser"/>. Escape
/// cancels a drag first, then lets the HUD close what it has open
/// (<see cref="HandleEscape"/>); otherwise it opens or closes the pause overlay.
/// While a menu is up the city is inactive, so no time passes and clicks do
/// not reach the map.
///
/// Scaled like the HUD (<see cref="UiScale"/> times <see cref="UiSettings.Size"/>):
/// this layer's transform, with each screen sized to the window divided by the
/// scale; it follows window resizes and interface size changes live.
/// </summary>
public partial class ShellMenu : CanvasLayer
{
    private const float TitleWidth = 380;
    private const int TitlePad = 32;
    private const float PauseWidth = 320;
    private const float SettingsWidth = 340;
    private const int WordmarkSize = 60;
    private const int TaglineSize = 14;

    private sealed record MenuRow(Button Button, Label Title, Label Sub, Label Key);

    private CityController _city = null!;
    private Control _title = null!;
    private Control _pause = null!;
    private Control _settings = null!;
    private SaveBrowser _browser = null!;
    private Control _returnTo = null!;
    private Control? _settingsReturn;
    private MenuRow _continue = null!;
    private MenuRow _newCity = null!;
    private MenuRow _loadCity = null!;
    private Label _titleStatus = null!;
    private Label _sizeValue = null!;
    private readonly Dictionary<Control, List<(Key Key, System.Action Action)>> _hotkeys = new();
    private bool _playing;

    /// <summary>True once a city is in play (after New, Load or Continue), including while paused.</summary>
    public bool Playing => _playing;

    /// <summary>Set by the HUD: close its window, then its query card, then go back to the query tool; false when it had nothing to do.</summary>
    public System.Func<bool>? HandleEscape { get; set; }

    /// <summary>Open the pause overlay, as Escape does; the HUD's logo uses it.</summary>
    public void OpenPause()
    {
        if (_playing && !_browser.Visible) ShowPanel(_pause);
    }

    /// <summary>Open the settings straight from the game (the HUD's Settings button); Back returns to the city.</summary>
    public void OpenSettings()
    {
        if (_playing && !_browser.Visible) OpenSettingsFrom(null);
    }

    public override void _Ready()
    {
        FitWindowToScreen();
        _city = GetNode<CityController>("../City");
        _title = BuildTitle();
        _pause = BuildPause();
        _settings = BuildSettings();
        _browser = new SaveBrowser(_city);
        _browser.Closed += () => ShowPanel(_returnTo);
        _browser.Loaded += () => { _playing = true; ShowPanel(null); };
        AddChild(_title);
        AddChild(_pause);
        AddChild(_settings);
        AddChild(_browser);
        _returnTo = _title;
        ShowPanel(_title);

        GetViewport().SizeChanged += ApplyScale;
        UiSettings.Changed += ApplyScale;
        ApplyScale();

        // Developer shortcuts: `godot --path game -- --new-city` skips the title menu;
        // `-- --demo-city` skips it into the demo town (handy for screenshots);
        // add `--open-pause` or `--open-settings` to open that over it; `--open-load`
        // opens the load list from the title menu.
        var args = OS.GetCmdlineUserArgs();
        if (System.Array.IndexOf(args, "--demo-city") >= 0) StartDemo();
        else if (System.Array.IndexOf(args, "--new-city") >= 0) StartNew();
        if (System.Array.IndexOf(args, "--open-pause") >= 0) OpenPause();
        if (System.Array.IndexOf(args, "--open-settings") >= 0) OpenSettingsFrom(_playing ? _pause : _title);
        if (System.Array.IndexOf(args, "--open-load") >= 0 && !_playing) OpenBrowser(SaveBrowser.BrowserMode.Load, _title);
    }

    public override void _ExitTree()
    {
        GetViewport().SizeChanged -= ApplyScale;
        UiSettings.Changed -= ApplyScale;
    }

    private void ApplyScale()
    {
        var window = GetViewport().GetVisibleRect().Size;
        float scale = UiScale.For(window.Y, UiSettings.Size);
        Scale = new Vector2(scale, scale);
        var logical = (window / scale).Floor();
        foreach (var screen in new Control[] { _title, _pause, _settings, _browser })
        {
            screen.Position = Vector2.Zero;
            screen.Size = logical;
        }
        _sizeValue.Text = Strings.Percent(UiSettings.Size);
    }

    public override void _UnhandledInput(InputEvent @event)
    {
        if (@event is not InputEventKey { Pressed: true, Echo: false } key) return;
        if (key.Keycode == Key.Escape)
        {
            if (_browser.Visible) _browser.Back();
            else if (_settings.Visible) CloseSettings();
            else if (!_playing) return;
            else if (_pause.Visible) Resume();
            else if (!_city.CancelDrag() && !(HandleEscape?.Invoke() ?? false)) ShowPanel(_pause);
            GetViewport().SetInputAsHandled();
            return;
        }

        // A row's hotkey, on the menu that is up.
        if (key.ShiftPressed || key.CtrlPressed || key.MetaPressed || key.AltPressed) return;
        var code = key.Keycode == Key.KpEnter ? Key.Enter : key.Keycode;
        foreach (var (panel, keys) in _hotkeys)
        {
            if (!panel.Visible) continue;
            foreach (var (k, action) in keys)
            {
                if (k != code) continue;
                action();
                GetViewport().SetInputAsHandled();
                return;
            }
        }
    }

    // Continue opens the newest readable save of any kind; it is hidden when there is none,
    // and New City takes the teal row.
    private void RefreshContinue()
    {
        _titleStatus.Text = "";
        var entries = SaveStore.List();
        var target = Autosave.ContinueTarget(entries.Select(e => new Autosave.Candidate(e.FileName, e.Modified, e.Info is not null)));
        _continue.Button.Visible = target is not null;
        if (entries.Find(e => e.FileName == target) is { } entry)
            _continue.Sub.Text = entry.Info is { } info ? Strings.ContinueSub(entry.Name, info.Date) : entry.Name;
        SetPrimary(_newCity, target is null);
        _loadCity.Sub.Text = Strings.SavedCities(entries.Count(e => e.Info is not null));
    }

    private static string? ContinueTarget() => Autosave.ContinueTarget(
        SaveStore.List().Select(e => new Autosave.Candidate(e.FileName, e.Modified, e.Info is not null)));

    private void ContinueNow()
    {
        if (!_continue.Button.Visible) return;
        if (ContinueTarget() is not { } file) { RefreshContinue(); return; }

        var json = SaveStore.Read(file, out var problem);
        if (json is null) { RefreshContinue(); _titleStatus.Text = problem ?? Strings.SaveMissing; return; }

        try
        {
            _city.LoadFromJson(json);
        }
        catch (SaveFormatException e)
        {
            _titleStatus.Text = Strings.LoadFailed(e.Message);
            return;
        }

        _playing = true;
        ShowPanel(null);
    }

    private void StartNew()
    {
        _city.NewCity();
        _playing = true;
        ShowPanel(null);
    }

    private void StartDemo()
    {
        _city.DemoCity();
        _playing = true;
        ShowPanel(null);
    }

    private void OpenBrowser(SaveBrowser.BrowserMode mode, Control from)
    {
        _returnTo = from;
        _title.Visible = false;
        _pause.Visible = false;
        _browser.Open(mode);
    }

    private void OpenSettingsFrom(Control? from)
    {
        _settingsReturn = from;
        ShowPanel(_settings);
    }

    private void CloseSettings() => ShowPanel(_settingsReturn);

    private void Resume() => ShowPanel(null);

    private void Quit() => GetTree().Quit();

    // The window opens maximized, filling the desktop (more city, full screen
    // resolution); the interface scales with it (UiScale, UiSettings). When
    // recording a movie the project's 1920×1080 stays, so captures keep one size
    // (the engine strips --write-movie from the arguments, hence the feature tag).
    private void FitWindowToScreen()
    {
        var window = GetWindow();
        if (window.Mode != Godot.Window.ModeEnum.Windowed) return;
        if (OS.HasFeature("movie") || System.Array.IndexOf(OS.GetCmdlineArgs(), "--write-movie") >= 0) return;
        if (DisplayServer.ScreenGetUsableRect(window.CurrentScreen).Size.X <= 0) return; // headless
        window.Mode = Godot.Window.ModeEnum.Maximized;
    }

    // Only one panel at a time; none means the game is running.
    private void ShowPanel(Control? panel)
    {
        bool menuWasOpen = _pause.Visible || _settings.Visible;
        if (AudioDirector.Instance is { } audio)
        {
            if (_playing && (panel == _pause || panel == _settings) && !menuWasOpen) audio.Play(Sfx.UiOpen);
            else if (panel is null && menuWasOpen) audio.Play(Sfx.UiClose);
            audio.SetCityAmbience(panel is null);
        }
        _title.Visible = panel == _title;
        _pause.Visible = panel == _pause;
        _settings.Visible = panel == _settings;
        _city.Active = panel is null;
        if (panel == _title) RefreshContinue();
    }

    // --- building ---

    // The title menu: a full-height sidebar on the left, the demo town alive beside it.
    private Control BuildTitle()
    {
        var root = Screen(dim: false);
        var style = UiTheme.Box(Ui.Panel, Ui.Ink, 0, 0, 0, TitlePad, TitlePad);
        style.BorderWidthRight = UiTheme.Border;
        var sidebar = Box(style);
        sidebar.MouseFilter = Control.MouseFilterEnum.Stop;
        sidebar.CustomMinimumSize = new Vector2(TitleWidth, 0);
        sidebar.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.LeftWide);
        root.AddChild(sidebar);

        var column = Column(0);
        sidebar.AddChild(column);

        column.AddChild(Upper(Strings.TitleOverline, UiTheme.Overline, Ui.Primary));
        column.AddChild(Gap(4));
        column.AddChild(Column(-WordmarkSize / 4, Wordmark(Strings.WordmarkFirst, Ui.Ink), Wordmark(Strings.WordmarkSecond, Ui.Primary)));
        column.AddChild(Gap(6));
        var tagline = Text(Strings.Tagline, color: Ui.Muted);
        tagline.AddThemeFontSizeOverride("font_size", TaglineSize);
        column.AddChild(tagline);
        column.AddChild(Gap(22));

        var rows = Column(6);
        column.AddChild(rows);
        _continue = AddRow(rows, root, Strings.MenuContinue, "", Key.Enter, ContinueNow, primary: true);
        _newCity = AddRow(rows, root, Strings.MenuNewCity, Strings.NewCitySub, Key.N, StartNew);
        _loadCity = AddRow(rows, root, Strings.MenuLoadCity, "", Key.L, () => OpenBrowser(SaveBrowser.BrowserMode.Load, _title));
        AddRow(rows, root, Strings.MenuSettings, Strings.SettingsSub, Key.S, () => OpenSettingsFrom(_title));
        AddRow(rows, root, Strings.MenuQuitDesktop, Strings.QuitSub, Key.None, Quit);

        _titleStatus = Status();
        column.AddChild(Gap(8));
        column.AddChild(_titleStatus);
        return root;
    }

    private Control BuildPause()
    {
        var root = Screen(dim: true);
        var box = Dialog(root, Strings.MenuPaused, Strings.EscResumes, PauseWidth);
        AddRow(box, root, Strings.MenuResume, Strings.ResumeSub, Key.Enter, Resume, primary: true);
        AddRow(box, root, Strings.MenuSaveCity, Strings.SaveCitySub, Key.None, () => OpenBrowser(SaveBrowser.BrowserMode.Save, _pause));
        AddRow(box, root, Strings.MenuSettings, Strings.SettingsSub, Key.S, () => OpenSettingsFrom(_pause));
        AddRow(box, root, Strings.MenuQuitDesktop, Strings.QuitSub, Key.None, Quit);
        return root;
    }

    private Control BuildSettings()
    {
        var root = Screen(dim: true);
        var box = Dialog(root, Strings.MenuSettings, Strings.EscGoesBack, SettingsWidth);
        if (AudioDirector.Instance is { } audio)
        {
            box.AddChild(Upper(Strings.SoundHeading, UiTheme.Overline));
            var volume = audio.BuildVolumeControls();
            foreach (var child in volume.GetChildren())
                if (child is HSlider slider) slider.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
            box.AddChild(volume);
            box.AddChild(Gap(2));
        }
        box.AddChild(Upper(Strings.InterfaceHeading, UiTheme.Overline));
        box.AddChild(BuildInterfaceSize());
        box.AddChild(Gap(4));
        AddRow(box, root, Strings.MenuBack, Strings.BackSub, Key.None, CloseSettings, primary: true);
        return root;
    }

    // A screen-sized root (sized in ApplyScale, not anchored: the layer is scaled).
    private static Control Screen(bool dim)
    {
        var root = new Control { Visible = false, Theme = UiTheme.Theme, TextureFilter = CanvasItem.TextureFilterEnum.LinearWithMipmaps };
        if (dim)
        {
            var backdrop = new ColorRect { Color = Ui.Backdrop };
            backdrop.SetAnchorsPreset(Control.LayoutPreset.FullRect);
            root.AddChild(backdrop);
        }
        return root;
    }

    // A centred panel with a heading and a hint at the right; returns the column to fill.
    private static VBoxContainer Dialog(Control root, string heading, string hint, float width)
    {
        var center = new CenterContainer();
        center.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        root.AddChild(center);
        var panel = Box(UiTheme.Box(Ui.Panel, Ui.Ink, UiTheme.PanelBorder, UiTheme.PanelRadius, UiTheme.WindowShadow, 14, 12));
        panel.MouseFilter = Control.MouseFilterEnum.Stop;
        center.AddChild(panel);
        var box = Column(6);
        box.CustomMinimumSize = new Vector2(width, 0);
        panel.AddChild(box);
        var title = Text(heading, UiTheme.Heading);
        var note = Text(hint, UiTheme.Small);
        note.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        box.AddChild(Row(8, title, Spacer(), note));
        box.AddChild(Gap(2));
        return box;
    }

    /// <summary>A menu row: bold title, small subtitle, the hotkey at the right; teal when primary.</summary>
    private MenuRow AddRow(Container parent, Control screen, string title, string subtitle, Key key, System.Action onPress, bool primary = false)
    {
        var button = new Button
        {
            Name = title,
            FocusMode = Control.FocusModeEnum.None,
            CustomMinimumSize = new Vector2(0, UiTheme.ShellRowHeight),
        };
        button.Pressed += () => onPress();

        var titleLabel = Text(title, UiTheme.Strong);
        titleLabel.AddThemeFontSizeOverride("font_size", UiTheme.FontBody + 1);
        var sub = Text(subtitle, UiTheme.Small);
        var lines = Column(0, titleLabel, sub);
        lines.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        lines.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        var keyLabel = Text(KeyName(key), UiTheme.LcdSmall);
        keyLabel.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        var content = Row(8, lines, keyLabel);
        var margin = new MarginContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        margin.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        margin.AddThemeConstantOverride("margin_left", 12);
        margin.AddThemeConstantOverride("margin_right", 12);
        margin.AddThemeConstantOverride("margin_bottom", UiTheme.PrimaryShadow);
        margin.AddChild(content);
        button.AddChild(margin);
        parent.AddChild(button);

        var row = new MenuRow(button, titleLabel, sub, keyLabel);
        SetPrimary(row, primary);
        if (key != Key.None)
        {
            if (!_hotkeys.TryGetValue(screen, out var keys)) _hotkeys[screen] = keys = new();
            keys.Add((key, onPress));
        }
        return row;
    }

    private static void SetPrimary(MenuRow row, bool primary)
    {
        row.Button.ThemeTypeVariation = primary ? UiTheme.PrimaryButton : "";
        row.Title.AddThemeColorOverride("font_color", primary ? Ui.OnPrimary : Ui.Ink);
        row.Sub.AddThemeColorOverride("font_color", primary ? Ui.ToggleOff : Ui.Muted);
        row.Key.AddThemeColorOverride("font_color", primary ? Ui.OnPrimary : Ui.Muted);
    }

    private static string KeyName(Key key) => key switch
    {
        Key.None => "",
        Key.Enter => Strings.EnterKey,
        _ => OS.GetKeycodeString(key),
    };

    private static Label Wordmark(string text, Color color)
    {
        var label = Text(text, UiTheme.Wordmark, color);
        label.AddThemeFontSizeOverride("font_size", WordmarkSize);
        return label;
    }

    private static Label Status() => new()
    {
        Name = "Status",
        AutowrapMode = TextServer.AutowrapMode.WordSmart,
        ThemeTypeVariation = UiTheme.Danger,
    };

    private static Control Gap(int height) => new() { CustomMinimumSize = new Vector2(0, height), MouseFilter = Control.MouseFilterEnum.Ignore };

    // "Interface size": the player's multiplier on the automatic UI scale, as a stepper.
    private Control BuildInterfaceSize()
    {
        _sizeValue = Text(Strings.Percent(UiSettings.Size), UiTheme.LcdSmall, align: HorizontalAlignment.Center);
        var well = Box(UiTheme.WellBox(padX: 4), _sizeValue);
        well.CustomMinimumSize = new Vector2(52, 0);
        well.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        var label = Text(Strings.InterfaceSize);
        label.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        label.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        return Row(6, label, StepButton("−", -1), well, StepButton("+", +1));
    }

    private static Button StepButton(string text, int direction)
    {
        var button = new Button
        {
            Text = text,
            FocusMode = Control.FocusModeEnum.None,
            CustomMinimumSize = new Vector2(26, 24),
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
        };
        var face = UiTheme.Box(Ui.PanelHi, Ui.Ink, UiTheme.Border, UiTheme.ButtonRadius, UiTheme.ControlShadow, 4, 0);
        button.AddThemeStyleboxOverride("normal", face);
        button.AddThemeStyleboxOverride("hover", UiTheme.Box(Ui.PanelLo, Ui.Ink, UiTheme.Border, UiTheme.ButtonRadius, UiTheme.ControlShadow, 4, 0));
        button.AddThemeStyleboxOverride("pressed", UiTheme.Pressed(face, Ui.PanelLo, UiTheme.ControlShadow));
        button.Pressed += () => UiSettings.Step(direction);
        return button;
    }
}
