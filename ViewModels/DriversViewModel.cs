using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.Input;
using WinForge.Core.Common;
using WinForge.Core.Drivers;
using WinForge.Core.Platform;
using WinForge.Views;

namespace WinForge.ViewModels;

/// <summary>Pestaña de la vista Drivers (Actualizaciones / Instalados).</summary>
public sealed class DriverTab : LocalizedObject
{
    public DriverTab(string key, string glyph)
    {
        Key = key;
        Glyph = glyph;
    }

    public string Key { get; }
    public string Glyph { get; }
    public string Title => T($"Drv.Tab.{Key}");
}

/// <summary>Un grupo para filtrar los drivers instalados (Gráfica, Red, Audio…).</summary>
public sealed record DriverFilter(string Key)
{
    public string Title => WinForge.Localization.LocalizationManager.T($"Drv.Group.{Key}");
    public override string ToString() => Title;
}

/// <summary>Un driver instalado, con su antigüedad y la web oficial del fabricante.</summary>
public sealed class DriverRow : LocalizedObject
{
    public const double OldYears = 3;

    /// <summary>Orden de las secciones en pantalla.</summary>
    public static readonly string[] SectionOrder = { "Display", "Processor", "Net", "Audio", "Storage", "Bluetooth", "System", "Input", "Windows", "Other" };

    /// <summary>
    /// Sección de un driver: la de su tipo (Gráfica, Procesador, Red, Audio…). La gráfica y el procesador siempre tienen su sección,
    /// pero los genéricos que vienen con Windows (WAN Miniport, controladores estándar, ACPI…) van todos a «Windows».
    /// </summary>
    public static string SectionFor(InstalledDriver driver)
    {
        var group = DriverService.Group(driver.DeviceClass);
        return group is not ("Display" or "Processor") && driver.IsBuiltIn ? "Windows" : group;
    }

    public DriverRow(InstalledDriver driver, int count = 1)
    {
        Driver = driver;
        Count = count;
        Group = DriverService.Group(driver.DeviceClass);
        Section = SectionFor(driver);
        var page = DriverService.VendorPage(driver.Manufacturer, driver.DeviceName);
        HasWeb = page is not null;
        OpenWebCommand = new RelayCommand(() =>
        {
            if (page is not null)
                Process.Start(new ProcessStartInfo(page) { UseShellExecute = true });
        });
    }

    public InstalledDriver Driver { get; }
    public string Group { get; }
    public string Section { get; }

    /// <summary>Cuántos dispositivos idénticos comparten este driver (p. ej. cada núcleo del procesador): se muestran como una sola fila.</summary>
    public int Count { get; }

    public bool HasCount => Count > 1;
    public string CountText => $"×{Count}";
    public string Name => Driver.DeviceName;
    public string Manufacturer => Driver.Manufacturer.Length > 0 ? Driver.Manufacturer : "—";
    public string VersionText => Driver.Version.Length > 0 ? Driver.Version : "—";
    public string DateText => Driver.Date is { } date ? date.ToString("dd/MM/yyyy") : "—";

    public string AgeText => Driver.AgeYears is { } years
        ? years < 1 ? T("Drv.Age.Months", Math.Max(1, (int)Math.Round(years * 12))) : T("Drv.Age.Years", years.ToString("0.0"))
        : string.Empty;

    /// <summary>Más de 3 años y no es de Microsoft: conviene mirar si el fabricante tiene uno nuevo.</summary>
    public bool IsOld => !Driver.IsBuiltIn && Driver.AgeYears is > OldYears;

    public bool IsUnsigned => !Driver.IsSigned;
    public bool HasWeb { get; }
    public RelayCommand OpenWebCommand { get; }
    public string GroupLabel => T($"Drv.Group.{Group}");
}

/// <summary>Una sección de la lista de instalados (Gráfica, Procesador, Red, Windows…).</summary>
public sealed class DriverSection : LocalizedObject
{
    public DriverSection(string key, IEnumerable<DriverRow> rows)
    {
        Key = key;
        Rows = new ObservableCollection<DriverRow>(rows);
    }

    public string Key { get; }
    public ObservableCollection<DriverRow> Rows { get; }
    public string Title => $"{T($"Drv.Group.{Key}")}  ·  {Rows.Count}";
}

/// <summary>Una sección de la lista de drivers que ofrece Windows Update.</summary>
public sealed class UpdateSection : LocalizedObject
{
    public UpdateSection(string key, IEnumerable<UpdateRow> rows)
    {
        Key = key;
        Rows = new ObservableCollection<UpdateRow>(rows);
    }

    public string Key { get; }
    public ObservableCollection<UpdateRow> Rows { get; }
    public string Title => $"{T($"Drv.Group.{Key}")}  ·  {Rows.Count}";
}

/// <summary>Un driver que ofrece Windows Update, con una nota que lo compara con el que ya tienes instalado.</summary>
public sealed class UpdateRow : LocalizedObject
{
    private bool _isChecked;

    public UpdateRow(AvailableDriver driver, string noteKey, string? noteArg, bool preChecked)
    {
        Driver = driver;
        NoteKey = noteKey;
        NoteArg = noteArg;
        _isChecked = preChecked;
    }

