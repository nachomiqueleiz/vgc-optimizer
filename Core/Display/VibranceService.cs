using System.Diagnostics;
using WinForge.Core.Common;
using WinForge.Core.Memory;
using WinForge.Core.Platform;
using WinForge.Services;

namespace WinForge.Core.Display;

/// <summary>Lo que el controlador informa de una pantalla ahora mismo, junto con lo que se quería.</summary>
public sealed record VibranceDisplayState(string Name, int Native, int Min, int Max, int Original, int? TargetNative, bool InEffect);

/// <param name="Source">"global", "app:nombre" o null (nada activo).</param>
/// <param name="Reapplied">Veces que hubo que volver a aplicarlo porque el controlador lo había devuelto a otro valor (cambio de resolución, juego a pantalla completa…).</param>
public sealed record VibranceSnapshot(string? Provider, bool Unsupported, string? Source, int? TargetPercent, IReadOnlyList<VibranceDisplayState> Displays, int Reapplied)
{
    public static VibranceSnapshot Idle { get; } = new(null, false, null, null, Array.Empty<VibranceDisplayState>(), 0);
    public bool InEffect => Displays.Count > 0 && Displays.All(d => d.InEffect);
}

/// <summary>
/// Vibrance: sube la saturación de la pantalla a través del controlador de la gráfica, siempre (global) o solo mientras hay un
/// programa abierto. Cada pocos segundos lee el valor REAL del controlador y, si no es el que toca (el controlador lo devuelve
/// a su valor normal al cambiar de resolución, entrar en un juego a pantalla completa, reactivar el monitor…), lo vuelve a poner.
/// Antes de tocar nada guarda el valor original de cada pantalla y lo devuelve al terminar.
/// </summary>
public sealed class VibranceService : IDisposable
{
    private readonly object _gate = new();
    private readonly object _io = new();

    private VibranceSettings _settings = new();
    private System.Threading.Timer? _timer;
    private int _ticking;
    private IVibranceProvider? _provider;
    private bool _probed;
    private int _reapplied;
    private HashSet<string> _applied = new();

    public VibranceSnapshot Snapshot { get; private set; } = VibranceSnapshot.Idle;

    /// <summary>Se dispara (en un hilo de fondo) cada vez que se vuelve a leer el estado.</summary>
    public event Action? Changed;

    private static bool AnyEnabled(VibranceSettings s) => s.GlobalEnabled || s.Apps.Any(a => a.Enabled && a.Name.Length > 0);

    /// <summary>Aplica la configuración: arranca o detiene la vigilancia y actúa ya.</summary>
    public void Apply(VibranceSettings settings)
    {
        lock (_gate)
        {
            _settings = settings;
            _timer?.Dispose();
            _timer = null;

            if (AnyEnabled(settings))
            {
                // Con programas en la lista se comprueba cada segundo qué ventana está delante; solo global, cada 5 s basta para vigilar el valor.
                var period = TimeSpan.FromSeconds(settings.Apps.Any(a => a.Enabled) ? 1 : 5);
                _timer = new System.Threading.Timer(_ => Tick(), null, TimeSpan.Zero, period);
                return;
            }
        }

        // Nada activo: si antes se tocó algo, se devuelve el valor original. Sin nada que devolver no se carga ni el controlador.
        if (settings.Originals.Count > 0 || _provider is not null)
            ThreadPool.QueueUserWorkItem(_ => Tick());
        else
        {
            Snapshot = VibranceSnapshot.Idle;
            Changed?.Invoke();
        }
    }

    /// <summary>Vuelve a leer el controlador (también sirve para que la pantalla muestre el valor real cuando nada está activo).</summary>
    public void Refresh() => ThreadPool.QueueUserWorkItem(_ => Tick());

    // ----------------------------------------------------------------- decisión

