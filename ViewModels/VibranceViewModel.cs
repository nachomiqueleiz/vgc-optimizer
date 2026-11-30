using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Input;
using WinForge.Core.Common;
using WinForge.Core.Display;
using WinForge.Core.Platform;
using WinForge.Services;

namespace WinForge.ViewModels;

/// <summary>Vibrance de un programa de la lista.</summary>
public sealed class VibranceRuleItem : LocalizedObject
{
    private readonly Action _persist;

    private int _index;
    private bool _isFirst = true;
    private bool _isLast = true;

    public VibranceRuleItem(VibranceRule rule, Action persist, Action<VibranceRuleItem> remove, Action<VibranceRuleItem, int> move)
    {
        Rule = rule;
        _persist = persist;
        RemoveCommand = new RelayCommand(() => remove(this));
        MoveUpCommand = new RelayCommand(() => move(this, -1), () => !_isFirst);
        MoveDownCommand = new RelayCommand(() => move(this, 1), () => !_isLast);
    }

    public VibranceRule Rule { get; }
    public string Name => Rule.Name;
    public RelayCommand RemoveCommand { get; }
    public RelayCommand MoveUpCommand { get; }
    public RelayCommand MoveDownCommand { get; }

    /// <summary>Posición en la lista (1 = la de más prioridad).</summary>
    public string RankText => $"#{_index + 1}";

    public void SetPosition(int index, int count)
    {
        _index = index;
        _isFirst = index == 0;
        _isLast = index == count - 1;
        OnPropertyChanged(nameof(RankText));
        MoveUpCommand.NotifyCanExecuteChanged();
        MoveDownCommand.NotifyCanExecuteChanged();
    }
    public string PercentText => $"{Rule.Percent} %";

    public bool Enabled
    {
        get => Rule.Enabled;
        set
        {
            if (Rule.Enabled == value)
                return;

            Rule.Enabled = value;
            OnPropertyChanged(nameof(Enabled));
            _persist();
        }
    }

    public double Percent
    {
        get => Rule.Percent;
        set
        {
            var clamped = (int)Math.Clamp(Math.Round(value), 0, 100);
            if (Rule.Percent == clamped)
                return;

            Rule.Percent = clamped;
            OnPropertyChanged(nameof(Percent));
            OnPropertyChanged(nameof(PercentText));
            _persist();
        }
    }
}

/// <summary>
/// Vista "Vibrance": saturación de color de la pantalla, siempre (global) o solo con ciertos programas abiertos. Todo lo que
/// muestra sale del controlador de la gráfica (lectura real), y el servicio lo reaplica si el controlador lo devuelve a su valor normal.
/// </summary>
public sealed class VibranceViewModel : LocalizedObject, IActivatable
{
    private static readonly Brush OkBrush = Frozen(Color.FromRgb(0x34, 0xD3, 0x99));
    private static readonly Brush WarnBrush = Frozen(Color.FromRgb(0xF5, 0xA5, 0x24));
    private static readonly Brush NeutralBrush = Frozen(Color.FromRgb(0x9A, 0x9A, 0xA8));

    private static Brush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private readonly VibranceService _service;
    private readonly DispatcherTimer _debounce = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private readonly DispatcherTimer _poll = new() { Interval = TimeSpan.FromSeconds(2) };

    private string _newName = string.Empty;
    private double _newPercent = 60;
    private bool _loadingRunning;
    private bool _active;

    public VibranceViewModel(VibranceService service)
    {
        _service = service;

        foreach (var rule in Settings.Apps)
            Rules.Add(new VibranceRuleItem(rule, SchedulePersist, RemoveRule, MoveRule));

        RefreshPositions();

        AddCommand = new RelayCommand(AddRule, () => !string.IsNullOrWhiteSpace(NewName));
        RefreshRunningCommand = new AsyncRelayCommand(LoadRunningAsync);

        _debounce.Tick += (_, _) =>
        {
            _debounce.Stop();
            Persist();
        };

        // Mientras la pestaña está a la vista se muestra siempre lo que el controlador informa en ese momento.
        _service.Changed += () => Application.Current?.Dispatcher.InvokeAsync(() =>
        {
            if (_active)
                OnPropertyChanged(string.Empty);
        });

        _poll.Tick += (_, _) => _service.Refresh();
    }

