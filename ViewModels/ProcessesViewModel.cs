using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Input;
using WinForge.Core.Common;
using WinForge.Core.Platform;
using WinForge.Core.Rules;
using WinForge.Services;

namespace WinForge.ViewModels;

public sealed class PriorityOption : LocalizedObject
{
    public PriorityOption(ProcessPriorityClass value) => Value = value;

    public ProcessPriorityClass Value { get; }
    public string Label => T($"Proc.Priority.{Value}");
}

public sealed class AffinityOption : LocalizedObject
{
    public AffinityOption(string key, ulong mask)
    {
        Key = key;
        Mask = mask;
    }

    public string Key { get; }

    /// <summary>0 = no tocar; <see cref="ulong.MaxValue"/> = el usuario escribe los núcleos a mano.</summary>
    public ulong Mask { get; }

    public bool IsCustom => Mask == ulong.MaxValue;

    public string Label => Mask is 0 or ulong.MaxValue ? T(Key) : $"{T(Key)} ({CpuTopology.MaskToText(Mask)})";
}

/// <summary>Una fila de "Procesos ahora" (los que más CPU usan).</summary>
public sealed class ProcessRow : LocalizedObject
{
    public ProcessRow(ProcInfo info, Action<string> createRule)
    {
        Name = info.Name;
        Pid = info.Pid;
        CpuText = $"{info.CpuPercent:0.0}%";
        RamText = ByteFormatShort(info.WorkingSetBytes);
        PriorityText = info.Priority is { } p ? T($"Proc.Priority.{p}") : "—";
        CreateRuleCommand = new RelayCommand(() => createRule(info.Name));
    }

    public string Name { get; }
    public int Pid { get; }
    public string CpuText { get; }
    public string RamText { get; }
    public string PriorityText { get; }
    public RelayCommand CreateRuleCommand { get; }

    private static string ByteFormatShort(long bytes) =>
        bytes >= 1L << 30 ? $"{bytes / (double)(1L << 30):0.0} GB" : $"{bytes / (double)(1L << 20):0} MB";
}

/// <summary>Una regla permanente en la lista.</summary>
public sealed class RuleItem : LocalizedObject
{
    private readonly Action _persist;

    public RuleItem(ProcessRule rule, Action persist, Action<RuleItem> remove)
    {
        Rule = rule;
        _persist = persist;
        RemoveCommand = new RelayCommand(() => remove(this));
        ApplyNowCommand = new RelayCommand(ApplyNow);
    }

    public ProcessRule Rule { get; }
    public string Name => Rule.Name;
    public RelayCommand RemoveCommand { get; }
    public RelayCommand ApplyNowCommand { get; }

    public bool Enabled
    {
        get => Rule.Enabled;
        set
        {
            if (Rule.Enabled == value)
                return;

            Rule.Enabled = value;
            _persist();
            OnPropertyChanged(nameof(Enabled));
        }
    }

    public string Summary
    {
        get
        {
            var parts = new List<string>
            {
                $"{T("Proc.Rule.Priority")}: {(Enum.TryParse<ProcessPriorityClass>(Rule.Priority, out var p) ? T($"Proc.Priority.{p}") : Rule.Priority)}",
            };

            if (Rule.AffinityMask != 0)
                parts.Add($"{T("Proc.Rule.Cores")}: {CpuTopology.MaskToText(Rule.AffinityMask)}");

            if (Rule.EfficiencyMode)
                parts.Add(T("Proc.Rule.Efficiency"));

            return string.Join("  ·  ", parts);
        }
    }

    /// <summary>Aplica la regla ya a todas las instancias en ejecución, sin esperar al siguiente ciclo.</summary>
    private void ApplyNow()
    {
        foreach (var process in Process.GetProcessesByName(Rule.Name))
        {
            using (process)
                ProcessRulesService.ApplyRule(process.Id, Rule);
        }
    }
}

