using WinForge.Views;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.Input;
using WinForge.Core.Platform;
using WinForge.Core.Profiles;
using WinForge.Core.Tweaks;
using WinForge.Services;

namespace WinForge.ViewModels;

/// <summary>Una categoría de la lista, con acciones para activar o desactivar todos sus tweaks de una vez.</summary>
public sealed class TweakGroup : LocalizedObject
{
    private bool _isVisible = true;

    public TweakGroup(TweakCategory category, IEnumerable<TweakItemViewModel> items, TweaksViewModel owner)
    {
        Category = category;
        Items = new ObservableCollection<TweakItemViewModel>(items);

        EnableAllCommand = new AsyncRelayCommand(
            () => owner.RunBatchAsync(Items.Where(i => !i.IsActive), enable: true),
            () => !owner.IsBusy);
        DisableAllCommand = new AsyncRelayCommand(
            () => owner.RunBatchAsync(Items.Where(i => i.IsActive), enable: false),
            () => !owner.IsBusy);

        owner.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(TweaksViewModel.IsBusy))
            {
                EnableAllCommand.NotifyCanExecuteChanged();
                DisableAllCommand.NotifyCanExecuteChanged();
            }
        };
    }

    public TweakCategory Category { get; }
    public string Title => T($"Tweaks.Category.{Category}");
    public ObservableCollection<TweakItemViewModel> Items { get; }

    public AsyncRelayCommand EnableAllCommand { get; }
    public AsyncRelayCommand DisableAllCommand { get; }

    /// <summary>false cuando el filtro de búsqueda oculta todos los tweaks de la categoría.</summary>
    public bool IsVisible
    {
        get => _isVisible;
        set => SetProperty(ref _isVisible, value);
    }
}

/// <summary>Vista "Tweaks": interruptores agrupados por categoría, búsqueda, acciones masivas y escaneo del estado real.</summary>
public sealed class TweaksViewModel : LocalizedObject
{
    private readonly TweakService _service;
    private bool _isScanning;
    private bool _isBatching;
    private bool _needsReboot;
    private int _scanned;
    private string _searchText = string.Empty;
    private string _batchStatus = string.Empty;

    public TweaksViewModel(TweakService service)
    {
        _service = service;

        AllItems = service.All.Select(t => new TweakItemViewModel(t, service)).ToList();
        foreach (var item in AllItems)
        {
            item.StateChanged += OnItemStateChanged;
            item.AcceptDraftHandler = AcceptDraftAsync;
            item.RejectDraftHandler = RejectDraft;
        }

        AcceptAllCommand = new AsyncRelayCommand(AcceptAllAsync, () => !IsBusy && PendingCount > 0);
        RejectAllCommand = new RelayCommand(RejectAll, () => !IsBusy && PendingCount > 0);
        CloseDraftCommand = new RelayCommand(CloseDraft);
        ClearProfileCommand = new RelayCommand(ClearProfile);
        OpenAppearanceCommand = new RelayCommand(OpenAppearance);
        AcceptRamCommand = new RelayCommand(AcceptRam, () => RamPending && !IsBusy);
        RejectRamCommand = new RelayCommand(RejectRam, () => RamPending && !IsBusy);

        Groups = new ObservableCollection<TweakGroup>(
            AllItems.GroupBy(i => i.Tweak.Category)
                    .OrderBy(g => g.Key)
                    .Select(g => new TweakGroup(g.Key, g, this)));

        ScanCommand = new AsyncRelayCommand(ScanAsync, () => !IsBusy);
        RevertAllCommand = new AsyncRelayCommand(RevertAllAsync, () => !IsBusy);
        EnableRecommendedCommand = new AsyncRelayCommand(EnableRecommendedAsync, () => !IsBusy);
        EnableEverythingCommand = new AsyncRelayCommand(EnableEverythingAsync, () => !IsBusy);
    }

    public TweakService Service => _service;
    public IReadOnlyList<TweakItemViewModel> AllItems { get; }
    public ObservableCollection<TweakGroup> Groups { get; }

    public AsyncRelayCommand ScanCommand { get; }
    public AsyncRelayCommand RevertAllCommand { get; }
    public AsyncRelayCommand EnableRecommendedCommand { get; }
    public AsyncRelayCommand EnableEverythingCommand { get; }

    /// <summary>Se dispara cada vez que cambia el estado de cualquier tweak.</summary>
    public event Action? StateChanged;