    public AvailableDriver Driver { get; }
    public string NoteKey { get; }
    public string? NoteArg { get; }
    /// <summary>
    /// Windows Update titula los drivers «Fabricante - Clase - 6/3/2016 12:00:00 AM - 6.0.1.7841»: se muestra como «Fabricante · Clase · v6.0.1.7841»
    /// (la fecha ya sale en la línea de abajo, bien formateada).
    /// </summary>
    public string Title
    {
        get
        {
            var match = System.Text.RegularExpressions.Regex.Match(Driver.Title, @"^(?<maker>.+?) - (?<class>.+?) - \d{1,2}/\d{1,2}/\d{4}.*? - (?<version>[\d\.]+)$");
            return match.Success ? $"{match.Groups["maker"].Value}  ·  {match.Groups["class"].Value}  ·  v{match.Groups["version"].Value}" : Driver.Title;
        }
    }

    public string Details => $"{Driver.Manufacturer}  ·  {Driver.DeviceClass}  ·  {(Driver.Date is { } d ? d.ToString("dd/MM/yyyy") : "—")}  ·  {Driver.SizeMb:0.#} MB";
    public string Note => NoteArg is null ? T(NoteKey) : T(NoteKey, NoteArg);

    /// <summary>true si Windows Update ofrece algo más viejo que lo que ya tienes: no se marca solo.</summary>
    public bool IsOlder => NoteKey == "Drv.Note.Older";

    /// <summary>Sección donde se muestra (Gráfica, Procesador, Red…; «Windows» si lo hace Microsoft).</summary>
    public string Section => Driver.Manufacturer.Contains("Microsoft", StringComparison.OrdinalIgnoreCase)
        ? "Windows"
        : Driver.DeviceClass.ToUpperInvariant() switch
        {
            "SOUND" or "MEDIA" or "AUDIOENDPOINT" => "Audio",
            "NET" or "NETWORK" or "NETWORKADAPTER" => "Net",
            var other => DriverService.Group(other),
        };

    public bool IsChecked { get => _isChecked; set => SetProperty(ref _isChecked, value); }
}

/// <summary>La tarjeta gráfica: driver instalado, último del fabricante y botón para instalarlo desde su instalador oficial.</summary>
public sealed class GpuCard : LocalizedObject
{
    private readonly Action<string> _log;
    private VendorRelease? _latest;
    private VendorState _state = VendorState.Unknown;
    private bool _checked;
    private bool _isBusy;
    private double _progress;
    private string _status = string.Empty;

    public GpuCard(GpuInfo gpu, Action<string> log)
    {
        Gpu = gpu;
        _log = log;
        var page = VendorDrivers.GpuPage(gpu.Vendor);
        HasWeb = page is not null;
        CheckCommand = new AsyncRelayCommand(CheckAsync, () => !IsBusy);
        InstallCommand = new AsyncRelayCommand(InstallAsync, () => !IsBusy && _latest is not null);
        OpenWebCommand = new RelayCommand(() =>
        {
            if (page is not null)
                Process.Start(new ProcessStartInfo(page) { UseShellExecute = true });
        });
    }

    public GpuInfo Gpu { get; }
    public string Name => Gpu.Name;
    public string Vendor => Gpu.Vendor;
    public bool HasWeb { get; }
    public AsyncRelayCommand CheckCommand { get; }
    public AsyncRelayCommand InstallCommand { get; }
    public RelayCommand OpenWebCommand { get; }

    /// <summary>AMD y NVIDIA se comprueban y se instalan desde aquí; con otras marcas solo se abre su web.</summary>
    public bool CanAuto => Gpu.Vendor is "AMD" or "NVIDIA";

    public string InstalledText
    {
        get
        {
            var version = Gpu.Vendor == "NVIDIA" && VendorDrivers.NvidiaVersion(Gpu.DriverVersion) is { } nv
                ? $"{nv.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)}  (Windows {Gpu.DriverVersion})"
                : Gpu.DriverVersion;
            var date = Gpu.DriverDate is { } d ? d.ToString("dd/MM/yyyy") : "—";
            return T("Drv.Gpu.Installed", version, date);
        }
    }

    public string LatestText => !CanAuto
        ? T("Drv.Gpu.NoAuto")
        : !_checked
            ? T("Drv.Gpu.Checking")
            : _latest is null
                ? T("Drv.Gpu.Unreachable")
                : T("Drv.Gpu.Latest", _latest.Label, _latest.Date is { } d ? d.ToString("dd/MM/yyyy") : "—", _latest.SizeBytes is { } size ? $"{size / 1048576.0:0} MB" : "—");

    public string StateText => _state switch
    {
        VendorState.NewerAvailable => T("Drv.Gpu.Newer"),
        VendorState.UpToDate => T("Drv.Gpu.UpToDate"),
        _ => string.Empty,
    };

    public bool IsNewer => _state == VendorState.NewerAvailable;
    public bool HasState => _state != VendorState.Unknown;
    public bool CanInstall => _latest is not null;

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                CheckCommand.NotifyCanExecuteChanged();
                InstallCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public double Progress { get => _progress; private set => SetProperty(ref _progress, value); }
    public string Status { get => _status; private set => SetProperty(ref _status, value); }

