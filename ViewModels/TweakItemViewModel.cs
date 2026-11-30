using System.Windows;
using CommunityToolkit.Mvvm.Input;
using WinForge.Core.Tweaks;

namespace WinForge.ViewModels;

/// <summary>Qué propone un perfil para un tweak mientras se revisa como borrador.</summary>
public enum DraftKind
{
    None,
    Enable,

    /// <summary>Quitar un tweak que esta app había activado (vuelve al valor que tenía Windows).</summary>
    Disable,

    /// <summary>Quitar un tweak que ya estaba activo ANTES de usar esta app (lo puso el usuario u otra herramienta): vuelve al valor por defecto de Windows.</summary>
    DisableNative,
}

/// <summary>Una fila de la lista de tweaks: nombre, descripción, impacto/riesgo e interruptor on/off.</summary>
public sealed class TweakItemViewModel : LocalizedObject
{
    private readonly TweakService _service;
    private bool _isActive;
    private bool _isBusy;
    private string? _error;

    public TweakItemViewModel(TweakBase tweak, TweakService service)
    {
        Tweak = tweak;
        _service = service;

        AcceptDraftCommand = new AsyncRelayCommand(() => AcceptDraftHandler?.Invoke(this) ?? Task.CompletedTask, () => IsPending && !_isBusy);
        RejectDraftCommand = new RelayCommand(() => RejectDraftHandler?.Invoke(this), () => IsPending && !_isBusy);
    }

    // ---------------------------------------------------------------- borrador

    private DraftKind _draft;

    /// <summary>Lo que un perfil propone para este tweak (nada hasta que se carga un borrador). No se aplica hasta aceptarlo.</summary>
    public DraftKind Draft
    {
        get => _draft;
        set
        {
            if (SetProperty(ref _draft, value))
            {
                OnPropertyChanged(nameof(IsPending));
                OnPropertyChanged(nameof(DraftText));
                AcceptDraftCommand.NotifyCanExecuteChanged();
                RejectDraftCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public bool IsPending => _draft != DraftKind.None;
    public string DraftText => T(_draft switch
    {
        DraftKind.Enable => "Tweaks.Draft.Enable",
        DraftKind.DisableNative => "Tweaks.Draft.DisableNative",
        _ => "Tweaks.Draft.Disable",
    });

    public AsyncRelayCommand AcceptDraftCommand { get; }
    public RelayCommand RejectDraftCommand { get; }

    /// <summary>Los pone la vista de tweaks: aceptar aplica el cambio; rechazar lo descarta.</summary>
    public Func<TweakItemViewModel, Task>? AcceptDraftHandler { get; set; }
    public Action<TweakItemViewModel>? RejectDraftHandler { get; set; }

    public TweakBase Tweak { get; }

    /// <summary>Se dispara en el hilo de UI cuando cambia el estado real del tweak (tras aplicar/revertir/escanear).</summary>
    public event Action<TweakItemViewModel>? StateChanged;

    public string Id => Tweak.Id;
    public string Name => T(Tweak.NameKey);
    public string Description => T(Tweak.DescriptionKey);
    public bool RequiresReboot => Tweak.RequiresReboot;
    public bool Recommended => Tweak.Recommended;
    public Rating Impact => Tweak.Impact;

    public string ImpactLabel => $"{T("Tweaks.Impact")}: {RatingText(Tweak.Impact)}";
    public string RiskLabel => $"{T("Tweaks.RiskLabel")}: {RatingText(Tweak.Risk)}";

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                OnPropertyChanged(nameof(IsIdle));
                AcceptDraftCommand.NotifyCanExecuteChanged();
                RejectDraftCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public bool IsIdle => !_isBusy;

    public string? Error
    {
        get => _error;
        private set => SetProperty(ref _error, value);
    }

    /// <summary>Estado real del tweak. Al fijarlo desde la UI (interruptor) se aplica o revierte en segundo plano.</summary>
    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (value == _isActive || _isBusy)
                return;

            _ = ToggleAsync(value);
        }
    }

    /// <summary>Actualiza el estado mostrado sin ejecutar nada (resultado de un escaneo).</summary>
    public void SetStateFromScan(bool active)
    {
        if (_isActive == active)
            return;

        _isActive = active;
        OnPropertyChanged(nameof(IsActive));
        StateChanged?.Invoke(this);
    }

    public async Task RefreshAsync()
    {
        var active = await Task.Run(() => _service.SafeIsActive(Tweak));
        SetStateFromScan(active);
    }

    public Task ApplyAsync() => ToggleAsync(true);

    public Task RevertAsync() => ToggleAsync(false);

    private bool _isVisible = true;

    /// <summary>false cuando el filtro de búsqueda lo oculta.</summary>
    public bool IsVisible
    {
        get => _isVisible;
        set => SetProperty(ref _isVisible, value);
    }

    /// <summary>true si el texto aparece en el nombre o en la descripción (en el idioma actual).</summary>
    public bool Matches(string filter) =>
        string.IsNullOrWhiteSpace(filter)
        || Name.Contains(filter, StringComparison.CurrentCultureIgnoreCase)
        || Description.Contains(filter, StringComparison.CurrentCultureIgnoreCase);

    private async Task ToggleAsync(bool target)
    {
        IsBusy = true;
        Error = null;

        try
        {
            var result = await Task.Run(() => target ? _service.Apply(Tweak) : _service.Revert(Tweak));
            if (!result.Success)
                Error = result.Error;

            // Se vuelve a leer el estado REAL: si algo falló el interruptor vuelve a su posición verdadera.
            var actual = await Task.Run(() => _service.SafeIsActive(Tweak));
            _isActive = actual;
            OnPropertyChanged(nameof(IsActive));
            StateChanged?.Invoke(this);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private static string RatingText(Rating rating) => rating switch
    {
        Rating.Low => T("Tweaks.ImpactLow"),
        Rating.Medium => T("Tweaks.ImpactMedium"),
        _ => T("Tweaks.ImpactHigh"),
    };
}