    private (int? Percent, string? Source) Decide(VibranceSettings s)
    {
        var apps = s.Apps.Where(a => a.Enabled && a.Name.Length > 0).ToList();
        if (apps.Count > 0)
        {
            string foreground = string.Empty;
            try
            {
                using var fg = Process.GetProcessById(MemoryNative.GetForegroundProcessId());
                foreground = ProcessControl.SafeName(fg);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                // Sin ventana en primer plano.
            }

            // Solo cuenta el programa que tienes DELANTE (el que estás usando). Que esté abierto en segundo plano no basta:
            // un navegador, por ejemplo, casi siempre está abierto y el color cambiaría en todo el sistema.
            var match = apps.FirstOrDefault(a => ProcessControl.NormalizeName(a.Name).Equals(foreground, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                _awayTicks = 0;
                _heldApp = ProcessControl.NormalizeName(match.Name);
                return (Math.Clamp(match.Percent, 0, 100), "app:" + _heldApp);
            }

            // Un instante en otra ventana (Alt+Tab, una notificación, esta propia app) no debe hacer parpadear los colores:
            // se mantiene el programa anterior unos segundos. Pasado ese margen, se vuelve al valor global.
            if (_heldApp is not null)
            {
                var held = apps.FirstOrDefault(a => ProcessControl.NormalizeName(a.Name).Equals(_heldApp, StringComparison.OrdinalIgnoreCase));
                var ownWindow = foreground.Equals(Process.GetCurrentProcess().ProcessName, StringComparison.OrdinalIgnoreCase);
                if (held is not null && (ownWindow || ++_awayTicks <= GraceTicks) && IsRunning(_heldApp))
                    return (Math.Clamp(held.Percent, 0, 100), "app:" + _heldApp);
            }

            _heldApp = null;
            _awayTicks = 0;
        }
        else
        {
            _heldApp = null;
            _awayTicks = 0;
        }

        return s.GlobalEnabled ? (Math.Clamp(s.GlobalPercent, 0, 100), "global") : (null, null);
    }

    private const int GraceTicks = 2;
    private string? _heldApp;
    private int _awayTicks;

    private static bool IsRunning(string normalizedName)
    {
        foreach (var process in Process.GetProcessesByName(normalizedName))
        {
            process.Dispose();
            return true;
        }

        return false;
    }

    // ------------------------------------------------------------------- vigilancia

    private IVibranceProvider? EnsureProvider()
    {
        if (_probed)
            return _provider;

        _probed = true;
        try
        {
            _provider = (IVibranceProvider?)AmdAdlxProvider.TryCreate() ?? NvidiaNvApiProvider.TryCreate();
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or InvalidOperationException)
        {
            _provider = null;
        }

        if (_provider is not null)
            ChangeLog.Info($"Vibrance: {_provider.Name}");
        else
            ChangeLog.Warning("Vibrance: no compatible AMD or NVIDIA graphics driver found.");

        return _provider;
    }

    private void Tick()
    {
        // Evita solapes si una pasada tarda más que el intervalo.
        if (Interlocked.Exchange(ref _ticking, 1) == 1)
            return;

        try
        {
            VibranceSettings settings;
            lock (_gate)
                settings = _settings;

            var (percent, source) = Decide(settings);
            lock (_io)
            {
                var provider = EnsureProvider();
                if (provider is null)
                {
                    Snapshot = new VibranceSnapshot(null, true, source, percent, Array.Empty<VibranceDisplayState>(), _reapplied);
                    Changed?.Invoke();
                    return;
                }

                var states = new List<VibranceDisplayState>();
                var savedOriginals = false;
                foreach (var display in provider.Read())
                {
                    if (percent is { } p)
                    {
                        // Antes del primer cambio se guarda el valor original de esta pantalla.
                        if (!settings.Originals.TryGetValue(display.Key, out var original))
                        {
                            original = display.Current;
                            settings.Originals[display.Key] = original;
                            savedOriginals = true;
                        }

                        var target = original + (int)Math.Round((display.Max - original) * p / 100.0);
                        var current = display.Current;
                        if (current != target)
                        {
                            // Si ya se había aplicado y el controlador lo devolvió a otro valor, es un "reset" (resolución, juego…).
                            if (_applied.Contains(display.Key))
                                _reapplied++;

                            provider.Set(display.Key, target);
                            current = provider.Read().FirstOrDefault(d => d.Key == display.Key)?.Current ?? current;
                        }

                        _applied.Add(display.Key);
                        states.Add(new VibranceDisplayState(display.Name, current, display.Min, display.Max, original, target, current == target));
                    }
                    else if (settings.Originals.TryGetValue(display.Key, out var original))
                    {
                        // Nada activo: se devuelve el valor original de la pantalla y se olvida.
                        if (display.Current != original)
                            provider.Set(display.Key, original);

                        var now = provider.Read().FirstOrDefault(d => d.Key == display.Key)?.Current ?? display.Current;
                        if (now == original)
                        {
                            settings.Originals.Remove(display.Key);
                            _applied.Remove(display.Key);
                            savedOriginals = true;
                        }

                        states.Add(new VibranceDisplayState(display.Name, now, display.Min, display.Max, original, null, true));
                    }
                    else
                    {
                        states.Add(new VibranceDisplayState(display.Name, display.Current, display.Min, display.Max, display.Current, null, true));
                    }
                }

                if (savedOriginals)
                    SettingsService.Save();

                Snapshot = new VibranceSnapshot(provider.Name, false, source, percent, states, _reapplied);
            }

            Changed?.Invoke();
        }
        catch (Exception ex)
        {
            ChangeLog.Error($"Vibrance: {ex.Message}");
        }
        finally
        {
            Volatile.Write(ref _ticking, 0);
        }
    }

    /// <summary>Al cerrar la app: con global activo se deja como está (es "siempre"); si no, se devuelve el original de cada pantalla.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            _timer?.Dispose();
            _timer = null;
        }

        try
        {
            lock (_io)
            {
                if (_provider is not null)
                {
                    var settings = _settings;
                    var baseline = settings.GlobalEnabled ? (int?)Math.Clamp(settings.GlobalPercent, 0, 100) : null;
                    foreach (var display in _provider.Read())
                    {
                        if (!settings.Originals.TryGetValue(display.Key, out var original))
                            continue;

                        var target = baseline is { } p ? original + (int)Math.Round((display.Max - original) * p / 100.0) : original;
                        if (display.Current != target)
                            _provider.Set(display.Key, target);

                        if (baseline is null)
                            settings.Originals.Remove(display.Key);
                    }

                    SettingsService.Save();
                    _provider.Dispose();
                    _provider = null;
                }
            }
        }
        catch (Exception ex)
        {
            ChangeLog.Warning($"Vibrance: {ex.Message}");
        }
    }
}
