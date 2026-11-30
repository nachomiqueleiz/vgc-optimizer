using System.Collections.ObjectModel;
using System.Net;
using System.Net.NetworkInformation;
using System.Windows;
using CommunityToolkit.Mvvm.Input;
using WinForge.Core.Common;
using WinForge.Core.Network;
using WinForge.Services;

namespace WinForge.ViewModels;

public sealed class DnsRow : LocalizedObject
{
    private readonly DnsResult _result;

    public DnsRow(DnsResult result, bool isBest, bool isCurrent, Func<DnsRow, Task> apply)
    {
        _result = result;
        IsBest = isBest;
        IsCurrent = isCurrent;
        ApplyCommand = new AsyncRelayCommand(() => apply(this), () => result.Reachable && !isCurrent);
    }

    public DnsServer Server => _result.Server;
    public string Name => IsCurrent ? $"{_result.Server.Name} ({T("Net.Dns.CurrentTag")})" : _result.Server.Name;
    public string Addresses => string.Join(", ", _result.Server.Addresses);
    public bool IsBest { get; }
    public bool IsCurrent { get; }
    public AsyncRelayCommand ApplyCommand { get; }

    public string CachedText => Format(_result.CachedMs);
    public string UncachedText => Format(_result.UncachedMs);
    public string ScoreText => Format(_result.ScoreMs);

    private static string Format(double ms) => double.IsInfinity(ms) ? "—" : $"{ms:0.0} ms";
}

/// <summary>Pestaña de la vista Red (Ping / Anuncios / Adaptador / DNS).</summary>
public sealed class NetworkTab : LocalizedObject
{
    public NetworkTab(string key, string glyph)
    {
        Key = key;
        Glyph = glyph;
    }

    public string Key { get; }
    public string Glyph { get; }
    public string Title => T($"Net.Tab.{Key}");
}

/// <summary>Una línea del resultado de la comprobación del bloqueo de anuncios (con su estado: bien, aviso o mal).</summary>
public sealed class AdBlockLine
{
    public AdBlockLine(string glyph, string text, System.Windows.Media.Brush brush)
    {
        Glyph = glyph;
        Text = text;
        Brush = brush;
    }

    public string Glyph { get; }
    public string Text { get; }
    public System.Windows.Media.Brush Brush { get; }
}

/// <summary>Un servidor al que se hace ping continuo, con su gráfica y estadísticas.</summary>
public sealed class PingTarget : LocalizedObject
{
    private const int History = 60;
    private readonly Queue<double> _samples = new();
    private int _sent;
    private int _lost;
    private double _last;
    private IReadOnlyList<double> _series = Array.Empty<double>();

    public PingTarget(string host) => Host = host;

    public string Host { get; }
    public IReadOnlyList<double> Series { get => _series; private set => SetProperty(ref _series, value); }

    public string LastText => _sent == 0 ? "—" : _last < 0 ? T("Net.Ping.Timeout") : $"{_last:0} ms";
    public string AverageText => _samples.Count == 0 ? "—" : $"{_samples.Average():0.0} ms";
    public string MinMaxText => _samples.Count == 0 ? "—" : $"{_samples.Min():0} / {_samples.Max():0} ms";

    /// <summary>Jitter = variación media entre pings consecutivos (lo que hace que un juego "tiemble").</summary>
    public string JitterText
    {
        get
        {
            if (_samples.Count < 2)
                return "—";

            var list = _samples.ToList();
            var diffs = list.Zip(list.Skip(1), (a, b) => Math.Abs(b - a));
            return $"{diffs.Average():0.0} ms";
        }
    }

    public string LossText => _sent == 0 ? "—" : $"{_lost * 100.0 / _sent:0.0}%";

    public void Add(double? roundTripMs)
    {
        _sent++;
        if (roundTripMs is null)
        {
            _lost++;
            _last = -1;
        }
        else
        {
            _last = roundTripMs.Value;
            _samples.Enqueue(_last);
            while (_samples.Count > History)
                _samples.Dequeue();
        }

        Series = _samples.ToArray();
        OnPropertyChanged(nameof(LastText));
        OnPropertyChanged(nameof(AverageText));
        OnPropertyChanged(nameof(MinMaxText));
        OnPropertyChanged(nameof(JitterText));
        OnPropertyChanged(nameof(LossText));
    }
}

