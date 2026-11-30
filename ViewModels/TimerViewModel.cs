using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Input;
using WinForge.Core.Common;
using WinForge.Core.Platform;
using WinForge.Services;

namespace WinForge.ViewModels;

/// <summary>
/// Vista "Timer": mantiene la resolución del temporizador de Windows en el valor más fino, mide el delta real de Sleep(1),
/// busca automáticamente el valor con el menor delta y gestiona el modo global, el inicio con Windows y el segundo plano.
/// </summary>
public sealed class TimerViewModel : LocalizedObject, IActivatable
{
    private readonly TweakItemViewModel? _globalTweak;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };

    private TimerInfo _info;
    private bool _isHolding;
    private double _targetMs;
    private bool _isTuning;
    private bool _isMeasuring;
    private double _tuneProgress;
    private string _statusText = string.Empty;
    private TuneResult? _tune;
    private SleepStats? _measure;
    private bool _measureWasHolding;
    private CancellationTokenSource? _tuneCts;

    public TimerViewModel(TweaksViewModel tweaks)
    {
        _globalTweak = tweaks.AllItems.FirstOrDefault(i => i.Id == "GlobalTimerResolution");
        if (_globalTweak is not null)
            _globalTweak.StateChanged += _ => NotifyGlobal();

        _info = TimerResolution.Query();
        _isHolding = SettingsService.Current.Timer.Enabled && TimerService.IsHolding;
        _targetMs = SettingsService.Current.Timer.TargetMs;

        AutoTuneCommand = new AsyncRelayCommand(AutoTuneAsync, () => !IsTuning && !IsMeasuring);
        CancelTuneCommand = new RelayCommand(() => _tuneCts?.Cancel(), () => IsTuning);
        MeasureCommand = new AsyncRelayCommand(MeasureAsync, () => !IsTuning && !IsMeasuring);
        GlobalCommand = new AsyncRelayCommand(ToggleGlobalAsync, () => _globalTweak is not null);

        GoSettingsCommand = new RelayCommand(() => Navigator.Go?.Invoke("Settings"));

        // El sondeo de 1 s lo arranca MainViewModel (IActivatable) solo cuando esta pestaña está en pantalla.
        _timer.Tick += (_, _) => Refresh();
    }

    public RelayCommand GoSettingsCommand { get; }

    public AsyncRelayCommand AutoTuneCommand { get; }
    public RelayCommand CancelTuneCommand { get; }
    public AsyncRelayCommand MeasureCommand { get; }
    public AsyncRelayCommand GlobalCommand { get; }

    // --------------------------------------------------------------- estado

    public string CoarsestText => FormatMs(_info.CoarsestMs);
    public string FinestText => FormatMs(_info.FinestMs);
    public string CurrentText => FormatMs(_info.CurrentMs);
    public string HeldText => _health.Holding ? FormatMs(_health.HeldMs) : _health.Rejected ? T("Timer.Rejected") : T("Timer.NotHolding");

    // ------------------------------------------------------- verificación real

    private static readonly Brush OkBrush = Frozen(Color.FromRgb(0x34, 0xD3, 0x99));
    private static readonly Brush BadBrush = Frozen(Color.FromRgb(0xF5, 0xA5, 0x24));
    private static readonly Brush NeutralBrush = Frozen(Color.FromRgb(0x9A, 0x9A, 0xA8));

    private static Brush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private TimerHealth _health = TimerService.GetHealth();
    private SleepStats? _live;
    private bool _liveRunning;
    private int _tick;

    /// <summary>Veredicto leído del sistema (no de lo que la app cree haber pedido): ¿lo pedido está en vigor ahora mismo?</summary>
    public string VerdictText
    {
        get
        {
            if (_health.Rejected)
                return T("Timer.Verdict.Rejected", $"0x{_health.Status:X}");

            if (!_health.Holding)
                return T("Timer.Verdict.NotHolding");

            return _health.InEffect
                ? T("Timer.Verdict.Ok", FormatMs(_health.SystemMs), FormatMs(_health.HeldMs))
                : T("Timer.Verdict.Bad", FormatMs(_health.HeldMs), FormatMs(_health.SystemMs));
        }
    }

    public Brush VerdictBrush => _health.Rejected || (_health.Holding && !_health.InEffect) ? BadBrush : _health.Holding ? OkBrush : NeutralBrush;

    /// <summary>Medición real de Sleep(1) hecha hace un instante: es el efecto que notan los programas, no un número pedido.</summary>
    public string LiveText => _live is { } s ? T("Timer.Live", 1 + s.TrimmedMeanMs, s.TrimmedMeanMs) : T("Timer.Live.Wait");

    public bool HasReasserts => _health.Reasserts > 0;

    public string ReassertText => _health.LastLostUtc is { } last
        ? T("Timer.Reasserts", _health.Reasserts, last.ToLocalTime().ToString("HH:mm:ss"))
        : string.Empty;

    public RelayCommand ReapplyCommand { get; } = new(() => TimerService.Reapply());

    public double SliderMin => _info.FinestMs;
    public double SliderMax => _info.FinestMs + 0.1;

    /// <summary>Resolución objetivo en el slider (si no hay ninguna elegida, la más fina disponible).</summary>
    public double TargetMs
    {
        get => _targetMs <= 0 ? _info.FinestMs : _targetMs;
        set
        {
            var clamped = Math.Clamp(Math.Round(value, 4), _info.FinestMs, SliderMax);
            if (Math.Abs(clamped - TargetMs) < 1e-9)
                return;

            _targetMs = clamped;
            SettingsService.Current.Timer.TargetMs = clamped;
            SettingsService.Save();
            OnPropertyChanged(nameof(TargetMs));
            OnPropertyChanged(nameof(TargetText));

            if (_isHolding)
                ApplyHold(true, clamped, delayMs: 350);

            Refresh();
        }
    }

    private int _applySerial;

    /// <summary>
    /// Pide o retira la resolución sin bloquear la interfaz (lanzar el proceso auxiliar tarda un instante). Con el slider se espera
    /// a que deje de moverse, y solo cuenta la última orden.
    /// </summary>
    private async void ApplyHold(bool hold, double milliseconds, int delayMs)
    {
        var serial = ++_applySerial;
        if (delayMs > 0)
            await Task.Delay(delayMs);

        if (serial != _applySerial)
            return;

        await Task.Run(() =>
        {
            if (hold)
                TimerService.Hold(milliseconds);
            else
                TimerService.Release();
        });

        Refresh();
    }

    public string TargetText => FormatMs(TargetMs);

    /// <summary>Interruptor principal: mantener la resolución. Se guarda y se reaplica en cada inicio de WinForge.</summary>
    public bool IsHolding
    {
        get => _isHolding;
        set
        {
            if (_isHolding == value)
                return;

            _isHolding = value;
            SettingsService.Current.Timer.Enabled = value;
            SettingsService.Save();

            ApplyHold(value, TargetMs, delayMs: 0);

            OnPropertyChanged(nameof(IsHolding));
            ChangeLog.Info(T(value ? "Log.TimerHeld" : "Log.TimerReleased", FormatMs(TargetMs)));
            Refresh();
        }
    }

    // -------------------------------------------------------------- auto-ajuste

    public bool IsTuning
    {
        get => _isTuning;
        private set
        {
            if (SetProperty(ref _isTuning, value))
            {
                OnPropertyChanged(nameof(IsIdle));
                AutoTuneCommand.NotifyCanExecuteChanged();
                MeasureCommand.NotifyCanExecuteChanged();
                CancelTuneCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public bool IsMeasuring
    {
        get => _isMeasuring;
        private set
        {
            if (SetProperty(ref _isMeasuring, value))
            {
                OnPropertyChanged(nameof(IsIdle));
                AutoTuneCommand.NotifyCanExecuteChanged();
                MeasureCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public bool IsIdle => !_isTuning && !_isMeasuring;

    public double TuneProgress
    {
        get => _tuneProgress;
        private set => SetProperty(ref _tuneProgress, value);
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    private async Task AutoTuneAsync()
    {
        IsTuning = true;
        TuneProgress = 0;
        StatusText = T("Timer.Tuning");
        _tuneCts = new CancellationTokenSource();

        try
        {
            var progress = new Progress<double>(value => TuneProgress = value * 100);
            var result = await TimerService.AutoTuneAsync(progress, _tuneCts.Token);

            _tune = result;
            _measure = null;
            _targetMs = result.BestMs;

            // Se queda activo: es el objetivo del auto-ajuste.
            SettingsService.Current.Timer.TargetMs = result.BestMs;
            SettingsService.Current.Timer.Enabled = true;
            SettingsService.Save();

            _isHolding = true;
            await Task.Run(() => TimerService.Hold(result.BestMs));

            ChangeLog.Info(T("Log.TimerTuned", FormatMs(result.BestMs), result.Baseline.AvgDeltaMs, result.Tuned.AvgDeltaMs));
            StatusText = T("Timer.TuneDone", FormatMs(result.BestMs));
        }
        catch (OperationCanceledException)
        {
            StatusText = T("Timer.TuneCancelled");
        }
        catch (Exception ex)
        {
            StatusText = ex.Message;
            ChangeLog.Error(ex.Message);
        }
        finally
        {
            _tuneCts?.Dispose();
            _tuneCts = null;
            IsTuning = false;
            OnPropertyChanged(string.Empty);
        }
    }

    private async Task MeasureAsync()
    {
        IsMeasuring = true;
        StatusText = T("Timer.Measuring");

        try
        {
            _measureWasHolding = TimerService.IsHolding;
            _measure = await TimerResolution.MeasureAsync(300);
            StatusText = string.Empty;
        }
        catch (Exception ex)
        {
            StatusText = ex.Message;
        }
        finally
        {
            IsMeasuring = false;
            OnPropertyChanged(nameof(ResultText));
            OnPropertyChanged(nameof(HasResult));
        }
    }

    public bool HasResult => _tune is not null || _measure is not null;

    /// <summary>Resultados de la última medición / auto-ajuste, en el idioma actual.</summary>
    public string ResultText
    {
        get
        {
            var lines = new List<string>();

            if (_tune is { } tune)
            {
                lines.Add($"{T("Timer.Result.Before")}: {Format(tune.Baseline)}");
                lines.Add($"{T("Timer.Result.After")} ({FormatMs(tune.BestMs)}): {Format(tune.Tuned)}");
                lines.Add(T("Timer.Result.Gain", tune.Baseline.AvgDeltaMs - tune.Tuned.AvgDeltaMs, tune.CandidatesTested));
            }

            if (_measure is { } measure)
            {
                lines.Add($"{T(_measureWasHolding ? "Timer.Result.Holding" : "Timer.Result.NotHolding")}: {Format(measure)}");
            }

            return string.Join(Environment.NewLine, lines);
        }
    }

    private static string Format(SleepStats s) =>
        T("Timer.StatsFmt", s.AvgDeltaMs, s.MaxDeltaMs, s.StdDevMs, s.P99DeltaMs, s.Samples);

    // ------------------------------------------------------------- modo global

    public bool GlobalAvailable => _globalTweak is not null;
    public bool GlobalActive => _globalTweak?.IsActive == true;
    public string GlobalButtonText => T(GlobalActive ? "Timer.GlobalDisable" : "Timer.GlobalEnable");
    public string GlobalStatusText => T(GlobalActive ? "Timer.GlobalOn" : "Timer.GlobalOff");

    private async Task ToggleGlobalAsync()
    {
        if (_globalTweak is null)
            return;

        if (GlobalActive)
            await _globalTweak.RevertAsync();
        else
            await _globalTweak.ApplyAsync();

        NotifyGlobal();
    }

    private void NotifyGlobal()
    {
        OnPropertyChanged(nameof(GlobalActive));
        OnPropertyChanged(nameof(GlobalButtonText));
        OnPropertyChanged(nameof(GlobalStatusText));
    }

    // ----------------------------------------------------------------- común

    /// <summary>Con la ventana oculta se detiene el sondeo de 1 s: en segundo plano esta vista no consume nada.</summary>
    public void SetActive(bool active)
    {
        if (active)
        {
            Refresh();
            _timer.Start();
        }
        else
        {
            _timer.Stop();
        }
    }

    private void Refresh()
    {
        _info = TimerResolution.Query();
        _health = TimerService.GetHealth();
        OnPropertyChanged(nameof(VerdictText));
        OnPropertyChanged(nameof(VerdictBrush));
        OnPropertyChanged(nameof(HasReasserts));
        OnPropertyChanged(nameof(ReassertText));

        // Cada 2 s (y solo con la vista a la vista y sin otra medición en curso) se mide el efecto real de Sleep(1).
        if (_tick++ % 2 == 0 && !_liveRunning && IsIdle)
            _ = MeasureLiveAsync();

        OnPropertyChanged(nameof(CoarsestText));
        OnPropertyChanged(nameof(FinestText));
        OnPropertyChanged(nameof(CurrentText));
        OnPropertyChanged(nameof(HeldText));
        OnPropertyChanged(nameof(SliderMin));
        OnPropertyChanged(nameof(SliderMax));
        OnPropertyChanged(nameof(TargetText));
    }

    private async Task MeasureLiveAsync()
    {
        _liveRunning = true;
        try
        {
            _live = await TimerResolution.MeasureAsync(20);
            OnPropertyChanged(nameof(LiveText));
        }
        catch (Exception)
        {
            // Una medición que falla se reintenta en la siguiente vuelta.
        }
        finally
        {
            _liveRunning = false;
        }
    }

    private static string FormatMs(double ms) => $"{ms:0.0000} ms";

    protected override void OnLanguageChanged()
    {
        base.OnLanguageChanged();
        NotifyGlobal();
    }
}
