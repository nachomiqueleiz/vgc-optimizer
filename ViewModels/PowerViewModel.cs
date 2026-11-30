using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Input;
using WinForge.Core.Common;
using WinForge.Core.Platform;
using WinForge.Services;

namespace WinForge.ViewModels;

/// <summary>Tarjeta de uno de los tres planes VGC (MAX, Balanced, Saver).</summary>
public sealed class VgcPlanCard : LocalizedObject
{
    private VgcPlanStatus _status = new(VgcPlanState.NotInstalled, 0, 0);
    private bool _isActive;
    private bool _isRecommended;
    private bool _busy;

    public VgcPlanCard(VgcPlanDefinition definition, Func<VgcPlanCard, Task> activate, Func<VgcPlanCard, Task> repair, Func<VgcPlanCard, Task> remove)
    {
        Definition = definition;
        ActivateCommand = new AsyncRelayCommand(() => activate(this), () => !_busy && !_isActive);
        RepairCommand = new AsyncRelayCommand(() => repair(this), () => !_busy && IsModified);
        RemoveCommand = new AsyncRelayCommand(() => remove(this), () => !_busy && IsInstalled);

        var color = definition.Kind switch
        {
            VgcPlanKind.Max => Color.FromRgb(0x7C, 0x3A, 0xED),
            VgcPlanKind.Balanced => Color.FromRgb(0x38, 0xBD, 0xF8),
            _ => Color.FromRgb(0x34, 0xD3, 0x99),
        };
        AccentBrush = new SolidColorBrush(color);
        AccentBrush.Freeze();
    }

    public VgcPlanDefinition Definition { get; }
    public VgcPlanKind Kind => Definition.Kind;
    public string Guid => Definition.Guid;
    public Brush AccentBrush { get; }

    public AsyncRelayCommand ActivateCommand { get; }
    public AsyncRelayCommand RepairCommand { get; }
    public AsyncRelayCommand RemoveCommand { get; }

    private string Prefix => $"Power.{Kind}";

    public string Name => Definition.Name;
    public string Tag => T($"{Prefix}.Tag");
    public string Description => T($"{Prefix}.Desc");
    public string Spec1 => T($"{Prefix}.Spec1");
    public string Spec2 => T($"{Prefix}.Spec2");
    public string Spec3 => T($"{Prefix}.Spec3");
    public string Ideal => T($"{Prefix}.Ideal");

    public bool IsInstalled => _status.State != VgcPlanState.NotInstalled;
    public bool IsModified => _status.State == VgcPlanState.Modified;
    public bool IsReady => _status.State == VgcPlanState.Ready;

    public bool IsActive => _isActive;
    public bool IsRecommended => _isRecommended;

    public string ActivateLabel => T(IsReady ? "Power.Action.Activate" : IsModified ? "Power.Action.RepairActivate" : "Power.Action.Create");

    public string StatusText => _status.State switch
    {
        VgcPlanState.NotInstalled => T("Power.State.NotInstalled"),
        VgcPlanState.Ready => T("Power.State.Ready", _status.Correct, _status.Total),
        _ => T("Power.State.Modified", _status.Correct, _status.Total),
    };

    public bool IsBusy
    {
        get => _busy;
        set
        {
            if (SetProperty(ref _busy, value))
                NotifyCommands();
        }
    }

    public void Update(VgcPlanStatus status, bool isActive, bool isRecommended)
    {
        _status = status;
        _isActive = isActive;
        _isRecommended = isRecommended;
        OnPropertyChanged(string.Empty);
        NotifyCommands();
    }

    public void UpdateFlags(bool isActive, bool isRecommended)
    {
        _isActive = isActive;
        _isRecommended = isRecommended;
        OnPropertyChanged(nameof(IsActive));
        OnPropertyChanged(nameof(IsRecommended));
        NotifyCommands();
    }

    private void NotifyCommands()
    {
        ActivateCommand.NotifyCanExecuteChanged();
        RepairCommand.NotifyCanExecuteChanged();
        RemoveCommand.NotifyCanExecuteChanged();
    }
}

/// <summary>Un plan de energía que no es de VGC (de Windows, del fabricante o creado por el usuario).</summary>
public sealed class PlanRow : LocalizedObject
{
    public PlanRow(PowerPlans.Plan plan, Func<PlanRow, Task> activate)
    {
        Plan = plan;
        ActivateCommand = new AsyncRelayCommand(() => activate(this), () => !plan.IsActive);
    }

    public PowerPlans.Plan Plan { get; }
    public string Name => Plan.Name;
    public bool IsActive => Plan.IsActive;
    public AsyncRelayCommand ActivateCommand { get; }
}