/// <summary>Vista "Red": test de DNS con cambio de un clic, y monitor de ping/jitter en vivo.</summary>
public sealed class NetworkViewModel : LocalizedObject, IActivatable
{
    private CancellationTokenSource? _dnsCts;
    private CancellationTokenSource? _pingCts;
    private string _dnsStatus = string.Empty;
    private string _currentDnsText = string.Empty;
    private bool _isTesting;
    private double _progress;
    private string _pingTargetsText;
    private string _pingStatus = string.Empty;

    public NetworkViewModel()
    {
        _pingTargetsText = SettingsService.Current.Network.PingTargets;

        RunBenchmarkCommand = new AsyncRelayCommand(RunBenchmarkAsync, () => !IsTesting);
        CancelCommand = new RelayCommand(() => _dnsCts?.Cancel(), () => IsTesting);
        RestoreCommand = new AsyncRelayCommand(RestoreAsync, () => !IsTesting && DnsBenchmark.HasOriginal);
        ApplyPingTargetsCommand = new RelayCommand(ApplyPingTargets);
        EnableAdBlockCommand = new AsyncRelayCommand(EnableAdBlockAsync, () => !IsAdBusy && !IsTesting);
        CheckAdBlockCommand = new AsyncRelayCommand(() => CheckAdBlockAsync(), () => !IsAdBusy && !IsTesting);
        DisableAdBlockCommand = new AsyncRelayCommand(DisableAdBlockAsync, () => !IsAdBusy && !IsTesting && DnsBenchmark.HasOriginal);
        RebuildTargets();
    }

    // ---------------------------------------------------------------- bloqueo de anuncios (AdGuard)

    private static readonly System.Windows.Media.Brush Good = Frozen(0x34, 0xD3, 0x99);
    private static readonly System.Windows.Media.Brush Warn = Frozen(0xF5, 0xA5, 0x24);
    private static readonly System.Windows.Media.Brush Bad = Frozen(0xF8, 0x71, 0x71);