    public async Task CheckAsync()
    {
        if (!CanAuto)
        {
            OnPropertyChanged(string.Empty);
            return;
        }

        IsBusy = true;
        Status = string.Empty;
        try
        {
            _latest = await VendorDrivers.LatestAsync(Gpu, CancellationToken.None);
            _state = _latest is null ? VendorState.Unknown : VendorDrivers.Compare(Gpu, _latest);
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or TaskCanceledException or System.Xml.XmlException or System.Text.Json.JsonException)
        {
            _latest = null;
            _state = VendorState.Unknown;
            _log(ex.Message);
        }
        finally
        {
            _checked = true;
            IsBusy = false;
            OnPropertyChanged(string.Empty);
            InstallCommand.NotifyCanExecuteChanged();
        }
    }

    /// <summary>Descarga el instalador oficial, comprueba su firma digital y lo abre. Antes crea un punto de restauración.</summary>
    private async Task InstallAsync()
    {
        if (_latest is null)
            return;

        var size = _latest.SizeBytes is { } bytes ? $"{bytes / 1048576.0:0} MB" : "?";
        if (Dialogs.Show(T("Drv.Gpu.Confirm", Gpu.Vendor, _latest.Label, size), T("Common.ConfirmTitle"), MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;

        IsBusy = true;
        Progress = 0;
        try
        {
            Status = T("Drv.RestorePoint");
            var restore = await RestorePointService.CreateAsync(T("Drv.RestorePointName"));
            if (!restore.Success)
            {
                _log(T("Drv.RestorePointFailed", restore.Message));
                if (Dialogs.Show(T("Drv.RestorePointFailedAsk", restore.Message), T("Common.ConfirmTitle"), MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                {
                    Status = T("Drv.Cancelled");
                    return;
                }
            }

            Status = T("Drv.Gpu.Downloading", _latest.Label);
            var progress = new Progress<double>(value => Progress = value);
            var path = await VendorDrivers.DownloadAsync(_latest, progress, CancellationToken.None);

            Status = T("Drv.Gpu.Verified", Gpu.Vendor);
            VendorDrivers.Launch(path);
            _log(T("Log.GpuInstallerLaunched", _latest.Label));
            Status = T("Drv.Gpu.Launched", _latest.Label);
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or InvalidOperationException or IOException or TaskCanceledException or System.ComponentModel.Win32Exception)
        {
            Status = ex is System.ComponentModel.Win32Exception { NativeErrorCode: 1223 } ? T("Drv.Gpu.Declined") : T("Drv.Gpu.Failed", ex.Message);
            _log(ex.Message);
        }
        finally
        {
            IsBusy = false;
            Progress = 0;
        }
    }
}

/// <summary>El procesador: no tiene un driver propio, se actualiza con el controlador de chipset (AMD o Intel).</summary>
public sealed class CpuCard : LocalizedObject
{
    public CpuCard(CpuInfo cpu)
    {
        Cpu = cpu;
        var page = VendorDrivers.CpuChipsetPage(cpu.Vendor);
        HasWeb = page is not null;
        OpenWebCommand = new RelayCommand(() =>
        {
            if (page is not null)
                Process.Start(new ProcessStartInfo(page) { UseShellExecute = true });
        });
    }

    public CpuInfo Cpu { get; }
    public string Name => Cpu.Name;
    public bool HasWeb { get; }
    public RelayCommand OpenWebCommand { get; }
    public string Note => T(Cpu.Vendor == "Intel" ? "Drv.Cpu.NoteIntel" : "Drv.Cpu.NoteAmd");
}

/// <summary>Una fila del árbol de controladoras, hubs y dispositivos USB.</summary>
public sealed class DeviceRow : LocalizedObject
{
    private readonly DriversViewModel _owner;
    private UpdateRow? _update;

    public DeviceRow(DeviceNode node, DriversViewModel owner)
    {
        Node = node;
        _owner = owner;
        RestartCommand = new AsyncRelayCommand(() => _owner.RestartDeviceAsync(this), () => !_owner.IsBusy);
        ShowUpdateCommand = new RelayCommand(() => _owner.ShowUpdate(_update));
        var page = node.IsController || node.IsBluetooth ? DriverService.VendorPage(node.Manufacturer, node.Name) : null;
        HasWeb = page is not null;
        OpenWebCommand = new RelayCommand(() =>
        {
            if (page is not null)
                Process.Start(new ProcessStartInfo(page) { UseShellExecute = true });
        });
    }

    public DeviceNode Node { get; }
    public AsyncRelayCommand RestartCommand { get; }
    public RelayCommand ShowUpdateCommand { get; }
    public RelayCommand OpenWebCommand { get; }
    public bool HasWeb { get; }

    public string Name => Node.Name.Length > 0 ? Node.Name : Node.InstanceId;
    public Thickness Indent => new(Node.Depth * 26, 0, 0, 6);

    public string Glyph => Node.IsBluetooth ? "" : Node.IsController ? "" : Node.IsHub ? "" : "";

    public string KindText => T(Node.IsController ? "Drv.Dev.Controller" : Node.IsHub ? "Drv.Dev.Hub" : Node.IsBluetooth ? "Drv.Dev.Bluetooth" : "Drv.Dev.Device");

    public bool HasProblem => Node.ProblemCode != 0;
    public string ProblemText => T("Drv.Dev.Problem", Node.ProblemCode);
    public bool IsGeneric => Node.IsBuiltIn && !HasProblem;
    public bool HasUpdate => _update is not null;

    /// <summary>Se puede reiniciar lo que organiza otros dispositivos (controladora, hub) o lo que falla.</summary>
    public bool CanRestart => Node.IsController || Node.IsHub || HasProblem;

    /// <summary>«USB 24AE:1410»: identifica el dispositivo cuando varios se llaman igual («Dispositivo compuesto USB»).</summary>
    public string IdText
    {
        get
        {
            var match = System.Text.RegularExpressions.Regex.Match(Node.InstanceId, @"VID_([0-9A-F]{4})&PID_([0-9A-F]{4})", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            return match.Success ? $"USB {match.Groups[1].Value.ToUpperInvariant()}:{match.Groups[2].Value.ToUpperInvariant()}" : string.Empty;
        }
    }

    public bool HasId => IdText.Length > 0;

    /// <summary>Una controladora que usa el driver genérico de Windows: el fabricante del chipset suele tener uno propio mejor.</summary>
    public bool ShowChipsetHint => Node.IsController && Node.IsBuiltIn;

    public string DriverText
    {
        get
        {
            // Windows pone «(Controladora de host USB estándar)» entre paréntesis como fabricante de sus drivers genéricos.
            var maker = Node.Manufacturer.Length > 0 ? Node.Manufacturer.Trim('(', ')') : "—";
            if (Node.Version.Length == 0)
                return maker;

            var date = Node.Date is { } d ? d.ToString("dd/MM/yyyy") : "—";
            return $"{maker}  ·  v{Node.Version}  ·  {date}";
        }
    }

    public string UpdateText => _update is null ? string.Empty : T("Drv.Dev.UpdateAvailable", _update.Title);

    public void SetUpdate(UpdateRow? update)
    {
        _update = update;
        OnPropertyChanged(nameof(HasUpdate));
        OnPropertyChanged(nameof(UpdateText));
    }

    public void RefreshCommands() => RestartCommand.NotifyCanExecuteChanged();
}

/// <summary>
/// Vista "Drivers": busca drivers nuevos en Windows Update (fuente oficial de Microsoft), los instala con punto de restauración previo
/// y lista todos los drivers instalados avisando de los antiguos, con acceso directo a la web del fabricante.
/// </summary>
public sealed class DriversViewModel : LocalizedObject
{
    private DriverTab _selectedTab;
    private bool _isBusy;
    private string _status = string.Empty;
    private string _installedStatus = string.Empty;
    private bool _searched;
    private bool _loadingInstalled;
    private bool _installedLoaded;
    private bool _rebootNeeded;
    private string _search = string.Empty;
    private DriverFilter _filter;
    private bool _hideMicrosoft = true;
    private bool _onlyOld;
    private List<DriverRow> _allInstalled = new();
    private List<InstalledDriver> _installedRaw = new();

    private readonly TweakItemViewModel? _policyTweak;
    private bool _policyBlocked = DriverService.WindowsUpdateDriversBlocked();
    private string _policyStatus = string.Empty;

    public DriversViewModel(TweaksViewModel tweaks)
    {
        // El ajuste «No actualizar drivers con Windows Update» es un tweak más de la lista: se activa y desactiva igual desde aquí o desde Tweaks.
        _policyTweak = tweaks.AllItems.FirstOrDefault(i => i.Id == "UpdateNoDrivers");
        TogglePolicyCommand = new AsyncRelayCommand(TogglePolicyAsync, () => !IsBusy && _policyTweak is not null);

        Tabs = new ObservableCollection<DriverTab> { new("Updates", ""), new("Devices", ""), new("Installed", "") };
        _selectedTab = Tabs[0];

        Filters = new ObservableCollection<DriverFilter>(new[] { "All", "Display", "Processor", "Net", "Audio", "Storage", "Bluetooth", "System", "Input", "Windows", "Other" }.Select(k => new DriverFilter(k)));
        _filter = Filters[0];

        SearchCommand = new AsyncRelayCommand(SearchAsync, () => !IsBusy);
        InstallCommand = new AsyncRelayCommand(InstallAsync, () => !IsBusy && Updates.Any(u => u.IsChecked));
        ReloadInstalledCommand = new AsyncRelayCommand(LoadInstalledAsync, () => !_loadingInstalled);
        ScanDevicesCommand = new AsyncRelayCommand(ScanDevicesAsync, () => !IsBusy && !_loadingDevices);
        OpenWindowsUpdateCommand = new RelayCommand(() => Process.Start(new ProcessStartInfo("ms-settings:windowsupdate-optionalupdates") { UseShellExecute = true }));
        OpenDeviceManagerCommand = new RelayCommand(() => Process.Start(new ProcessStartInfo("devmgmt.msc") { UseShellExecute = true }));
    }

    public ObservableCollection<DriverTab> Tabs { get; }
    public ObservableCollection<DriverFilter> Filters { get; }
    public ObservableCollection<UpdateRow> Updates { get; } = new();
    public ObservableCollection<UpdateSection> UpdateSections { get; } = new();

    /// <summary>Gráfica(s) y procesador del equipo, con su actualización directa desde el fabricante.</summary>
    public ObservableCollection<GpuCard> Gpus { get; } = new();

    public CpuCard? Cpu { get; private set; }
    public bool HasCpu => Cpu is not null;
    public bool HasGpus => Gpus.Count > 0;
    private bool _vendorLoaded;
    private bool _vendorLoading;
    public bool VendorLoading { get => _vendorLoading; private set => SetProperty(ref _vendorLoading, value); }

    /// <summary>Lee la gráfica y el procesador y comprueba cuál es el último driver del fabricante (la primera vez que se abre la pantalla).</summary>
    public async Task EnsureVendorAsync()
    {
        if (_vendorLoaded || _vendorLoading)
            return;

        VendorLoading = true;
        try
        {
            var gpus = await Task.Run(VendorDrivers.ReadGpus);
            var cpu = await Task.Run(VendorDrivers.ReadCpu);

            Gpus.Clear();
            foreach (var gpu in gpus)
                Gpus.Add(new GpuCard(gpu, message => ChangeLog.Warning(message)));

            Cpu = cpu is null ? null : new CpuCard(cpu);
            _vendorLoaded = true;
            OnPropertyChanged(nameof(Cpu));
            OnPropertyChanged(nameof(HasCpu));
            OnPropertyChanged(nameof(HasGpus));

            foreach (var card in Gpus)
                await card.CheckAsync();
        }
        catch (Exception ex)
        {
            ChangeLog.Warning(ex.Message);
        }
        finally
        {
            VendorLoading = false;
        }
    }

    /// <summary>Los drivers instalados, agrupados por sección (Gráfica, Procesador, Red, Audio…, Windows).</summary>
    public ObservableCollection<DriverSection> Sections { get; } = new();

    public int InstalledShown => Sections.Sum(s => s.Rows.Count);
    public ObservableCollection<ProblemDevice> Problems { get; } = new();

    public AsyncRelayCommand SearchCommand { get; }
    public AsyncRelayCommand InstallCommand { get; }
    public AsyncRelayCommand ReloadInstalledCommand { get; }
    public AsyncRelayCommand ScanDevicesCommand { get; }
    public RelayCommand OpenWindowsUpdateCommand { get; }
    public RelayCommand OpenDeviceManagerCommand { get; }

    public bool IsLoaded => _installedLoaded;

    // ------------------------------------------------------------------ pestañas

    public DriverTab SelectedTab
    {
        get => _selectedTab;
        set
        {
            if (value is null || !SetProperty(ref _selectedTab, value))
                return;

            OnPropertyChanged(nameof(ShowUpdates));
            OnPropertyChanged(nameof(ShowDevices));
            OnPropertyChanged(nameof(ShowInstalled));
            if (ShowInstalled)
                _ = EnsureInstalledAsync();
            else if (ShowDevices)
                _ = EnsureDevicesAsync();
        }
    }

    public bool ShowUpdates => _selectedTab.Key == "Updates";
    public bool ShowDevices => _selectedTab.Key == "Devices";
    public bool ShowInstalled => _selectedTab.Key == "Installed";

    // ------------------------------------------------------------------ hubs y dispositivos

    private bool _loadingDevices;
    private bool _devicesLoaded;
    private string _devicesStatus = string.Empty;

    public ObservableCollection<DeviceRow> Devices { get; } = new();
    public bool LoadingDevices { get => _loadingDevices; private set { if (SetProperty(ref _loadingDevices, value)) ScanDevicesCommand.NotifyCanExecuteChanged(); } }
    public string DevicesStatus { get => _devicesStatus; private set => SetProperty(ref _devicesStatus, value); }
    public bool HasDevices => Devices.Count > 0;
    public bool NoDevices => _devicesLoaded && Devices.Count == 0;

    /// <summary>La primera vez que se abre la pestaña se lee el árbol (rápido, sin tocar nada); el escaneo completo lo lanza el botón.</summary>
    public async Task EnsureDevicesAsync()
    {
        if (_devicesLoaded || _loadingDevices)
            return;

        await ReadDevicesAsync();
    }

    private async Task ReadDevicesAsync()
    {
        LoadingDevices = true;
        DevicesStatus = T("Drv.Dev.Reading");
        try
        {
            var nodes = await Task.Run(DriverService.ReadDeviceTree);
            Devices.Clear();
            foreach (var node in nodes)
                Devices.Add(new DeviceRow(node, this));

            _devicesLoaded = true;
            MarkDeviceUpdates();
            UpdateDevicesSummary();
        }
        catch (Exception ex)
        {
            DevicesStatus = ex.Message;
            ChangeLog.Error(ex.Message);
        }
        finally
        {
            LoadingDevices = false;
            OnPropertyChanged(nameof(HasDevices));
            OnPropertyChanged(nameof(NoDevices));
        }
    }

    /// <summary>
    /// Botón «Escanear hubs y buscar drivers»: Windows vuelve a recorrer controladoras y hubs (detecta lo conectado que no se había
    /// enumerado), se busca en Windows Update y se marca qué dispositivo tiene un driver nuevo disponible.
    /// </summary>
    private async Task ScanDevicesAsync()
    {
        await SearchAsync();
        await ReadDevicesAsync();
    }

    /// <summary>Une lo que ofrece Windows Update con cada dispositivo por su identificador de hardware (el mismo que usa Windows para elegir driver).</summary>
    private void MarkDeviceUpdates()
    {
        foreach (var row in Devices)
        {
            var match = Updates.FirstOrDefault(u => u.Driver.HardwareId.Length > 0
                && row.Node.HardwareIds.Any(id => id.Equals(u.Driver.HardwareId, StringComparison.OrdinalIgnoreCase)));
            row.SetUpdate(match);
        }
    }

    private void UpdateDevicesSummary()
    {
        var controllers = Devices.Count(d => d.Node.IsController);
        var hubs = Devices.Count(d => d.Node.IsHub);
        var problems = Devices.Count(d => d.HasProblem);
        var updates = Devices.Count(d => d.HasUpdate);
        DevicesStatus = T("Drv.Dev.Summary", controllers, hubs, Devices.Count - controllers - hubs, problems, updates);
    }

    public void ShowUpdate(UpdateRow? update)
    {
        if (update is null)
            return;

        update.IsChecked = true;
        SelectedTab = Tabs.First(t => t.Key == "Updates");
        Status = T("Drv.Dev.ReadyToInstall", update.Title);
    }

    public async Task RestartDeviceAsync(DeviceRow row)
    {
        var answer = Dialogs.Show(T(row.Node.IsController || row.Node.IsHub ? "Drv.Dev.RestartConfirmHub" : "Drv.Dev.RestartConfirm", row.Name),
            T("Common.ConfirmTitle"), MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes)
            return;

        IsBusy = true;
        DevicesStatus = T("Drv.Dev.Restarting", row.Name);
        try
        {
            var result = await Task.Run(() => DriverService.RestartDevice(row.Node.InstanceId));
            ChangeLog.Info(T(result.Success ? "Log.DeviceRestarted" : "Log.DeviceRestartFailed", row.Name));
            await Task.Delay(1500);
            await ReadDevicesAsync();
            if (!result.Success)
                DevicesStatus = T("Drv.Dev.RestartFailed", result.Output);
        }
        catch (Exception ex)
        {
            DevicesStatus = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                SearchCommand.NotifyCanExecuteChanged();
                InstallCommand.NotifyCanExecuteChanged();
                TogglePolicyCommand.NotifyCanExecuteChanged();
                ScanDevicesCommand.NotifyCanExecuteChanged();
                foreach (var device in Devices)
                    device.RefreshCommands();
            }
        }
    }

    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    public string InstalledStatus { get => _installedStatus; private set => SetProperty(ref _installedStatus, value); }
    public bool Searched { get => _searched; private set => SetProperty(ref _searched, value); }
    public bool RebootNeeded { get => _rebootNeeded; private set => SetProperty(ref _rebootNeeded, value); }
    public bool LoadingInstalled { get => _loadingInstalled; private set => SetProperty(ref _loadingInstalled, value); }

    /// <summary>Una directiva del equipo (el tweak «No actualizar drivers con Windows Update») impide que Windows los instale por su cuenta.</summary>
    public bool PolicyBlocksAuto => _policyBlocked;

    public AsyncRelayCommand TogglePolicyCommand { get; }

    /// <summary>true si el ajuste existe en la lista de tweaks (siempre, salvo que un día se quite).</summary>
    public bool CanTogglePolicy => _policyTweak is not null;

    public string PolicyStateText => T(_policyBlocked ? "Drv.Policy.Blocked" : "Drv.Policy.Allowed");
    public string PolicyButtonText => T(_policyBlocked ? "Drv.Policy.Allow" : "Drv.Policy.Block");
    public string PolicyStatus { get => _policyStatus; private set => SetProperty(ref _policyStatus, value); }

    /// <summary>Activa o desactiva el ajuste «No actualizar drivers con Windows Update» (necesita permisos de Administrador).</summary>
    private async Task TogglePolicyAsync()
    {
        if (_policyTweak is null)
            return;

        var allowing = _policyBlocked;
        if (allowing && Dialogs.Show(T("Drv.Policy.ConfirmAllow"), T("Common.ConfirmTitle"), MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;

        IsBusy = true;
        PolicyStatus = string.Empty;
        try
        {
            if (allowing)
                await _policyTweak.RevertAsync();
            else
                await _policyTweak.ApplyAsync();

            // Se lee lo que dice el sistema DESPUÉS del cambio (no lo que se pidió).
            _policyBlocked = DriverService.WindowsUpdateDriversBlocked();
            var worked = _policyBlocked != allowing;
            PolicyStatus = worked
                ? T(allowing ? "Drv.Policy.NowAllowed" : "Drv.Policy.NowBlocked")
                : string.IsNullOrEmpty(_policyTweak.Error) ? T("Drv.Policy.Failed") : _policyTweak.Error!;
            ChangeLog.Info(T(allowing ? "Log.DriverPolicyAllowed" : "Log.DriverPolicyBlocked"));
        }
        catch (Exception ex)
        {
            PolicyStatus = ex.Message;
            ChangeLog.Error(ex.Message);
        }
        finally
        {
            IsBusy = false;
            OnPropertyChanged(nameof(PolicyBlocksAuto));
            OnPropertyChanged(nameof(PolicyStateText));
            OnPropertyChanged(nameof(PolicyButtonText));
        }
    }

    public bool NothingOffered => Searched && Updates.Count == 0;
    public bool HasUpdates => Updates.Count > 0;
    public bool HasProblems => Problems.Count > 0;
    public string ProblemsTitle => T("Drv.Problems.Title", Problems.Count);
    public string SelectedCountText => T("Drv.Selected", Updates.Count(u => u.IsChecked));

    // ------------------------------------------------------------------ búsqueda en Windows Update

    private async Task SearchAsync()
    {
        IsBusy = true;
        Status = T("Drv.Searching");
        Updates.Clear();
        Searched = false;
        RebootNeeded = false;
        try
        {
            // Primero se le pide a Windows que recorra de nuevo controladoras y hubs: así se detecta lo conectado que aún no se había enumerado.
            Status = T("Drv.Rescanning");
            var rescan = await Task.Run(DriverService.RescanHardware);
            if (!rescan.Success)
                ChangeLog.Warning(T("Log.RescanFailed", rescan.Output));

            Status = T("Drv.Searching");
            var found = await Task.Run(DriverService.SearchUpdates);
            await EnsureInstalledAsync();

            foreach (var driver in found)
            {
                var row = BuildUpdateRow(driver);
                row.PropertyChanged += (_, args) =>
                {
                    if (args.PropertyName == nameof(UpdateRow.IsChecked))
                    {
                        InstallCommand.NotifyCanExecuteChanged();
                        OnPropertyChanged(nameof(SelectedCountText));
                    }
                };
                Updates.Add(row);
            }

            RebuildUpdateSections();
            Searched = true;
            Status = found.Count == 0 ? T("Drv.None") : T("Drv.Found", found.Count);
            ChangeLog.Info(T("Log.DriversFound", found.Count));
        }
        catch (Exception ex)
        {
            Status = ex.Message;
            ChangeLog.Error(ex.Message);
        }
        finally
        {
            IsBusy = false;
            OnPropertyChanged(nameof(NothingOffered));
            OnPropertyChanged(nameof(HasUpdates));
            OnPropertyChanged(nameof(SelectedCountText));
            InstallCommand.NotifyCanExecuteChanged();
        }
    }

    /// <summary>Reparte los drivers ofrecidos en secciones (Gráfica, Procesador, Red, Audio…, Windows) en un orden fijo.</summary>
    private void RebuildUpdateSections()
    {
        UpdateSections.Clear();
        foreach (var key in DriverRow.SectionOrder)
        {
            var rows = Updates.Where(u => u.Section == key).ToList();
            if (rows.Count > 0)
                UpdateSections.Add(new UpdateSection(key, rows));
        }
    }

    /// <summary>
    /// Compara lo que ofrece Windows Update con lo que ya tienes del mismo fabricante y tipo: si ya tienes uno igual o más nuevo,
    /// el ofrecido no se marca (instalarlo sería bajar de versión).
    /// </summary>
    private UpdateRow BuildUpdateRow(AvailableDriver driver)
    {
        var group = UpdateGroup(driver.DeviceClass);
        var maker = FirstWord(driver.Manufacturer);

        var same = _installedRaw
            .Where(i => i.Date is not null && DriverService.Group(i.DeviceClass) == group
                        && (maker.Length > 0 && (i.Manufacturer.Contains(maker, StringComparison.OrdinalIgnoreCase) || i.DeviceName.Contains(maker, StringComparison.OrdinalIgnoreCase))))
            .ToList();

        if (same.Count == 0 || driver.Date is null)
            return new UpdateRow(driver, "Drv.Note.New", null, preChecked: true);

        var newestInstalled = same.Max(i => i.Date!.Value);
        return driver.Date.Value > newestInstalled
            ? new UpdateRow(driver, "Drv.Note.Newer", newestInstalled.ToString("dd/MM/yyyy"), preChecked: true)
            : new UpdateRow(driver, "Drv.Note.Older", newestInstalled.ToString("dd/MM/yyyy"), preChecked: false);
    }

    private static string UpdateGroup(string windowsUpdateClass) => windowsUpdateClass.ToUpperInvariant() switch
    {
        "SOUND" or "MEDIA" or "AUDIOENDPOINT" => "Audio",
        "DISPLAY" => "Display",
        "NET" or "NETWORK" or "NETWORKADAPTER" => "Net",
        "BLUETOOTH" => "Bluetooth",
        _ => DriverService.Group(windowsUpdateClass),
    };

    private static string FirstWord(string text)
    {
        var word = text.Split(new[] { ' ', ',', '.' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
        return word.Length >= 3 ? word : string.Empty;
    }

    // ------------------------------------------------------------------ instalar

    private async Task InstallAsync()
    {
        var chosen = Updates.Where(u => u.IsChecked).ToList();
        if (chosen.Count == 0)
            return;

        var olderCount = chosen.Count(c => c.IsOlder);
        var message = T("Drv.Confirm", chosen.Count) + (olderCount > 0 ? "\n\n" + T("Drv.ConfirmOlder", olderCount) : string.Empty);
        if (Dialogs.Show(message, T("Common.ConfirmTitle"), MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;

        IsBusy = true;
        try
        {
            // Siempre antes: un punto de restauración, por si un driver diera problemas.
            Status = T("Drv.RestorePoint");
            var restore = await RestorePointService.CreateAsync(T("Drv.RestorePointName"));
            if (!restore.Success)
            {
                ChangeLog.Warning(T("Drv.RestorePointFailed", restore.Message));
                if (Dialogs.Show(T("Drv.RestorePointFailedAsk", restore.Message), T("Common.ConfirmTitle"), MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                {
                    Status = T("Drv.Cancelled");
                    return;
                }
            }

            Status = T("Drv.Installing", chosen.Count);
            var report = await Task.Run(() => DriverService.Install(chosen.Select(c => c.Driver).ToList()));

            foreach (var result in report.Results)
                ChangeLog.Info(T(result.Success ? "Log.DriverInstalledOk" : "Log.DriverInstalledFail", result.Title, result.ResultCode));

            RebootNeeded = report.RebootRequired;
            Status = report.Failed == 0
                ? T("Drv.InstalledAll", report.Succeeded)
                : T("Drv.InstalledSome", report.Succeeded, report.Failed);

            // Lo instalado ya no se ofrece: se quita de la lista y se vuelve a leer lo instalado.
            foreach (var done in chosen.Where(c => report.Results.Any(r => r.Success && r.Title == c.Driver.Title)).ToList())
                Updates.Remove(done);

            RebuildUpdateSections();
            _installedLoaded = false;
            OnPropertyChanged(nameof(HasUpdates));
            OnPropertyChanged(nameof(NothingOffered));
            OnPropertyChanged(nameof(SelectedCountText));
            _ = EnsureInstalledAsync();
        }
        catch (Exception ex)
        {
            Status = ex.Message.Contains("None of the selected", StringComparison.Ordinal) ? T("Drv.NoLonger") : ex.Message;
            ChangeLog.Error(ex.Message);
        }
        finally
        {
            IsBusy = false;
            InstallCommand.NotifyCanExecuteChanged();
        }
    }

    // ------------------------------------------------------------------ instalados

    public string SearchText
    {
        get => _search;
        set
        {
            if (SetProperty(ref _search, value ?? string.Empty))
                ApplyFilter();
        }
    }

    public DriverFilter SelectedFilter
    {
        get => _filter;
        set
        {
            if (value is not null && SetProperty(ref _filter, value))
                ApplyFilter();
        }
    }

    public bool HideMicrosoft
    {
        get => _hideMicrosoft;
        set
        {
            if (SetProperty(ref _hideMicrosoft, value))
                ApplyFilter();
        }
    }

    public bool OnlyOld
    {
        get => _onlyOld;
        set
        {
            if (SetProperty(ref _onlyOld, value))
                ApplyFilter();
        }
    }

    public async Task EnsureInstalledAsync()
    {
        if (_installedLoaded || _loadingInstalled)
            return;

        await LoadInstalledAsync();
    }

    private async Task LoadInstalledAsync()
    {
        if (_loadingInstalled)
            return;

        LoadingInstalled = true;
        InstalledStatus = T("Drv.Loading");
        ReloadInstalledCommand.NotifyCanExecuteChanged();
        try
        {
            var drivers = await Task.Run(DriverService.ReadInstalled);
            var problems = await Task.Run(DriverService.ReadProblems);

            _installedRaw = drivers;
            // Dispositivos idénticos (p. ej. cada núcleo del procesador, que Windows lista uno por uno) se muestran como una sola fila «×N».
            _allInstalled = drivers
                .GroupBy(d => (d.DeviceName, d.Manufacturer, d.Version, d.Date, d.DeviceClass))
                .Select(g => new DriverRow(g.First(), g.Count()))
                .OrderBy(r => r.Driver.Date ?? DateTime.MaxValue)
                .ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();

            Problems.Clear();
            foreach (var problem in problems)
                Problems.Add(problem);

            _installedLoaded = true;
            ApplyFilter();
            OnPropertyChanged(nameof(HasProblems));
            OnPropertyChanged(nameof(ProblemsTitle));
            OnPropertyChanged(nameof(IsLoaded));
        }
        catch (Exception ex)
        {
            InstalledStatus = ex.Message;
            ChangeLog.Error(ex.Message);
        }
        finally
        {
            LoadingInstalled = false;
            ReloadInstalledCommand.NotifyCanExecuteChanged();
        }
    }

    private void ApplyFilter()
    {
        var text = _search.Trim();
        // Los genéricos de Windows (ACPI, HID, controladores estándar…) viven en su propia sección y se ocultan salvo que se pida verla.
        var hideWindows = _hideMicrosoft && _filter.Key != "Windows";
        var rows = _allInstalled.Where(r =>
            (_filter.Key == "All" || r.Section == _filter.Key)
            && (!hideWindows || r.Section != "Windows")
            && (!_onlyOld || r.IsOld)
            && (text.Length == 0
                || r.Name.Contains(text, StringComparison.CurrentCultureIgnoreCase)
                || r.Manufacturer.Contains(text, StringComparison.CurrentCultureIgnoreCase)
                || r.VersionText.Contains(text, StringComparison.CurrentCultureIgnoreCase)))
            .ToList();

        Sections.Clear();
        foreach (var key in DriverRow.SectionOrder)
        {
            var inSection = rows.Where(r => r.Section == key).ToList();
            if (inSection.Count > 0)
                Sections.Add(new DriverSection(key, inSection));
        }

        var old = _allInstalled.Count(r => r.IsOld);
        InstalledStatus = _installedLoaded ? T("Drv.InstalledSummary", rows.Count, _allInstalled.Count, old) : string.Empty;
        OnPropertyChanged(nameof(InstalledShown));
    }
}