/// <summary>
/// Vista "Energía": recomienda un plan según cómo se usa el equipo ahora mismo, deja elegir entre los planes que ya existen y
/// ofrece los tres planes de VGC (MAX, Balanced y Saver), verificados con powercfg.
/// </summary>
public sealed class PowerViewModel : LocalizedObject, IActivatable
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(5) };

    private bool _busy;
    private bool _refreshing;
    private string _status = string.Empty;
    private string _activeName = "—";
    private string _contextText = string.Empty;
    private string _recommendationText = string.Empty;
    private VgcPlanKind? _recommended;
    private string? _runningGame;

    public PowerViewModel()
    {
        foreach (var definition in VgcPowerPlans.All)
            Cards.Add(new VgcPlanCard(definition, c => ActivateAsync(c), c => RepairAsync(c), c => RemoveAsync(c)));

        RefreshCommand = new AsyncRelayCommand(RefreshAsync);
        ApplyRecommendationCommand = new AsyncRelayCommand(ApplyRecommendationAsync, () => !_busy && RecommendedCard is { IsActive: false });

        _timer.Tick += async (_, _) => await RefreshActiveAsync();
        UpdateContext();
    }

    public ObservableCollection<VgcPlanCard> Cards { get; } = new();
    public ObservableCollection<PlanRow> Others { get; } = new();

    public AsyncRelayCommand RefreshCommand { get; }
    public AsyncRelayCommand ApplyRecommendationCommand { get; }

    public string StatusText { get => _status; private set => SetProperty(ref _status, value); }
    public string ActiveName { get => _activeName; private set => SetProperty(ref _activeName, value); }
    public string ContextText { get => _contextText; private set => SetProperty(ref _contextText, value); }
    public string RecommendationText { get => _recommendationText; private set => SetProperty(ref _recommendationText, value); }

    public bool HasOthers => Others.Count > 0;
    public bool HasRecommendation => _recommended is not null;
    public bool RecommendationPending => RecommendedCard is { IsActive: false };
    public bool RecommendationDone => RecommendedCard is { IsActive: true };

    public string RecommendedName => RecommendedCard?.Name ?? string.Empty;
    public string ApplyRecommendationLabel => T("Power.Reco.Apply", RecommendedName);

    private VgcPlanCard? RecommendedCard => _recommended is { } kind ? Cards.FirstOrDefault(c => c.Kind == kind) : null;

    public bool IsBusy
    {
        get => _busy;
        private set
        {
            if (SetProperty(ref _busy, value))
            {
                foreach (var card in Cards)
                    card.IsBusy = value;

                ApplyRecommendationCommand.NotifyCanExecuteChanged();
            }
        }
    }

    /// <summary>Solo se consulta powercfg mientras la pestaña está en pantalla.</summary>
    public void SetActive(bool active)
    {
        if (active)
        {
            _timer.Start();
            _ = RefreshAsync();
        }
        else
        {
            _timer.Stop();
        }
    }

    // ----------------------------------------------------------------- lectura

    /// <summary>Lectura completa: lista de planes, estado verificado de los VGC y recomendación.</summary>
    public async Task RefreshAsync()
    {
        if (_refreshing)
            return;

        _refreshing = true;
        try
        {
            var snapshot = await Task.Run(() =>
            {
                var plans = PowerPlans.List();
                var statuses = Cards.ToDictionary(c => c.Kind, c => SafeStatus(c.Definition, plans));
                return (plans, statuses, game: FindRunningGame());
            });

            _runningGame = snapshot.game;
            Apply(snapshot.plans, snapshot.statuses);
        }
        catch (Exception ex)
        {
            StatusText = ex.Message;
        }
        finally
        {
            _refreshing = false;
        }
    }

    private static VgcPlanStatus SafeStatus(VgcPlanDefinition definition, IReadOnlyList<PowerPlans.Plan> plans)
    {
        try
        {
            return VgcPowerPlans.GetStatus(definition, plans);
        }
        catch (InvalidOperationException)
        {
            return new VgcPlanStatus(VgcPlanState.Modified, 0, definition.Values.Count(v => !v.Optional));
        }
    }

    /// <summary>Lectura ligera cada 5 s: solo qué plan está activo (por si se cambia desde Windows u otro programa).</summary>
    private async Task RefreshActiveAsync()
    {
        if (_refreshing || _busy)
            return;

        try
        {
            var plans = await Task.Run(PowerPlans.List);
            var activeGuid = plans.FirstOrDefault(p => p.IsActive)?.Guid;
            if (activeGuid is null)
                return;

            var currentActive = Cards.FirstOrDefault(c => c.IsActive)?.Guid ?? Others.FirstOrDefault(o => o.IsActive)?.Plan.Guid;
            if (!string.Equals(currentActive, activeGuid, StringComparison.OrdinalIgnoreCase))
                await RefreshAsync();
            else
                UpdateContext();
        }
        catch (Exception)
        {
            // Una lectura que falla no debe romper la vista: la próxima vuelta lo reintenta.
        }
    }

    private void Apply(List<PowerPlans.Plan> plans, Dictionary<VgcPlanKind, VgcPlanStatus> statuses)
    {
        var active = plans.FirstOrDefault(p => p.IsActive);
        ActiveName = active?.Name ?? "—";

        UpdateContext();
        _recommended = Recommend(out var reasonKey, out var reasonArg);

        foreach (var card in Cards)
        {
            card.Update(statuses[card.Kind],
                active is not null && active.Guid.Equals(card.Guid, StringComparison.OrdinalIgnoreCase),
                _recommended == card.Kind);
        }

        Others.Clear();
        foreach (var plan in plans.Where(p => !VgcPowerPlans.IsVgcPlan(p.Guid)).OrderByDescending(p => p.IsActive).ThenBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase))
            Others.Add(new PlanRow(plan, ActivateOtherAsync));

        _reasonKey = reasonKey;
        _reasonArg = reasonArg;
        UpdateRecommendationText();
    }

    private string _reasonKey = string.Empty;
    private object? _reasonArg;

    private void UpdateRecommendationText()
    {
        var card = RecommendedCard;
        RecommendationText = card is null
            ? string.Empty
            : _reasonArg is null ? T(_reasonKey, card.Name) : T(_reasonKey, card.Name, _reasonArg);

        OnPropertyChanged(nameof(HasOthers));
        OnPropertyChanged(nameof(HasRecommendation));
        OnPropertyChanged(nameof(RecommendationPending));
        OnPropertyChanged(nameof(RecommendationDone));
        OnPropertyChanged(nameof(RecommendedName));
        OnPropertyChanged(nameof(ApplyRecommendationLabel));
        ApplyRecommendationCommand.NotifyCanExecuteChanged();
    }

    protected override void OnLanguageChanged()
    {
        base.OnLanguageChanged();
        UpdateContext();
        UpdateRecommendationText();
    }

    // ------------------------------------------------------------ recomendación

    private static bool HasBattery => !System.Windows.Forms.SystemInformation.PowerStatus.BatteryChargeStatus.HasFlag(System.Windows.Forms.BatteryChargeStatus.NoSystemBattery);

    private static bool OnBattery => System.Windows.Forms.SystemInformation.PowerStatus.PowerLineStatus == System.Windows.Forms.PowerLineStatus.Offline;

    private static int BatteryPercent => (int)Math.Round(System.Windows.Forms.SystemInformation.PowerStatus.BatteryLifePercent * 100);

    private void UpdateContext()
    {
        var kind = T(HasBattery ? "Power.Type.Laptop" : "Power.Type.Desktop");
        var source = !HasBattery
            ? T("Power.Source.Ac")
            : OnBattery ? T("Power.Source.Battery", BatteryPercent) : T("Power.Source.AcCharging", BatteryPercent);

        ContextText = $"{kind}  ·  {source}";
    }

    /// <summary>Qué plan conviene ahora y por qué (clave de texto + dato opcional para el mensaje).</summary>
    private VgcPlanKind? Recommend(out string reasonKey, out object? reasonArg)
    {
        reasonArg = null;

        if (HasBattery && OnBattery)
        {
            var percent = BatteryPercent;
            if (percent <= 30)
            {
                reasonKey = "Power.Reco.BatteryLow";
                reasonArg = percent;
                return VgcPlanKind.Saver;
            }

            reasonKey = "Power.Reco.Battery";
            return VgcPlanKind.Balanced;
        }

        if (_runningGame is not null)
        {
            reasonKey = "Power.Reco.Gaming";
            reasonArg = _runningGame;
            return VgcPlanKind.Max;
        }

        reasonKey = HasBattery ? "Power.Reco.Plugged" : "Power.Reco.Desktop";
        return VgcPlanKind.Balanced;
    }

    /// <summary>Alguno de los juegos de la lista del Modo Juego está abierto.</summary>
    private static string? FindRunningGame()
    {
        foreach (var name in SettingsService.Current.GameMode.Games)
        {
            var process = ProcessControl.NormalizeName(name);
            if (process.Length == 0)
                continue;

            var matches = Process.GetProcessesByName(process);
            var found = matches.Length > 0;
            foreach (var match in matches)
                match.Dispose();

            if (found)
                return process;
        }

        return null;
    }

    // ----------------------------------------------------------------- acciones

    private Task ApplyRecommendationAsync() =>
        RecommendedCard is { } card ? ActivateAsync(card) : Task.CompletedTask;

    private Task ActivateAsync(VgcPlanCard card) => RunAsync(
        () => VgcPowerPlans.Activate(card.Definition),
        T("Log.PowerActivated", card.Name));

    private Task RepairAsync(VgcPlanCard card) => RunAsync(
        () => VgcPowerPlans.Install(card.Definition),
        T("Log.PowerRepaired", card.Name));

    private Task RemoveAsync(VgcPlanCard card) => RunAsync(
        () => VgcPowerPlans.Remove(card.Definition),
        T("Log.PowerRemoved", card.Name));

    private Task ActivateOtherAsync(PlanRow row) => RunAsync(
        () =>
        {
            if (!PowerPlans.SetActive(row.Plan.Guid))
                throw new InvalidOperationException(T("Power.Error.Activate", row.Name));
        },
        T("Log.PowerActivated", row.Name));

    private async Task RunAsync(Action work, string logMessage)
    {
        if (_busy)
            return;

        IsBusy = true;
        StatusText = string.Empty;
        try
        {
            await Task.Run(work);
            ChangeLog.Info(logMessage);
        }
        catch (Exception ex)
        {
            StatusText = ex.Message;
            ChangeLog.Error(ex.Message);
        }
        finally
        {
            IsBusy = false;
            await RefreshAsync();
        }
    }
}
