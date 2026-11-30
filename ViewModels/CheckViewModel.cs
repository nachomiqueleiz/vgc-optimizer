using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.Input;
using WinForge.Core.Check;
using WinForge.Core.Common;
using WinForge.Views;

namespace WinForge.ViewModels;

/// <summary>Una fila del chequeo: qué se comprobó, cómo está y, si se puede, el botón para arreglarlo.</summary>
public sealed class CheckRow : LocalizedObject
{
    private static readonly Brush GoodBrush = Frozen(0x34, 0xD3, 0x99);
    private static readonly Brush WarnBrush = Frozen(0xF5, 0xA5, 0x24);
    private static readonly Brush InfoBrush = Frozen(0xA7, 0x8B, 0xFA);
    private static readonly Brush MutedBrush = Frozen(0x9A, 0x9A, 0xA8);

    private static Brush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private readonly CheckViewModel _owner;
    private CheckResult? _result;
    private bool _isRunning;
    private bool _canUndo;
    private string _note = string.Empty;

    public CheckRow(CheckSpec spec, CheckViewModel owner)
    {
        Spec = spec;
        _owner = owner;
        FixCommand = new AsyncRelayCommand(() => _owner.FixAsync(this), () => !_owner.IsBusy && CanFix);
        UndoCommand = new AsyncRelayCommand(() => _owner.UndoAsync(this), () => !_owner.IsBusy && _canUndo);
    }

    public CheckSpec Spec { get; }
    public AsyncRelayCommand FixCommand { get; }
    public AsyncRelayCommand UndoCommand { get; }

    public CheckResult? Result => _result;
    public string Glyph => Spec.Glyph;
    public string Name => T(Spec.NameKey);

    public string Message => _result is null
        ? T("Check.Checking")
        : _result.Suffix == "Unknown" ? T("Check.Unknown") : T($"Check.{Spec.Id}.{_result.Suffix}", _result.Args);

    public CheckState State => _result?.State ?? CheckState.Unknown;
    public bool HasResult => _result is not null;

    public string StateGlyph => State switch
    {
        CheckState.Good => "",
        CheckState.Warning => "",
        CheckState.Info => "",
        _ => "",
    };

    public Brush StateBrush => !HasResult ? MutedBrush : State switch
    {
        CheckState.Good => GoodBrush,
        CheckState.Warning => WarnBrush,
        CheckState.Info => InfoBrush,
        _ => MutedBrush,
    };

    public bool IsRunning { get => _isRunning; set => SetProperty(ref _isRunning, value); }

    /// <summary>Hay algo que hacer: arreglo automático o llevar a la sección que lo resuelve.</summary>
    public bool CanFix => _result is { State: CheckState.Warning or CheckState.Info } && Spec.Fix != FixKind.None
                          && !(Spec.Fix == FixKind.Tweak && _result.State == CheckState.Info);

    /// <summary>Se arregla solo desde aquí (sin salir a otra sección): entra en «Arreglar todo».</summary>
    public bool IsAutoFix => CanFix && Spec.Fix is FixKind.Tweak or FixKind.Action;

    public string FixText => Spec.Fix == FixKind.Navigate
        ? T("Check.Open", T($"Nav.{Spec.Target}"))
        : T(Spec.FixKey);

    public bool CanUndo => _canUndo;
    public string Note { get => _note; private set => SetProperty(ref _note, value); }
    public bool HasNote => _note.Length > 0;

    public void SetResult(CheckResult result)
    {
        _result = result;
        OnPropertyChanged(string.Empty);
        FixCommand.NotifyCanExecuteChanged();
    }

    public void SetUndo(bool canUndo, string note)
    {
        _canUndo = canUndo;
        Note = note;
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(HasNote));
        UndoCommand.NotifyCanExecuteChanged();
    }

    public void RefreshCommands()
    {
        FixCommand.NotifyCanExecuteChanged();
        UndoCommand.NotifyCanExecuteChanged();
    }
}

/// <summary>Vista «Chequeo»: revisa la configuración real del equipo y propone el arreglo de cada punto.</summary>
public sealed class CheckViewModel : LocalizedObject
{
    private readonly TweaksViewModel _tweaks;
    private bool _isBusy;
    private bool _hasRun;
    private int _done;
    private string _status = string.Empty;

    public CheckViewModel(TweaksViewModel tweaks)
    {
        _tweaks = tweaks;
        foreach (var spec in ConfigCheck.All)
            Rows.Add(new CheckRow(spec, this));

        RunCommand = new AsyncRelayCommand(RunAllAsync, () => !IsBusy);
        FixAllCommand = new AsyncRelayCommand(FixAllAsync, () => !IsBusy && Rows.Any(r => r.IsAutoFix));
    }

