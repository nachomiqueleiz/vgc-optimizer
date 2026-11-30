using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Input;
using WinForge.Services;

namespace WinForge.ViewModels;

/// <summary>Un color de mira elegible (círculo de color con marca si es el elegido).</summary>
public sealed class CrosshairColor : LocalizedObject
{
    public CrosshairColor(string key, string hex, Action<CrosshairColor> select)
    {
        Key = key;
        Brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        Brush.Freeze();
        Select = new RelayCommand(() => select(this));
    }

    public string Key { get; }
    public Brush Brush { get; }
    public RelayCommand Select { get; }
    public string Name => T($"Xh.Color.{Key}");
    public bool IsSelected => SettingsService.Current.Crosshair.Color == Key;
    public void Refresh() => OnPropertyChanged(nameof(IsSelected));
}

/// <summary>Vista «Mira»: una mira (crosshair) encima del juego, con vista previa en vivo y tecla para mostrarla u ocultarla.</summary>
public sealed class CrosshairViewModel : LocalizedObject
{
    private readonly CrosshairService _service;
    private readonly DispatcherTimer _debounce = new() { Interval = TimeSpan.FromMilliseconds(120) };

    public CrosshairViewModel(CrosshairService service)
    {
        _service = service;
        Styles = new ObservableCollection<OverlayChoice>(CrosshairArt.Styles.Select(k => new OverlayChoice("Xh.Style", k)));
        Whens = new ObservableCollection<OverlayChoice>(new[] { "Games", "Always" }.Select(k => new OverlayChoice("Xh.When", k)));
        Hotkeys = new ObservableCollection<OverlayChoice>(new[] { "Ctrl+Shift+F9", "F8", "F9", "Ctrl+Alt+X", "None" }.Select(k => new OverlayChoice("Xh.Hotkey", k)));
        Colors = new ObservableCollection<CrosshairColor>(CrosshairArt.Colors.Select(c => new CrosshairColor(c.Key, c.Hex, SelectColor)));

        CenterCommand = new RelayCommand(() =>
        {
            S.OffsetX = 0;
            S.OffsetY = 0;
            Commit();
            OnPropertyChanged(nameof(OffsetX));
            OnPropertyChanged(nameof(OffsetY));
        });

        _debounce.Tick += (_, _) =>
        {
            _debounce.Stop();
            _service.Redraw();
        };

        _service.EnabledChanged += () => OnPropertyChanged(nameof(HiddenNote));
        RebuildPreview();
    }

    private static CrosshairSettings S => SettingsService.Current.Crosshair;

    public ObservableCollection<OverlayChoice> Styles { get; }
    public ObservableCollection<OverlayChoice> Whens { get; }
    public ObservableCollection<OverlayChoice> Hotkeys { get; }
    public ObservableCollection<CrosshairColor> Colors { get; }
    public RelayCommand CenterCommand { get; }

    private UIElement? _preview;

    /// <summary>La misma figura que se dibujará sobre el juego, a escala real.</summary>
    public UIElement? Preview { get => _preview; private set => SetProperty(ref _preview, value); }

    private void RebuildPreview() => Preview = CrosshairArt.Build(S, 1.0);

    private void Commit()
    {
        SettingsService.Save();
        RebuildPreview();

        // Mientras se arrastra un deslizador se redibuja cada 120 ms, no en cada pixel.
        _debounce.Stop();
        _debounce.Start();
    }

    public bool Enabled
    {
        get => S.Enabled;
        set
        {
            if (S.Enabled == value)
                return;

            S.Enabled = value;
            SettingsService.Save();
            _service.Apply();
            OnPropertyChanged(nameof(Enabled));
            OnPropertyChanged(nameof(EnabledText));
        }
    }

    public string EnabledText => T(S.Enabled ? "Ovl.On" : "Ovl.Off");
    public string HiddenNote => S.Enabled && S.Hidden ? T("Xh.HiddenNote") : string.Empty;

    public OverlayChoice? SelectedStyle
    {
        get => Styles.FirstOrDefault(c => c.Key == S.Style);
        set
        {
            if (value is null || S.Style == value.Key)
                return;

            S.Style = value.Key;
            Commit();
            OnPropertyChanged(nameof(SelectedStyle));
        }
    }

    private void SelectColor(CrosshairColor color)
    {
        S.Color = color.Key;
        Commit();
        foreach (var c in Colors)
            c.Refresh();
    }

    public OverlayChoice? SelectedWhen
    {
        get => Whens.FirstOrDefault(c => c.Key == S.When);
        set
        {
            if (value is null || S.When == value.Key)
                return;

            S.When = value.Key;
            SettingsService.Save();
            _service.Apply();
            OnPropertyChanged(nameof(SelectedWhen));
            OnPropertyChanged(nameof(WhenHint));
        }
    }

    public string WhenHint => T(S.When == "Always" ? "Xh.When.AlwaysHint" : "Xh.When.GamesHint");

    public OverlayChoice? SelectedHotkey
    {
        get => Hotkeys.FirstOrDefault(c => c.Key == S.Hotkey);
        set
        {
            if (value is null || S.Hotkey == value.Key)
                return;

            S.Hotkey = value.Key;
            SettingsService.Save();
            _service.HotkeyChanged();
            OnPropertyChanged(nameof(SelectedHotkey));
        }
    }

    public double Size { get => S.Size; set => Change(() => S.Size = (int)value, nameof(Size), nameof(SizeText)); }
    public double Thickness { get => S.Thickness; set => Change(() => S.Thickness = (int)value, nameof(Thickness), nameof(ThicknessText)); }
    public double Gap { get => S.Gap; set => Change(() => S.Gap = (int)value, nameof(Gap), nameof(GapText)); }
    public double Opacity { get => S.OpacityPercent; set => Change(() => S.OpacityPercent = (int)value, nameof(Opacity), nameof(OpacityText)); }
    public double OffsetX { get => S.OffsetX; set => Change(() => S.OffsetX = (int)value, nameof(OffsetX), nameof(OffsetXText)); }
    public double OffsetY { get => S.OffsetY; set => Change(() => S.OffsetY = (int)value, nameof(OffsetY), nameof(OffsetYText)); }

    public string SizeText => $"{S.Size} px";
    public string ThicknessText => $"{S.Thickness} px";
    public string GapText => $"{S.Gap} px";
    public string OpacityText => $"{S.OpacityPercent} %";
    public string OffsetXText => $"{S.OffsetX} px";
    public string OffsetYText => $"{S.OffsetY} px";

    public bool Outline
    {
        get => S.Outline;
        set
        {
            if (S.Outline == value)
                return;

            S.Outline = value;
            Commit();
            OnPropertyChanged(nameof(Outline));
        }
    }

    private void Change(Action assign, params string[] changed)
    {
        assign();
        Commit();
        foreach (var name in changed)
            OnPropertyChanged(name);
    }
}