/// <summary>Vista "Procesos": reglas permanentes por programa y equilibrio automático de CPU.</summary>
public sealed class ProcessesViewModel : LocalizedObject, IActivatable
{
    private readonly ProcessRulesService _service;
    private readonly ProcessSampler _sampler = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };

    private string _newName = string.Empty;
    private PriorityOption _newPriority;
    private AffinityOption _newAffinity;
    private string _customCores = string.Empty;
    private bool _newEfficiency;
    private string _formError = string.Empty;
    private bool _sampling;

    public ProcessesViewModel(ProcessRulesService service)
    {
        _service = service;

        Priorities = new[]
        {
            new PriorityOption(ProcessPriorityClass.Idle), new PriorityOption(ProcessPriorityClass.BelowNormal),
            new PriorityOption(ProcessPriorityClass.Normal), new PriorityOption(ProcessPriorityClass.AboveNormal),
            new PriorityOption(ProcessPriorityClass.High),
        };
        _newPriority = Priorities[3];

        var affinities = new List<AffinityOption> { new("Proc.Aff.None", 0) };
        if (CpuTopology.IsHybrid)
        {
            affinities.Add(new AffinityOption("Proc.Aff.PCores", CpuTopology.PerformanceCoresMask));
            affinities.Add(new AffinityOption("Proc.Aff.ECores", CpuTopology.EfficiencyCoresMask));
        }

        if (CpuTopology.HasSmt)
            affinities.Add(new AffinityOption("Proc.Aff.NoSmt", CpuTopology.OneThreadPerCoreMask));

        affinities.Add(new AffinityOption("Proc.Aff.FirstHalf", CpuTopology.FirstHalfMask));
        affinities.Add(new AffinityOption("Proc.Aff.SecondHalf", CpuTopology.SecondHalfMask));
        affinities.Add(new AffinityOption("Proc.Aff.Custom", ulong.MaxValue));
        Affinities = affinities;
        _newAffinity = affinities[0];

        foreach (var rule in Settings.Rules)
            Rules.Add(new RuleItem(rule, Persist, RemoveRule));

        AddRuleCommand = new RelayCommand(AddRule);

        _service.Balanced += message => Application.Current.Dispatcher.InvokeAsync(() =>
        {
            BalanceLog.Insert(0, $"{DateTime.Now:HH:mm:ss}  {message}");
            while (BalanceLog.Count > 8)
                BalanceLog.RemoveAt(BalanceLog.Count - 1);
        });

        _timer.Tick += async (_, _) => await RefreshAsync();
    }

    private static ProcessSettings Settings => SettingsService.Current.Processes;

    public IReadOnlyList<PriorityOption> Priorities { get; }
    public IReadOnlyList<AffinityOption> Affinities { get; }
    public ObservableCollection<RuleItem> Rules { get; } = new();
    public ObservableCollection<ProcessRow> Top { get; } = new();
    public ObservableCollection<string> BalanceLog { get; } = new();
    public RelayCommand AddRuleCommand { get; }

    public bool HasRules => Rules.Count > 0;
    public int RuleCount => Rules.Count;

    /// <summary>true si alguna regla está activa. Al fijarlo se activan o desactivan todas (interruptor de Home).</summary>
    public bool RulesEnabled
    {
        get => Rules.Any(r => r.Enabled);
        set
        {
            foreach (var rule in Rules)
                rule.Enabled = value;

            OnPropertyChanged(nameof(RulesEnabled));
        }
    }
    public bool HasBalanceLog => BalanceLog.Count > 0;

    // -------------------------------------------------------------- formulario

    public string NewName { get => _newName; set => SetProperty(ref _newName, value); }

    public PriorityOption NewPriority { get => _newPriority; set { if (value is not null) SetProperty(ref _newPriority, value); } }

    public AffinityOption NewAffinity
    {
        get => _newAffinity;
        set
        {
            if (value is not null && SetProperty(ref _newAffinity, value))
                OnPropertyChanged(nameof(ShowCustomCores));
        }
    }

    public bool ShowCustomCores => _newAffinity.IsCustom;
    public string CustomCores { get => _customCores; set => SetProperty(ref _customCores, value); }
    public bool NewEfficiency { get => _newEfficiency; set => SetProperty(ref _newEfficiency, value); }
    public string FormError { get => _formError; private set => SetProperty(ref _formError, value); }
    public string CoresHint => $"{T("Proc.CoresHint")} 0-{CpuTopology.LogicalProcessors - 1}";

    private void AddRule()
    {
        FormError = string.Empty;
        var name = ProcessControl.NormalizeName(NewName);
        if (name.Length == 0)
        {
            FormError = T("Proc.Error.Name");
            return;
        }

        ulong mask = NewAffinity.IsCustom ? 0 : NewAffinity.Mask;
        if (NewAffinity.IsCustom)
        {
            var parsed = CpuTopology.TextToMask(CustomCores);
            if (parsed is null)
            {
                FormError = T("Proc.Error.Cores", CpuTopology.LogicalProcessors - 1);
                return;
            }

            mask = parsed.Value;
        }

        // Una regla por programa: si ya existía, se sustituye.
        var existing = Rules.FirstOrDefault(r => r.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
            RemoveRule(existing, persist: false);

        var rule = new ProcessRule
        {
            Name = name,
            Priority = NewPriority.Value.ToString(),
            AffinityMask = mask,
            EfficiencyMode = NewEfficiency,
        };

        Settings.Rules.Add(rule);
        Rules.Add(new RuleItem(rule, Persist, RemoveRule));
        NewName = string.Empty;
        Persist();
    }

    private void RemoveRule(RuleItem item) => RemoveRule(item, persist: true);

    private void RemoveRule(RuleItem item, bool persist)
    {
        Settings.Rules.Remove(item.Rule);
        Rules.Remove(item);
        if (persist)
            Persist();
    }

    private void Persist()
    {
        SettingsService.Save();
        _service.Apply(Settings);
        OnPropertyChanged(nameof(HasRules));
    }

    /// <summary>La vista se desplaza hasta el formulario de nueva regla y lo resalta (botón "Crear regla" de un proceso).</summary>
    public event Action? RuleFormRequested;

    private void FillFromProcess(string name)
    {
        NewName = name;
        FormError = string.Empty;
        RuleFormRequested?.Invoke();
    }

    // ---------------------------------------------------------- equilibrio automático

    public bool BalanceEnabled
    {
        get => Settings.BalanceEnabled;
        set
        {
            Settings.BalanceEnabled = value;
            Persist();
            OnPropertyChanged(nameof(BalanceEnabled));
        }
    }

    public double BalanceThreshold
    {
        get => Settings.BalanceThresholdPercent;
        set
        {
            Settings.BalanceThresholdPercent = (int)Math.Round(value);
            Persist();
            OnPropertyChanged(nameof(BalanceThreshold));
        }
    }

    public double BalanceSeconds
    {
        get => Settings.BalanceSeconds;
        set
        {
            Settings.BalanceSeconds = (int)Math.Round(value);
            Persist();
            OnPropertyChanged(nameof(BalanceSeconds));
        }
    }

    // ------------------------------------------------------------ procesos ahora

    /// <summary>Solo se muestrea mientras la vista está en pantalla.</summary>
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

    private async Task RefreshAsync()
    {
        if (_sampling)
            return;

        _sampling = true;
        try
        {
            var rows = await Task.Run(() => _sampler.Sample()
                .OrderByDescending(p => p.CpuPercent).ThenByDescending(p => p.WorkingSetBytes).Take(12).ToList());

            Top.Clear();
            foreach (var info in rows)
                Top.Add(new ProcessRow(info, FillFromProcess));
        }
        finally
        {
            _sampling = false;
        }
    }

}