    public ObservableCollection<CheckRow> Rows { get; } = new();
    public AsyncRelayCommand RunCommand { get; }
    public AsyncRelayCommand FixAllCommand { get; }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                RunCommand.NotifyCanExecuteChanged();
                FixAllCommand.NotifyCanExecuteChanged();
                foreach (var row in Rows)
                    row.RefreshCommands();
            }
        }
    }

    public bool HasRun { get => _hasRun; private set => SetProperty(ref _hasRun, value); }
    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    public int Done { get => _done; private set => SetProperty(ref _done, value); }
    public int Total => Rows.Count;

    public int GoodCount => Rows.Count(r => r.State == CheckState.Good && r.HasResult);
    public int ReviewCount => Rows.Count(r => r.State is CheckState.Warning);
    public int FixableCount => Rows.Count(r => r.IsAutoFix);

    public string SummaryTitle => !HasRun
        ? T("Check.Summary.None")
        : ReviewCount == 0 ? T("Check.Summary.AllGood") : T("Check.Summary.Review", ReviewCount);

    public string SummaryDetail => HasRun ? T("Check.Summary.Detail", GoodCount, Total, FixableCount) : string.Empty;

    public Brush SummaryBrush => !HasRun || ReviewCount > 0
        ? (Brush)Application.Current.FindResource("Brush.Warn")
        : (Brush)Application.Current.FindResource("Brush.Good");

    private void RaiseSummary()
    {
        OnPropertyChanged(nameof(GoodCount));
        OnPropertyChanged(nameof(ReviewCount));
        OnPropertyChanged(nameof(FixableCount));
        OnPropertyChanged(nameof(SummaryTitle));
        OnPropertyChanged(nameof(SummaryDetail));
        OnPropertyChanged(nameof(SummaryBrush));
        FixAllCommand.NotifyCanExecuteChanged();
    }

    /// <summary>La primera vez que se abre la pantalla se hace el chequeo solo.</summary>
    public Task EnsureRunAsync() => HasRun || IsBusy ? Task.CompletedTask : RunAllAsync();

    private async Task RunAllAsync()
    {
        IsBusy = true;
        Done = 0;
        Status = T("Check.Running");
        try
        {
            // Cada comprobación va por su cuenta y en paralelo; una que falle o tarde no estropea las demás.
            await Task.WhenAll(Rows.Select(async row =>
            {
                row.IsRunning = true;
                row.SetResult(await RunOne(row.Spec));
                row.IsRunning = false;
                Done++;
                RaiseSummary();
            }));

            HasRun = true;
            Status = T("Check.Done", DateTime.Now);
            ChangeLog.Info(T("Log.CheckDone", GoodCount, Total));
        }
        finally
        {
            IsBusy = false;
            RaiseSummary();
        }
    }

    private static async Task<CheckResult> RunOne(CheckSpec spec)
    {
        try
        {
            return await Task.Run(spec.Run);
        }
        catch (Exception ex)
        {
            ChangeLog.Warning($"{spec.Id}: {ex.Message}");
            return new CheckResult(CheckState.Unknown, "Unknown");
        }
    }

    private async Task Recheck(CheckRow row)
    {
        row.IsRunning = true;
        row.SetResult(await RunOne(row.Spec));
        row.IsRunning = false;
        RaiseSummary();
    }

    public async Task FixAsync(CheckRow row)
    {
        if (row.Spec.Fix == FixKind.Navigate)
        {
            if (row.Spec.Target is { } target)
                Navigator.Go?.Invoke(target);
            return;
        }

        IsBusy = true;
        try
        {
            await ApplyFix(row);
            await Recheck(row);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task ApplyFix(CheckRow row)
    {
        var name = row.Name;
        switch (row.Spec.Fix)
        {
            case FixKind.Tweak:
            {
                var item = _tweaks.AllItems.FirstOrDefault(i => i.Id == row.Spec.Target);
                if (item is null)
                    return;

                await item.ApplyAsync();
                if (item.Error is { Length: > 0 } error)
                {
                    row.SetUndo(false, T("Check.FixFailed", error));
                    ChangeLog.Error(T("Log.CheckFixFailed", name, error));
                }
                else
                {
                    row.SetUndo(false, T("Check.FixedTweak"));
                    ChangeLog.Info(T("Log.CheckFixed", name));
                }

                break;
            }

            case FixKind.Action when row.Spec.FixAction is { } action:
            {
                var error = await Task.Run(action);
                if (error is null)
                {
                    row.SetUndo(row.Spec.UndoAction is not null, T("Check.Fixed"));
                    ChangeLog.Info(T("Log.CheckFixed", name));
                }
                else
                {
                    row.SetUndo(false, T("Check.FixFailed", error));
                    ChangeLog.Error(T("Log.CheckFixFailed", name, error));
                }

                break;
            }
        }
    }

    public async Task UndoAsync(CheckRow row)
    {
        if (row.Spec.UndoAction is not { } undo)
            return;

        IsBusy = true;
        try
        {
            var error = await Task.Run(undo);
            row.SetUndo(false, error is null ? T("Check.Undone") : T("Check.FixFailed", error));
            await Recheck(row);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task FixAllAsync()
    {
        var targets = Rows.Where(r => r.IsAutoFix).ToList();
        if (targets.Count == 0)
            return;

        var list = string.Join("\n", targets.Select(r => "• " + r.Name));
        if (Dialogs.Show(T("Check.FixAllConfirm", targets.Count, list), T("Common.ConfirmTitle"), MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        IsBusy = true;
        try
        {
            foreach (var row in targets)
            {
                await ApplyFix(row);
                await Recheck(row);
            }
        }
        finally
        {
            IsBusy = false;
        }
    }
}