    private static VibranceSettings Settings => SettingsService.Current.Vibrance;

    public ObservableCollection<VibranceRuleItem> Rules { get; } = new();
    public ObservableCollection<string> Running { get; } = new();
    public RelayCommand AddCommand { get; }
    public AsyncRelayCommand RefreshRunningCommand { get; }

    public bool HasRules => Rules.Count > 0;

    // ------------------------------------------------------------- configuración

    public bool GlobalEnabled
    {
        get => Settings.GlobalEnabled;
        set
        {
            if (Settings.GlobalEnabled == value)
                return;

            Settings.GlobalEnabled = value;
            Persist();
            ChangeLog.Info(T(value ? "Log.VibranceGlobalOn" : "Log.VibranceGlobalOff", Settings.GlobalPercent));
            OnPropertyChanged(string.Empty);
        }
    }

    public double GlobalPercent
    {
        get => Settings.GlobalPercent;
        set
        {
            var clamped = (int)Math.Clamp(Math.Round(value), 0, 100);
            if (Settings.GlobalPercent == clamped)
                return;

            Settings.GlobalPercent = clamped;
            OnPropertyChanged(nameof(GlobalPercent));
            OnPropertyChanged(nameof(GlobalPercentText));
            SchedulePersist();
        }
    }

    public string GlobalPercentText => $"{Settings.GlobalPercent} %";

    public string NewName
    {
        get => _newName;
        set
        {
            if (SetProperty(ref _newName, value))
                AddCommand.NotifyCanExecuteChanged();
        }
    }

    public double NewPercent
    {
        get => _newPercent;
        set
        {
            if (SetProperty(ref _newPercent, Math.Clamp(Math.Round(value), 0, 100)))
                OnPropertyChanged(nameof(NewPercentText));
        }
    }

    public string NewPercentText => $"{NewPercent:0} %";

    /// <summary>Los cambios del slider se guardan y se aplican cuando se deja de mover (no en cada paso).</summary>
    private void SchedulePersist()
    {
        _debounce.Stop();
        _debounce.Start();
    }

    private void Persist()
    {
        SettingsService.Save();
        _service.Apply(Settings);
        OnPropertyChanged(nameof(HasRules));
    }

    private void AddRule()
    {
        var name = ProcessControl.NormalizeName(NewName);
        if (name.Length == 0)
            return;

        // Un solo valor por programa: si ya estaba, se sustituye.
        var existing = Rules.FirstOrDefault(r => r.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            Settings.Apps.Remove(existing.Rule);
            Rules.Remove(existing);
        }


        var rule = new VibranceRule { Name = name, Percent = (int)NewPercent, Enabled = true };
        Settings.Apps.Add(rule);
        Rules.Add(new VibranceRuleItem(rule, SchedulePersist, RemoveRule, MoveRule));
        RefreshPositions();
        NewName = string.Empty;
        ChangeLog.Info(T("Log.VibranceAppAdded", name, rule.Percent));
        Persist();
    }

    private void RemoveRule(VibranceRuleItem item)
    {
        Settings.Apps.Remove(item.Rule);
        Rules.Remove(item);
        RefreshPositions();
        Persist();
    }

    /// <summary>Sube (-1) o baja (+1) un programa en la lista: el orden es la prioridad (el de arriba gana).</summary>
    private void MoveRule(VibranceRuleItem item, int delta)
    {
        var from = Rules.IndexOf(item);
        var to = from + delta;
        if (from < 0 || to < 0 || to >= Rules.Count)
            return;

        Rules.Move(from, to);

        // El orden guardado (y el que usa el servicio) es el de la lista de la pantalla.
        Settings.Apps.Clear();
        foreach (var rule in Rules)
            Settings.Apps.Add(rule.Rule);

        RefreshPositions();
        Persist();
    }