    public bool IsScanning
    {
        get => _isScanning;
        private set
        {
            if (SetProperty(ref _isScanning, value))
                NotifyBusyChanged();
        }
    }

    /// <summary>true mientras se escanea o se ejecuta una acción masiva: los botones se desactivan.</summary>
    public bool IsBusy => _isScanning || _isBatching;

    public int Scanned
    {
        get => _scanned;
        private set => SetProperty(ref _scanned, value);
    }

    public int Total => AllItems.Count;

    public bool NeedsReboot
    {
        get => _needsReboot;
        private set => SetProperty(ref _needsReboot, value);
    }

    public int ActiveCount => AllItems.Count(i => i.IsActive);

    public string BatchStatus
    {
        get => _batchStatus;
        private set => SetProperty(ref _batchStatus, value);
    }

    public bool HasBatchStatus => _isBatching;

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value ?? string.Empty))
            {
                OnPropertyChanged(nameof(HasNoSearch));
                ApplyFilter();
            }
        }
    }

    public bool HasNoSearch => _searchText.Length == 0;
    public bool HasNoProfileSelected => _selectedProfile is null;

    // ------------------------------------------------------------- escaneo

    public async Task ScanAsync()
    {
        if (IsBusy)
            return;

        IsScanning = true;
        Scanned = 0;

        try
        {
            // Los tweaks se consultan en paralelo (de 6 en 6): cada uno puede lanzar un proceso (bcdedit, powershell…).
            using var gate = new SemaphoreSlim(6);
            await Task.WhenAll(AllItems.Select(async item =>
            {
                await gate.WaitAsync();
                try
                {
                    await item.RefreshAsync();
                }
                finally
                {
                    gate.Release();
                    Scanned++; // se ejecuta en el hilo de UI (la continuación vuelve al contexto de sincronización)
                }
            }));
        }
        finally
        {
            IsScanning = false;
            StateChanged?.Invoke();
        }
    }

    // ---------------------------------------------------- acciones masivas

    /// <summary>Activa o desactiva los tweaks indicados uno a uno (en segundo plano) mostrando el progreso.</summary>
    public async Task RunBatchAsync(IEnumerable<TweakItemViewModel> items, bool enable)
    {
        if (IsBusy)
            return;

        var pending = items.ToList();
        if (pending.Count == 0)
            return;

        SetBatching(true);
        try
        {
            for (var i = 0; i < pending.Count; i++)
            {
                BatchStatus = $"{T(enable ? "Tweaks.Enabling" : "Tweaks.Disabling")} {i + 1}/{pending.Count}: {pending[i].Name}";
                if (enable)
                    await pending[i].ApplyAsync();
                else
                    await pending[i].RevertAsync();
            }
        }
        finally
        {
            SetBatching(false);
            BatchStatus = string.Empty;
            StateChanged?.Invoke();
        }
    }

    private Task EnableRecommendedAsync() =>
        RunBatchAsync(AllItems.Where(i => i.Recommended && !i.IsActive), enable: true);

    private async Task EnableEverythingAsync()
    {
        var answer = Dialogs.Show(T("Tweaks.ConfirmEnableAll"), T("Common.ConfirmTitle"),
            MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes)
            return;

        await RunBatchAsync(AllItems.Where(i => !i.IsActive), enable: true);
    }

    private async Task RevertAllAsync()
    {
        var answer = Dialogs.Show(T("Tweaks.ConfirmRevertAll"), T("Common.ConfirmTitle"),
            MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
            return;

        SetBatching(true);
        BatchStatus = T("Tweaks.Reverting");
        try
        {
            await Task.Run(() => _service.RevertAllModified());
        }
        finally
        {
            SetBatching(false);
            BatchStatus = string.Empty;
        }

        NeedsReboot = false;
        await ScanAsync();
    }

    private void SetBatching(bool value)
    {
        _isBatching = value;
        OnPropertyChanged(nameof(HasBatchStatus));
        NotifyBusyChanged();
    }

    private void NotifyBusyChanged()
    {
        OnPropertyChanged(nameof(IsBusy));
        ScanCommand.NotifyCanExecuteChanged();
        RevertAllCommand.NotifyCanExecuteChanged();
        EnableRecommendedCommand.NotifyCanExecuteChanged();
        EnableEverythingCommand.NotifyCanExecuteChanged();
    }

    // ------------------------------------------------- perfil como borrador

    private ProfileService? _profiles;
    private Profile? _draftProfile;
    private Profile? _selectedProfile;
    private bool _loadingDraft;
    private bool _ramPending;
    private bool _showOnlyPending = true;
    private int _accepted;
    private int _rejected;
    private int _alreadyOk;
    private string _draftDone = string.Empty;

    public ObservableCollection<Profile> Profiles { get; } = new();

    public AsyncRelayCommand AcceptAllCommand { get; private set; } = null!;
    public RelayCommand RejectAllCommand { get; private set; } = null!;
    public RelayCommand CloseDraftCommand { get; private set; } = null!;

    /// <summary>Deja la app sin ningún perfil: cierra el borrador y quita la marca del perfil aplicado (los tweaks se quedan como están).</summary>
    public RelayCommand ClearProfileCommand { get; private set; } = null!;

    /// <summary>Abre el cuadro de Windows «Opciones de rendimiento» (efectos visuales, animaciones, transparencias…).</summary>
    public RelayCommand OpenAppearanceCommand { get; private set; } = null!;

    /// <summary>true si hay un perfil elegido en la lista o aplicado antes (para mostrar el botón de quitarlo).</summary>
    public bool HasProfileToClear => _selectedProfile is not null || _draftProfile is not null || SettingsService.Current.ActiveProfileId is not null;

    public string ActiveProfileText
    {
        get
        {
            var id = SettingsService.Current.ActiveProfileId;
            var profile = id is null ? null : Profiles.FirstOrDefault(p => p.Id == id) ?? _profiles?.LoadAll().FirstOrDefault(p => p.Id == id);
            return profile is null ? string.Empty : T("Tweaks.Profile.Active", profile.DisplayName);
        }
    }

    private void ClearProfile()
    {
        CloseDraft();
        _profiles?.ClearActive();
        OnPropertyChanged(nameof(HasProfileToClear));
        OnPropertyChanged(nameof(ActiveProfileText));
        RamSettingsApplied?.Invoke();
    }

    private void OpenAppearance()
    {
        try
        {
            // El mismo cuadro que "Configuración avanzada del sistema → Rendimiento → Configuración".
            var path = Path.Combine(Environment.SystemDirectory, "SystemPropertiesPerformance.exe");
            var existing = ForegroundHelper.Prepare();
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            _ = ForegroundHelper.WatchAsync(existing, 10);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException)
        {
            Dialogs.Show(ex.Message, T("Common.Error"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
    public RelayCommand AcceptRamCommand { get; private set; } = null!;
    public RelayCommand RejectRamCommand { get; private set; } = null!;

    /// <summary>Se ejecuta cuando el borrador cambia la configuración del Motor de RAM (para que su pestaña lo refleje).</summary>
    public Action? RamSettingsApplied { get; set; }

    public void AttachProfiles(ProfileService profiles)
    {
        _profiles = profiles;
        RefreshProfiles();
    }

    /// <summary>Vuelve a leer los perfiles (integrados y propios) por si se creó o editó alguno.</summary>
    public void RefreshProfiles()
    {
        if (_profiles is null || _draftProfile is not null)
            return;

        Profiles.Clear();
        foreach (var profile in _profiles.LoadAll())
            Profiles.Add(profile);
    }

    /// <summary>Elegir un perfil en la lista NO aplica nada: lo carga como borrador para revisarlo.</summary>
    public Profile? SelectedProfile
    {
        get => _selectedProfile;
        set
        {
            if (!SetProperty(ref _selectedProfile, value))
                return;

            OnPropertyChanged(nameof(HasNoProfileSelected));
            if (value is not null && !_loadingDraft)
                _ = LoadDraftAsync(value);
        }
    }

    public bool HasDraft => _draftProfile is not null;
    public string DraftTitle => _draftProfile is null ? string.Empty : T("Tweaks.Draft.Title", _draftProfile.DisplayName);
    public int PendingCount => AllItems.Count(i => i.IsPending) + (_ramPending ? 1 : 0);
    public bool HasPending => PendingCount > 0;
    public bool DraftFinished => _draftDone.Length > 0;
    public string DraftDone => _draftDone;
    public bool RamPending => _ramPending;

    public string DraftSummary => _draftProfile is null
        ? string.Empty
        : PendingCount == 0
            ? string.Empty
            : T("Tweaks.Draft.Summary", PendingCount, _alreadyOk);

    /// <summary>Los cambios que entran en «Aceptar todos» (sin lo que ya tenías de antes).</summary>
    public int AcceptAllCount => AllItems.Count(i => i.IsPending && i.Draft != DraftKind.DisableNative) + (_ramPending ? 1 : 0);

    /// <summary>Cuántos cambios quitan algo que ya tenías activo de antes (se deciden uno a uno).</summary>
    public int NativeCount => AllItems.Count(i => i.Draft == DraftKind.DisableNative);

    public bool HasNative => NativeCount > 0;
    public string NativeNote => T("Tweaks.Draft.NativeNote", NativeCount);

    public string AcceptAllText => T("Tweaks.Draft.AcceptAll", AcceptAllCount);

    /// <summary>Mostrar solo los cambios que propone el perfil (para revisarlos sin ruido).</summary>
    public bool ShowOnlyPending
    {
        get => _showOnlyPending;
        set
        {
            if (SetProperty(ref _showOnlyPending, value))
                ApplyFilter();
        }
    }

    public async Task LoadDraftAsync(Profile profile)
    {
        // Si ahora mismo se está analizando o aplicando algo, se espera a que termine (nunca se ignora la petición en silencio).
        for (var waited = 0; IsBusy && waited < 600; waited++)
            await Task.Delay(200);

        if (IsBusy)
            return;

        // El estado real se comprueba antes de proponer nada (si aún no se analizó).
        if (Scanned < Total)
            await ScanAsync();

        ResetDraft();
        _draftProfile = profile;

        var wanted = new HashSet<string>(profile.TweakIds, StringComparer.Ordinal);
        foreach (var item in AllItems)
        {
            var kind = DraftKind.None;
            if (profile.RevertAll)
            {
                // Un perfil "de fábrica" propone deshacer todo lo que esta app activó.
                if (_service.HasBackup(item.Tweak))
                    kind = DraftKind.Disable;
            }
            else if (wanted.Contains(item.Id))
            {
                if (!item.IsActive)
                    kind = DraftKind.Enable;
                else
                    _alreadyOk++;
            }
            else if (_service.HasBackup(item.Tweak))
            {
                // Lo que esta app había activado y el perfil nuevo no incluye: se propone quitarlo.
                kind = DraftKind.Disable;
            }
            else if (item.IsActive)
            {
                // Lo que ya estaba activo antes de usar la app y el perfil no incluye: también se muestra (para ver TODO lo que cambiaría),
                // pero aparte y sin entrar en «Aceptar todos»: es algo que el usuario tenía de antes.
                kind = DraftKind.DisableNative;
            }

            item.Draft = kind;
        }

        _ramPending = _profiles?.RamDiffers(profile) == true;
        _showOnlyPending = PendingCount > 0;
        if (PendingCount == 0)
            _draftDone = T("Tweaks.Draft.NothingToDo", profile.DisplayName);

        NotifyDraft();
        ApplyFilter();
    }

    private void ResetDraft()
    {
        foreach (var item in AllItems)
            item.Draft = DraftKind.None;

        _draftProfile = null;
        _ramPending = false;
        _accepted = _rejected = _alreadyOk = 0;
        _draftDone = string.Empty;
    }

    private void CloseDraft()
    {
        ResetDraft();
        _loadingDraft = true;
        SelectedProfile = null;
        _loadingDraft = false;
        _showOnlyPending = true;
        NotifyDraft();
        ApplyFilter();
    }

    private void NotifyDraft()
    {
        OnPropertyChanged(nameof(HasDraft));
        OnPropertyChanged(nameof(DraftTitle));
        OnPropertyChanged(nameof(PendingCount));
        OnPropertyChanged(nameof(HasPending));
        OnPropertyChanged(nameof(DraftSummary));
        OnPropertyChanged(nameof(AcceptAllText));
        OnPropertyChanged(nameof(AcceptAllCount));
        OnPropertyChanged(nameof(HasNative));
        OnPropertyChanged(nameof(NativeNote));
        OnPropertyChanged(nameof(DraftFinished));
        OnPropertyChanged(nameof(DraftDone));
        OnPropertyChanged(nameof(RamPending));
        OnPropertyChanged(nameof(ShowOnlyPending));
        OnPropertyChanged(nameof(HasProfileToClear));
        OnPropertyChanged(nameof(ActiveProfileText));
        AcceptAllCommand.NotifyCanExecuteChanged();
        RejectAllCommand.NotifyCanExecuteChanged();
        AcceptRamCommand.NotifyCanExecuteChanged();
        RejectRamCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Se llama después de aceptar o rechazar algo: si no queda nada pendiente, el borrador termina con un resumen.</summary>
    private void AfterDecision()
    {
        if (_draftProfile is not null && PendingCount == 0 && !DraftFinished)
        {
            if (_accepted > 0)
                _profiles?.MarkApplied(_draftProfile, _accepted, 0, 0);

            _draftDone = T("Tweaks.Draft.Done", _draftProfile.DisplayName, _accepted, _rejected);
            _showOnlyPending = false;
        }

        NotifyDraft();
        ApplyFilter();
    }

    /// <summary>Aplica UN cambio propuesto. Si falla se queda pendiente con el error a la vista (se puede reintentar o rechazar).</summary>
    private async Task AcceptCoreAsync(TweakItemViewModel item)
    {
        var enable = item.Draft == DraftKind.Enable;
        if (enable)
            await item.ApplyAsync();
        else
            await item.RevertAsync();

        // Si el aviso de cambio de estado ya lo dio por resuelto (OnItemStateChanged), no se cuenta dos veces.
        if (item.IsPending && item.IsActive == enable && string.IsNullOrEmpty(item.Error))
        {
            item.Draft = DraftKind.None;
            _accepted++;
        }
    }

    private async Task AcceptDraftAsync(TweakItemViewModel item)
    {
        if (IsBusy || !item.IsPending)
            return;

        await AcceptCoreAsync(item);
        AfterDecision();
    }

    private void RejectDraft(TweakItemViewModel item)
    {
        if (!item.IsPending)
            return;

        item.Draft = DraftKind.None;
        _rejected++;
        AfterDecision();
    }

    private async Task AcceptAllAsync()
    {
        if (IsBusy)
            return;

        // «Aceptar todos» no toca lo que ya tenías de antes (DisableNative): eso se acepta uno a uno.
        var pending = AllItems.Where(i => i.IsPending && i.Draft != DraftKind.DisableNative).ToList();
        SetBatching(true);
        try
        {
            for (var i = 0; i < pending.Count; i++)
            {
                BatchStatus = $"{T("Tweaks.Draft.Applying")} {i + 1}/{pending.Count}: {pending[i].Name}";
                await AcceptCoreAsync(pending[i]);
            }

            if (_ramPending)
                AcceptRam();
        }
        finally
        {
            SetBatching(false);
            BatchStatus = string.Empty;
            StateChanged?.Invoke();
        }

        AfterDecision();
    }

    private void RejectAll()
    {
        foreach (var item in AllItems.Where(i => i.IsPending))
        {
            item.Draft = DraftKind.None;
            _rejected++;
        }

        if (_ramPending)
        {
            _ramPending = false;
            _rejected++;
        }

        AfterDecision();
    }

    private void AcceptRam()
    {
        if (_draftProfile is null || !_ramPending)
            return;

        _profiles?.ApplyRam(_draftProfile);
        RamSettingsApplied?.Invoke();
        _ramPending = false;
        _accepted++;
        AfterDecision();
    }

    private void RejectRam()
    {
        if (!_ramPending)
            return;

        _ramPending = false;
        _rejected++;
        AfterDecision();
    }

    // ------------------------------------------------------------ búsqueda

    private void ApplyFilter()
    {
        var onlyPending = _draftProfile is not null && _showOnlyPending && !DraftFinished;
        foreach (var group in Groups)
        {
            foreach (var item in group.Items)
                item.IsVisible = item.Matches(_searchText) && (!onlyPending || item.IsPending);

            group.IsVisible = group.Items.Any(i => i.IsVisible);
        }
    }

    protected override void OnLanguageChanged()
    {
        base.OnLanguageChanged();
        if (_searchText.Length > 0)
            ApplyFilter();
    }

    private void OnItemStateChanged(TweakItemViewModel item)
    {
        if (item.IsActive && item.RequiresReboot && !IsScanning)
            NeedsReboot = true;

        // Si el usuario deja el tweak justo como proponía el borrador (con su propio interruptor), la propuesta queda resuelta.
        if (item.IsPending && ((item.Draft == DraftKind.Enable) == item.IsActive))
        {
            item.Draft = DraftKind.None;
            _accepted++;
            AfterDecision();
        }

        OnPropertyChanged(nameof(ActiveCount));
        StateChanged?.Invoke();
    }

    /// <summary>Marca que hay que reiniciar (lo usa la aplicación de perfiles).</summary>
    public void FlagReboot() => NeedsReboot = true;
}
