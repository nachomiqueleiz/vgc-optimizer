using System.ComponentModel;

namespace WinForge.Services;

/// <summary>
/// Preferencias de aspecto que afectan a todas las pantallas a la vez. Las vistas se enlazan a <see cref="Instance"/>
/// (p. ej. los cuadros de ayuda se ocultan al instante, sin reiniciar).
/// </summary>
public sealed class UiPreferences : INotifyPropertyChanged
{
    public static UiPreferences Instance { get; } = new();

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>true = menú compacto (secciones con pestañas); false = menú clásico (todas las pantallas en una lista).</summary>
    public bool CompactMenu
    {
        get => SettingsService.Current.General.CompactMenu;
        set
        {
            if (SettingsService.Current.General.CompactMenu == value)
                return;

            SettingsService.Current.General.CompactMenu = value;
            SettingsService.Save();
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CompactMenu)));
        }
    }

    /// <summary>Mostrar los cuadros de ayuda que explican cada pantalla.</summary>
    public bool ShowHelp
    {
        get => SettingsService.Current.General.ShowHelp;
        set
        {
            if (SettingsService.Current.General.ShowHelp == value)
                return;

            SettingsService.Current.General.ShowHelp = value;
            SettingsService.Save();
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowHelp)));
        }
    }
}
