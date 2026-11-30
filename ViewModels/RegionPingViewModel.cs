using System.Collections.ObjectModel;
using System.Windows.Media;
using CommunityToolkit.Mvvm.Input;
using WinForge.Core.Network;

namespace WinForge.ViewModels;

/// <summary>Una región con su latencia medida.</summary>
public sealed class RegionRow : LocalizedObject
{
    private static readonly Brush GoodBrush = Frozen(0x34, 0xD3, 0x99);
    private static readonly Brush WarnBrush = Frozen(0xF5, 0xA5, 0x24);
    private static readonly Brush BadBrush = Frozen(0xF8, 0x71, 0x71);
    private static readonly Brush MutedBrush = Frozen(0x9A, 0x9A, 0xA8);

    private static Brush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private double? _ms;
    private bool _measured;

    public RegionRow(RegionTarget target) => Target = target;

    public RegionTarget Target { get; }
    public string Name => Target.Name;
    public string Group => Target.Group;
    public double? Ms => _ms;

    public string MsText => !_measured ? "…" : _ms is { } ms ? $"{ms:0} ms" : T("Net.Regions.NoReply");

    public Brush Brush => _ms is not { } ms ? MutedBrush : ms < 60 ? GoodBrush : ms < 130 ? WarnBrush : BadBrush;

    /// <summary>Barra proporcional (0–1): 0 ms llena, 300 ms o más vacía.</summary>
    public double Bar => _ms is { } ms ? Math.Clamp(1 - ms / 300.0, 0.03, 1) : 0;

    public void Set(double? ms)
    {
        _ms = ms;
        _measured = true;
        OnPropertyChanged(string.Empty);
    }
}

/// <summary>Pestaña «Regiones» de Red: latencia a los servidores de Valve y de AWS en el mundo, ordenada de mejor a peor.</summary>
public sealed class RegionPingViewModel : LocalizedObject
{
    private bool _busy;
    private string _status = string.Empty;
    private string _best = string.Empty;
    private double _progress;

    public RegionPingViewModel()
    {
        MeasureCommand = new AsyncRelayCommand(MeasureAsync, () => !IsBusy);
    }

    public AsyncRelayCommand MeasureCommand { get; }
    public ObservableCollection<RegionRow> Rows { get; } = new();
    public bool IsBusy { get => _busy; private set { if (SetProperty(ref _busy, value)) MeasureCommand.NotifyCanExecuteChanged(); } }
    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    public string Best { get => _best; private set => SetProperty(ref _best, value); }
    public double Progress { get => _progress; private set => SetProperty(ref _progress, value); }

    private async Task MeasureAsync()
    {
        IsBusy = true;
        Progress = 0;
        Best = string.Empty;
        Status = T("Net.Regions.Loading");
        Rows.Clear();
        try
        {
            var targets = await RegionPing.LoadTargetsAsync(CancellationToken.None);
            foreach (var target in targets)
                Rows.Add(new RegionRow(target));

            Status = T("Net.Regions.Measuring", targets.Count);

            var done = 0;
            using var gate = new SemaphoreSlim(8);
            await Task.WhenAll(Rows.ToList().Select(async row =>
            {
                await gate.WaitAsync();
                try
                {
                    row.Set(await RegionPing.MeasureAsync(row.Target, CancellationToken.None));
                }
                finally
                {
                    gate.Release();
                    Progress = Interlocked.Increment(ref done) / (double)targets.Count;
                }
            }));

            // Ordenado de mejor a peor (las que no responden, al final).
            var sorted = Rows.OrderBy(r => r.Ms ?? double.MaxValue).ToList();
            Rows.Clear();
            foreach (var row in sorted)
                Rows.Add(row);

            var best = sorted.FirstOrDefault(r => r.Ms is not null);
            Best = best is null ? string.Empty : T("Net.Regions.Best", best.Name, best.MsText);
            Status = T("Net.Regions.Done", sorted.Count(r => r.Ms is not null), sorted.Count);
        }
        catch (Exception ex)
        {
            Status = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }
}
