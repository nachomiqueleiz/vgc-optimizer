using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.Input;
using WinForge.Core.Diagnostics;
using WinForge.Services;

namespace WinForge.ViewModels;

/// <summary>Una fila del historial: un tirón con su causa más probable y lo que hacía el PC en ese momento.</summary>
public sealed class StutterRow : LocalizedObject
{
    public StutterRow(StutterEvent item) => Item = item;

    public StutterEvent Item { get; }

    public string TimeText => Item.Time.ToString("g");
    public string DurationText => Item.DurationMs >= 1000 ? $"{Item.DurationMs / 1000:0.0} s" : $"{Item.DurationMs:0} ms";
    public string AppText => Item.App.Length == 0 ? "—" : Item.App;
    public string CauseText => T($"Stutter.Cause.{Item.Cause}", Item.Disk);

    public string Detail => T("Stutter.Detail", Item.DpcPercent.ToString("0.#"), Item.InterruptPercent.ToString("0.#"), Item.CpuPercent.ToString("0"),
        Item.DiskBusyPercent.ToString("0"), Item.DiskQueue.ToString("0.#"), Item.AvailableMb.ToString("0"));

    public string TopIoText => Item.TopIo.Count == 0 ? string.Empty : T("Stutter.TopIo", string.Join(", ", Item.TopIo));
    public string TopCpuText => Item.TopCpu.Count == 0 ? string.Empty : T("Stutter.TopCpu", string.Join(", ", Item.TopCpu));

    /// <summary>Rojo si fue largo (se nota claramente), ámbar si fue medio, gris si fue corto.</summary>
    public Brush Severity => (Brush)Application.Current.Resources[Item.DurationMs >= 1000 ? "Brush.Bad" : Item.DurationMs >= 300 ? "Brush.Warn" : "Brush.TextMuted"];

    public string FullText
    {
        get
        {
            var text = new StringBuilder($"{TimeText} · {DurationText} · {AppText} · {CauseText}\n    {Detail}");
            if (TopIoText.Length > 0)
                text.Append("\n    ").Append(TopIoText);
            if (TopCpuText.Length > 0)
                text.Append("\n    ").Append(TopCpuText);
            return text.ToString();
        }
    }
}

public sealed class SensitivityOption : LocalizedObject
{
    public SensitivityOption(int milliseconds) => Milliseconds = milliseconds;

    public int Milliseconds { get; }
    public string Title => T($"Stutter.Sens.{Milliseconds}");
}

/// <summary>Pestaña «Tirones»: enciende el grabador y enseña el historial con la causa más probable de cada pausa.</summary>
public sealed class StutterViewModel : LocalizedObject
{
    private readonly StutterRecorder _recorder;
    private SensitivityOption _sensitivity;

    public StutterViewModel(StutterRecorder recorder)
    {
        _recorder = recorder;
        Options = new ObservableCollection<SensitivityOption>(new[] { 50, 100, 250, 500 }.Select(v => new SensitivityOption(v)));
        _sensitivity = Options.FirstOrDefault(o => o.Milliseconds == SettingsService.Current.Stutter.ThresholdMs) ?? Options[1];

        foreach (var item in recorder.Events.Reverse())
            Rows.Add(new StutterRow(item));

        recorder.Recorded += item => Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            Rows.Insert(0, new StutterRow(item));
            RefreshSummary();
        });

        ClearCommand = new RelayCommand(() =>
        {
            _recorder.Clear();
            Rows.Clear();
            RefreshSummary();
        });

        CopyCommand = new RelayCommand(() =>
        {
            try
            {
                Clipboard.SetText(string.Join("\n", Rows.Select(r => r.FullText)));
            }
            catch (COMException)
            {
                // El portapapeles estaba ocupado por otro programa: se puede volver a pulsar.
            }
        });
    }

    public ObservableCollection<StutterRow> Rows { get; } = new();
    public ObservableCollection<SensitivityOption> Options { get; }
    public RelayCommand ClearCommand { get; }
    public RelayCommand CopyCommand { get; }

    public bool Enabled
    {
        get => SettingsService.Current.Stutter.Enabled;
        set
        {
            if (SettingsService.Current.Stutter.Enabled == value)
                return;

            SettingsService.Current.Stutter.Enabled = value;
            SettingsService.Save();
            if (value)
                _recorder.Start(SettingsService.Current.Stutter.ThresholdMs);
            else
                _recorder.Stop();

            OnPropertyChanged(nameof(Enabled));
            OnPropertyChanged(nameof(Status));
        }
    }

    public SensitivityOption Sensitivity
    {
        get => _sensitivity;
        set
        {
            // El ComboBox envía null al refrescar.
            if (value is null || !SetProperty(ref _sensitivity, value))
                return;

            SettingsService.Current.Stutter.ThresholdMs = value.Milliseconds;
            SettingsService.Save();
            if (Enabled)
            {
                _recorder.Stop();
                _recorder.Start(value.Milliseconds);
            }
        }
    }

    public bool HasRows => Rows.Count > 0;
    public bool IsEmpty => Rows.Count == 0;

    public string Status => Enabled ? T("Stutter.Status.On") : T("Stutter.Status.Off");

    public string Summary
    {
        get
        {
            if (Rows.Count == 0)
                return string.Empty;

            var longest = Rows.Max(r => r.Item.DurationMs);
            var top = Rows.GroupBy(r => r.Item.Cause).OrderByDescending(g => g.Count()).First();
            return T("Stutter.Summary", Rows.Count, longest >= 1000 ? $"{longest / 1000:0.0} s" : $"{longest:0} ms", T($"Stutter.Cause.{top.Key}", top.First().Item.Disk), top.Count());
        }
    }

    private void RefreshSummary()
    {
        OnPropertyChanged(nameof(HasRows));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(Summary));
    }
}