    private void RefreshPositions()
    {
        for (var i = 0; i < Rules.Count; i++)
            Rules[i].SetPosition(i, Rules.Count);
    }

    /// <summary>Programas abiertos con ventana: la forma más fácil de añadir el juego que estás ejecutando.</summary>
    public async Task LoadRunningAsync()
    {
        if (_loadingRunning)
            return;

        _loadingRunning = true;
        try
        {
            var names = await Task.Run(() =>
            {
                var found = new SortedSet<string>(StringComparer.CurrentCultureIgnoreCase);
                foreach (var process in Process.GetProcesses())
                {
                    using (process)
                    {
                        try
                        {
                            if (process.MainWindowHandle != IntPtr.Zero && process.Id != Environment.ProcessId)
                                found.Add(process.ProcessName);
                        }
                        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                        {
                            // Proceso terminado mientras se leía.
                        }
                    }
                }

                return found.ToList();
            });

            Running.Clear();
            foreach (var name in names)
                Running.Add(name);
        }
        finally
        {
            _loadingRunning = false;
        }
    }

    // ------------------------------------------------------------- estado real

    private VibranceSnapshot Snapshot => _service.Snapshot;

    public string ProviderText => Snapshot.Unsupported
        ? T("Vibrance.NoGpu")
        : Snapshot.Provider is { } provider ? T("Vibrance.Provider", provider) : T("Vibrance.Detecting");

    public bool IsSupported => !Snapshot.Unsupported;

    /// <summary>Cada pantalla con el valor que el controlador informa AHORA.</summary>
    public string DisplaysText => string.Join(Environment.NewLine, Snapshot.Displays.Select(d =>
        T("Vibrance.Display", d.Name, d.Native, d.Min, d.Max, d.Original)));

    public bool HasDisplays => Snapshot.Displays.Count > 0;

    public string SourceText
    {
        get
        {
            var snapshot = Snapshot;
            if (snapshot.Unsupported || snapshot.Source is null || snapshot.TargetPercent is null)
                return T("Vibrance.Source.None");

            return snapshot.Source == "global"
                ? T("Vibrance.Source.Global", snapshot.TargetPercent)
                : T("Vibrance.Source.App", snapshot.Source["app:".Length..], snapshot.TargetPercent);
        }
    }

    public string VerdictText
    {
        get
        {
            var snapshot = Snapshot;
            if (snapshot.Unsupported)
                return T("Vibrance.Verdict.Unsupported");

            if (snapshot.Displays.Count == 0)
                return T("Vibrance.Detecting");

            if (snapshot.Source is null)
                return T("Vibrance.Verdict.Idle");

            var text = snapshot.InEffect ? T("Vibrance.Verdict.Ok") : T("Vibrance.Verdict.Bad");
            return snapshot.Reapplied > 0 ? $"{text} {T("Vibrance.Reapplied", snapshot.Reapplied)}" : text;
        }
    }

    public Brush VerdictBrush
    {
        get
        {
            var snapshot = Snapshot;
            if (snapshot.Unsupported || snapshot.Displays.Count == 0 || snapshot.Source is null)
                return NeutralBrush;

            return snapshot.InEffect ? OkBrush : WarnBrush;
        }
    }

    // ------------------------------------------------------------- activación

    /// <summary>Con la pestaña a la vista se lee el controlador cada 2 s para mostrar el valor real.</summary>
    public void SetActive(bool active)
    {
        _active = active;
        if (active)
        {
            _service.Refresh();
            _poll.Start();
            OnPropertyChanged(string.Empty);
        }
        else
        {
            _poll.Stop();
        }
    }
}