    private static System.Windows.Media.Brush Frozen(byte r, byte g, byte b)
    {
        var brush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private bool _isAdBusy;
    private string _adStatus = string.Empty;
    private bool _adWorking;
    private bool _adChecked;

    public ObservableCollection<AdBlockLine> AdLines { get; } = new();
    public AsyncRelayCommand EnableAdBlockCommand { get; }
    public AsyncRelayCommand CheckAdBlockCommand { get; }
    public AsyncRelayCommand DisableAdBlockCommand { get; }

    public bool IsAdBusy
    {
        get => _isAdBusy;
        private set
        {
            if (SetProperty(ref _isAdBusy, value))
                NotifyAdCommands();
        }
    }

    public string AdStatus { get => _adStatus; private set => SetProperty(ref _adStatus, value); }

    /// <summary>true cuando la comprobación real confirmó que Windows recibe el bloqueo.</summary>
    public bool AdWorking { get => _adWorking; private set => SetProperty(ref _adWorking, value); }

    public bool AdChecked { get => _adChecked; private set => SetProperty(ref _adChecked, value); }

    private void NotifyAdCommands()
    {
        EnableAdBlockCommand.NotifyCanExecuteChanged();
        CheckAdBlockCommand.NotifyCanExecuteChanged();
        DisableAdBlockCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Pone AdGuard como DNS (IPv4 e IPv6) en todos los adaptadores y comprueba de verdad que el bloqueo llega a Windows.</summary>
    private async Task EnableAdBlockAsync()
    {
        IsAdBusy = true;
        AdStatus = T("Net.Ad.Applying");
        try
        {
            await Task.Run(() => DnsBenchmark.Apply(DnsBenchmark.AdGuard));
            ChangeLog.Info(T("Log.DnsApplied", DnsBenchmark.AdGuard.Name, string.Join(", ", DnsBenchmark.AdGuard.AllAddresses)));
            OnPropertyChanged(nameof(CanRestore));
            NotifyAdCommands();
            await CheckAdBlockAsync(afterApply: true);
        }
        catch (Exception ex)
        {
            AdStatus = ex.Message;
            ChangeLog.Error(ex.Message);
        }
        finally
        {
            IsAdBusy = false;
        }
    }

    private async Task DisableAdBlockAsync()
    {
        IsAdBusy = true;
        try
        {
            await Task.Run(DnsBenchmark.Restore);
            ChangeLog.Info(T("Log.DnsRestored"));
            AdLines.Clear();
            AdChecked = false;
            AdWorking = false;
            AdStatus = T("Net.Ad.Disabled");
        }
        catch (Exception ex)
        {
            AdStatus = ex.Message;
            ChangeLog.Error(ex.Message);
        }
        finally
        {
            IsAdBusy = false;
            OnPropertyChanged(nameof(CanRestore));
            RestoreCommand.NotifyCanExecuteChanged();
        }
    }

    public Task CheckAdBlockAsync(bool afterApply = false) => CheckAdBlockCoreAsync(afterApply);

    private async Task CheckAdBlockCoreAsync(bool afterApply)
    {
        var wasBusy = IsAdBusy;
        IsAdBusy = true;
        AdStatus = T("Net.Ad.Checking");
        try
        {
            var report = await AdBlockCheck.CheckAsync(CancellationToken.None);
            BuildAdLines(report);
            AdChecked = true;
            AdWorking = report.Working && report.AdGuardIsDns;
            AdStatus = report.Working && report.AdGuardIsDns
                ? (report.BypassingBrowsers.Any() ? T("Net.Ad.WorkingBrowserWarn") : T("Net.Ad.Working"))
                : T(afterApply ? "Net.Ad.AppliedButNot" : "Net.Ad.NotWorking");
        }
        catch (Exception ex)
        {
            AdStatus = ex.Message;
            ChangeLog.Error(ex.Message);
        }
        finally
        {
            IsAdBusy = wasBusy;
        }
    }

    private void BuildAdLines(AdBlockReport report)
    {
        const string ok = "";
        const string warn = "";
        const string bad = "";

        AdLines.Clear();
        AdLines.Add(report.AdGuardIsDns
            ? new AdBlockLine(ok, T("Net.Ad.Chk.DnsOk"), Good)
            : new AdBlockLine(bad, T("Net.Ad.Chk.DnsBad", string.Join(" · ", report.ResolvedBy)), Bad));

        AdLines.Add(report.Ipv6Leak
            ? new AdBlockLine(bad, T("Net.Ad.Chk.Ipv6Bad"), Bad)
            : new AdBlockLine(ok, T("Net.Ad.Chk.Ipv6Ok"), Good));

        AdLines.Add(!report.ServerReachable
            ? new AdBlockLine(warn, T("Net.Ad.Chk.ServerUnreachable"), Warn)
            : report.AdGuardServerBlocks
                ? new AdBlockLine(ok, T("Net.Ad.Chk.ServerOk", report.TestDomain), Good)
                : new AdBlockLine(warn, T("Net.Ad.Chk.ServerNoBlock"), Warn));

        AdLines.Add(report.SystemBlocks
            ? new AdBlockLine(ok, T("Net.Ad.Chk.SystemOk", report.TestDomain, report.SystemAnswer), Good)
            : new AdBlockLine(bad, T("Net.Ad.Chk.SystemBad", report.TestDomain, report.SystemAnswer), Bad));

        foreach (var browser in report.Browsers)
        {
            AdLines.Add(browser.BypassesSystemDns
                ? new AdBlockLine(warn, T("Net.Ad.Chk.BrowserBypass", browser.Name, string.IsNullOrEmpty(browser.Provider) ? browser.Mode : browser.Provider), Warn)
                : new AdBlockLine(ok, T("Net.Ad.Chk.BrowserOk", browser.Name), Good));
        }
    }

    /// <summary>Optimizar un adaptador de red (parámetros de su controlador).</summary>
    public AdapterTunerViewModel Adapter { get; } = new();

    public ObservableCollection<DnsRow> Results { get; } = new();
    public ObservableCollection<PingTarget> PingTargets { get; } = new();

    public AsyncRelayCommand RunBenchmarkCommand { get; }
    public RelayCommand CancelCommand { get; }
    public AsyncRelayCommand RestoreCommand { get; }
    public RelayCommand ApplyPingTargetsCommand { get; }

    public bool HasResults => Results.Count > 0;
    public bool CanRestore => DnsBenchmark.HasOriginal;

    public string CurrentDnsText { get => _currentDnsText; private set => SetProperty(ref _currentDnsText, value); }
    public string DnsStatus { get => _dnsStatus; private set => SetProperty(ref _dnsStatus, value); }
    public double Progress { get => _progress; private set => SetProperty(ref _progress, value); }
    public string PingStatus { get => _pingStatus; private set => SetProperty(ref _pingStatus, value); }

    public bool IsTesting
    {
        get => _isTesting;
        private set
        {
            if (SetProperty(ref _isTesting, value))
            {
                RunBenchmarkCommand.NotifyCanExecuteChanged();
                CancelCommand.NotifyCanExecuteChanged();
                RestoreCommand.NotifyCanExecuteChanged();
                NotifyAdCommands();
            }
        }
    }

    public string PingTargetsText
    {
        get => _pingTargetsText;
        set => SetProperty(ref _pingTargetsText, value);
    }

    // ------------------------------------------------------------------- DNS

    private async Task RunBenchmarkAsync()
    {
        IsTesting = true;
        Progress = 0;
        DnsStatus = T("Net.Dns.Testing");
        _dnsCts = new CancellationTokenSource();
        var ct = _dnsCts.Token;

        try
        {
            var adapters = await Task.Run(DnsBenchmark.ReadAdapters, ct);
            var current = adapters.FirstOrDefault(a => a.Addresses.Length > 0);
            CurrentDnsText = current is null
                ? T("Net.Dns.NoAdapter")
                : $"{current.Alias}: {string.Join(", ", current.Addresses)}{(current.IsStatic ? string.Empty : "  (" + T("Net.Dns.Automatic") + ")")}";

            // Primero el DNS actual (para comparar) y después los conocidos.
            var servers = new List<DnsServer>();
            if (current is not null && !DnsBenchmark.Known.Any(k => k.Addresses.Contains(current.Addresses[0])))
                servers.Add(new DnsServer(T("Net.Dns.YourCurrent"), current.Addresses));

            servers.AddRange(DnsBenchmark.Known);

            var results = new List<DnsResult>();
            for (var i = 0; i < servers.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                DnsStatus = $"{T("Net.Dns.Testing")} {servers[i].Name} ({i + 1}/{servers.Count})";
                results.Add(await DnsBenchmark.TestAsync(servers[i], ct));
                Progress = (i + 1) * 100.0 / servers.Count;
            }

            var best = results.Where(r => r.Reachable).OrderBy(r => r.ScoreMs).FirstOrDefault();
            Results.Clear();
            foreach (var result in results.OrderBy(r => r.Reachable ? r.ScoreMs : double.MaxValue))
            {
                var isCurrent = current is not null && result.Server.Addresses[0] == current.Addresses[0];
                Results.Add(new DnsRow(result, ReferenceEquals(result, best), isCurrent, ApplyAsync));
            }

            DnsStatus = best is null ? T("Net.Dns.NoneReachable") : T("Net.Dns.Best", best.Server.Name, $"{best.ScoreMs:0.0}");
        }
        catch (OperationCanceledException)
        {
            DnsStatus = T("Net.Dns.Cancelled");
        }
        catch (Exception ex)
        {
            DnsStatus = ex.Message;
            ChangeLog.Error(ex.Message);
        }
        finally
        {
            _dnsCts?.Dispose();
            _dnsCts = null;
            IsTesting = false;
            OnPropertyChanged(nameof(HasResults));
        }
    }

    private async Task ApplyAsync(DnsRow row)
    {
        IsTesting = true;
        DnsStatus = T("Net.Dns.Applying", row.Server.Name);
        try
        {
            await Task.Run(() => DnsBenchmark.Apply(row.Server));
            ChangeLog.Info(T("Log.DnsApplied", row.Server.Name, row.Addresses));
            DnsStatus = T("Net.Dns.Applied", row.Server.Name);
            CurrentDnsText = row.Addresses;
        }
        catch (Exception ex)
        {
            DnsStatus = ex.Message;
            ChangeLog.Error(ex.Message);
        }
        finally
        {
            IsTesting = false;
            OnPropertyChanged(nameof(CanRestore));
        }
    }

    private async Task RestoreAsync()
    {
        IsTesting = true;
        try
        {
            await Task.Run(DnsBenchmark.Restore);
            ChangeLog.Info(T("Log.DnsRestored"));
            DnsStatus = T("Net.Dns.Restored");
        }
        catch (Exception ex)
        {
            DnsStatus = ex.Message;
            ChangeLog.Error(ex.Message);
        }
        finally
        {
            IsTesting = false;
            OnPropertyChanged(nameof(CanRestore));
            RestoreCommand.NotifyCanExecuteChanged();
        }
    }

    // ------------------------------------------------------------------ ping

    private void ApplyPingTargets()
    {
        SettingsService.Current.Network.PingTargets = PingTargetsText;
        SettingsService.Save();
        RebuildTargets();
        if (_pingCts is not null)
        {
            // Se reinicia el sondeo con los servidores nuevos.
            _pingCts.Cancel();
            _pingCts = null;
            ApplyTabState();
        }
    }

    private void RebuildTargets()
    {
        PingTargets.Clear();
        foreach (var host in PingTargetsText.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                     .Distinct(StringComparer.OrdinalIgnoreCase).Take(6))
        {
            PingTargets.Add(new PingTarget(host));
        }
    }

    // ------------------------------------------------------------------ pestañas

    private NetworkTab _selectedTab = null!;
    private bool _active;

    public ObservableCollection<NetworkTab> Tabs { get; } = new()
    {
        new("Ping", ""),
        new("Regions", ""),
        new("Ads", ""),
        new("Adapter", ""),
        new("Dns", ""),
    };

    public NetworkTab SelectedTab
    {
        get => _selectedTab ??= Tabs[0];
        set
        {
            if (value is null || !SetProperty(ref _selectedTab, value))
                return;

            OnPropertyChanged(nameof(ShowPing));
            OnPropertyChanged(nameof(ShowRegions));
            OnPropertyChanged(nameof(ShowAds));
            OnPropertyChanged(nameof(ShowAdapter));
            OnPropertyChanged(nameof(ShowDns));
            ApplyTabState();
        }
    }

    public bool ShowPing => SelectedTab.Key == "Ping";
    public bool ShowRegions => SelectedTab.Key == "Regions";
    public bool ShowAds => SelectedTab.Key == "Ads";

    /// <summary>Latencia a los servidores de Valve y de AWS por región del mundo.</summary>
    public RegionPingViewModel Regions { get; } = new();
    public bool ShowAdapter => SelectedTab.Key == "Adapter";
    public bool ShowDns => SelectedTab.Key == "Dns";

    /// <summary>El ping solo corre mientras se ve la pestaña «Ping»; en segundo plano o en otra pestaña no se envía ningún paquete.</summary>
    public void SetActive(bool active)
    {
        _active = active;
        ApplyTabState();
    }

    private void ApplyTabState()
    {
        if (_active && ShowPing)
        {
            if (_pingCts is null)
            {
                _pingCts = new CancellationTokenSource();
                _ = PingLoopAsync(_pingCts.Token);
            }
        }
        else
        {
            _pingCts?.Cancel();
            _pingCts = null;
        }

        // Los parámetros del adaptador se leen la primera vez que se abre su pestaña (tarda un par de segundos, en segundo plano).
        if (_active && ShowAdapter)
            _ = Adapter.EnsureLoadedAsync();
    }

    private async Task PingLoopAsync(CancellationToken ct)
    {
        using var ping = new Ping();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var targets = PingTargets.ToList();
                var results = await Task.WhenAll(targets.Select(t => PingOnceAsync(t.Host, ct)));

                for (var i = 0; i < targets.Count; i++)
                    targets[i].Add(results[i]);

                PingStatus = string.Empty;
                await Task.Delay(1000, ct);
            }
        }
        catch (OperationCanceledException)
        {
            // Salir de la pestaña.
        }
    }

    private static async Task<double?> PingOnceAsync(string host, CancellationToken ct)
    {
        try
        {
            using var ping = new Ping();
            var reply = await ping.SendPingAsync(host, 1500).WaitAsync(ct);
            return reply.Status == IPStatus.Success ? reply.RoundtripTime : null;
        }
        catch (PingException)
        {
            return null; // nombre no resuelto o red caída: cuenta como pérdida
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }
}
