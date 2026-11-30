using System.IO;
using System.Text.Json;
using WinForge.Core.Memory;

namespace WinForge.Services;

/// <summary>Configuración del motor de RAM (limpieza periódica e inteligente). También viaja dentro de los perfiles.</summary>
public sealed class RamSettings
{
    public bool PeriodicEnabled { get; set; }
    public int PeriodicMinutes { get; set; } = 10;

    public bool SmartEnabled { get; set; }
    public int StandbyThresholdGb { get; set; } = 4;
    public int FreeBelowPercent { get; set; } = 15;
    public int CooldownSeconds { get; set; } = 60;

    public bool SkipForeground { get; set; } = true;

    /// <summary>Valor de <see cref="CleanTargets"/> (flags).</summary>
    public int Targets { get; set; } = (int)CleanTargets.Standard;

    /// <summary>Procesos que nunca se tocan, separados por comas.</summary>
    public string ExcludedProcesses { get; set; } = string.Empty;

    public RamSettings Clone() => (RamSettings)MemberwiseClone();
}

/// <summary>Comportamiento general de la aplicación (ventana, bandeja).</summary>
public sealed class GeneralSettings
{
    /// <summary>La X de la ventana oculta WinForge en la bandeja en vez de cerrarla.</summary>
    public bool CloseToTray { get; set; } = true;

    /// <summary>Minimizar oculta WinForge en la bandeja en vez de dejarlo en la barra de tareas.</summary>
    public bool MinimizeToTray { get; set; } = true;

    /// <summary>Abrir siempre como administrador (la app necesita esos permisos para casi todo).</summary>
    public bool AlwaysRunAsAdmin { get; set; } = true;

    /// <summary>true cuando el usuario ya eligió qué hace la X de la ventana (la primera vez se le pregunta).</summary>
    public bool CloseChoiceMade { get; set; }

    /// <summary>true = menú compacto (5 secciones con pestañas); false = menú clásico (todas las pantallas en una lista).</summary>
    public bool CompactMenu { get; set; } = true;

    /// <summary>Mostrar los cuadros de ayuda (explicaciones) al principio de cada pantalla.</summary>
    public bool ShowHelp { get; set; } = true;

    /// <summary>Crear un punto de restauración de Windows antes de aplicar un perfil de tweaks.</summary>
    public bool RestorePointBeforeProfile { get; set; } = true;

    /// <summary>Buscar versiones nuevas de la app al abrirla (como mucho una vez al día).</summary>
    public bool AutoCheckUpdates { get; set; } = true;

    public DateTime LastUpdateCheck { get; set; }

    /// <summary>Dónde buscar versiones nuevas: «usuario/repositorio» de GitHub o la dirección de un JSON. Vacío = el valor que trae la app.</summary>
    public string UpdateSource { get; set; } = string.Empty;

    /// <summary>true cuando ya se vio (o se saltó) la bienvenida de la primera vez.</summary>
    public bool OnboardingDone { get; set; }

    /// <summary>Mostrar los consejos «¿Sabías que…?» en el Inicio.</summary>
    public bool ShowTips { get; set; } = true;

    /// <summary>Color de acento de la app (Violet, Blue, Cyan, Green, Orange, Red, Pink).</summary>
    public string Accent { get; set; } = "Violet";
}

/// <summary>Modo Juego automático: qué hacer cuando se detecta uno de los juegos de la lista.</summary>
public sealed class GameModeSettings
{
    public bool Enabled { get; set; }

    /// <summary>Nombres de proceso (sin .exe) que cuentan como "juego".</summary>
    public List<string> Games { get; set; } = new();

    public bool RaisePriority { get; set; } = true;

    /// <summary>Bajar la prioridad y activar el modo eficiencia de los programas de <see cref="ReduceList"/> mientras se juega.</summary>
    public bool ReduceBackground { get; set; } = true;

    public List<string> ReduceList { get; set; } = new()
    {
        "OneDrive", "Teams", "ms-teams", "Dropbox", "GoogleDriveFS", "SearchApp", "YourPhone", "PhoneExperienceHost",
        "WidgetService", "Widgets", "MicrosoftEdgeUpdate", "OfficeClickToRun", "AdobeUpdateService", "SteamWebHelper",
    };

    /// <summary>Congelar (suspender) estos programas mientras se juega y reanudarlos después.</summary>
    public bool PauseBackground { get; set; }

    public List<string> PauseList { get; set; } = new();

    public bool CleanRam { get; set; } = true;
    public bool HoldTimer { get; set; } = true;
    public bool MaxPowerPlan { get; set; } = true;

    /// <summary>Subir la prioridad del audio de Windows (audiodg) mientras se juega: evita chasquidos si la CPU va justa.</summary>
    public bool PrioritizeAudio { get; set; } = true;

    /// <summary>Detener servicios pesados de Windows (búsqueda, actualizaciones, telemetría…) mientras se juega y reanudarlos después.</summary>
    public bool PauseServices { get; set; }

    /// <summary>Silenciar las notificaciones de Windows mientras se juega (y devolverlas al terminar).</summary>
    public bool SilenceNotifications { get; set; } = true;

    /// <summary>Tiempo jugado por juego (nombre de proceso → total), medido por el propio Modo Juego.</summary>
    public Dictionary<string, GamePlaytime> Playtime { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Ruta completa del .exe de cada juego (se aprende al verlo ejecutarse o al buscarlo en las tiendas).</summary>
    public Dictionary<string, string> GamePaths { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>Tiempo jugado acumulado de un juego.</summary>
public sealed class GamePlaytime
{
    public double Seconds { get; set; }
    public int Sessions { get; set; }
    public DateTime LastPlayed { get; set; }
}

/// <summary>Regla permanente para un programa: prioridad, núcleos de CPU y modo eficiencia.</summary>
public sealed class ProcessRule
{
    public string Name { get; set; } = string.Empty;

    /// <summary>Idle, BelowNormal, Normal, AboveNormal o High.</summary>
    public string Priority { get; set; } = "Normal";

    /// <summary>Máscara de afinidad de CPU (grupo 0); 0 = no tocar.</summary>
    public ulong AffinityMask { get; set; }

    /// <summary>true = forzar el modo eficiencia (EcoQoS) del programa.</summary>
    public bool EfficiencyMode { get; set; }

    public bool Enabled { get; set; } = true;
}

public sealed class ProcessSettings
{
    public List<ProcessRule> Rules { get; set; } = new();

    /// <summary>Equilibrio automático (estilo ProBalance): baja la prioridad de lo que acapara la CPU en segundo plano.</summary>
    public bool BalanceEnabled { get; set; }

    /// <summary>% de CPU total a partir del cual un programa en segundo plano se considera que acapara.</summary>
    public int BalanceThresholdPercent { get; set; } = 25;

    /// <summary>Segundos seguidos por encima del umbral antes de actuar.</summary>
    public int BalanceSeconds { get; set; } = 6;
}

public sealed class NetworkSettings
{
    /// <summary>Servidores a los que se hace ping, separados por comas.</summary>
    public string PingTargets { get; set; } = "1.1.1.1, 8.8.8.8";
}

/// <summary>Configuración del mantenimiento de la resolución del temporizador.</summary>
public sealed class TimerSettings
{
    /// <summary>Mantener la resolución mientras WinForge esté abierto (también en segundo plano).</summary>
    public bool Enabled { get; set; }

    /// <summary>Resolución objetivo en ms; 0 = la más fina que admita el hardware.</summary>
    public double TargetMs { get; set; }
}

/// <summary>Vibrance para un programa concreto: se aplica mientras ese programa está abierto.</summary>
public sealed class VibranceRule
{
    public string Name { get; set; } = string.Empty;

    /// <summary>0–100 %: cuánto se sube la saturación por encima del valor normal de cada pantalla.</summary>
    public int Percent { get; set; } = 50;

    public bool Enabled { get; set; } = true;
}

/// <summary>Vibrance (saturación de color de la pantalla): siempre (global) y/o solo con ciertos programas abiertos.</summary>
public sealed class VibranceSettings
{
    public bool GlobalEnabled { get; set; }
    public int GlobalPercent { get; set; } = 50;
    public List<VibranceRule> Apps { get; set; } = new();

    /// <summary>Valor original de cada pantalla (en la escala del controlador) antes de que esta app lo tocara; para devolverlo siempre.</summary>
    public Dictionary<string, int> Originals { get; set; } = new();
}

/// <summary>
/// Overlay de rendimiento sobre el juego: qué métricas muestra, dónde y cuándo. Cada métrica se enciende o apaga por separado.
/// </summary>
public sealed class OverlaySettings
{
    public bool Enabled { get; set; }

    /// <summary>"Always" = siempre que esté activado; "Games" = solo mientras hay un juego delante (pantalla completa/sin bordes o de la lista del Modo Juego).</summary>
    public string When { get; set; } = "Games";

    /// <summary>TopLeft, TopRight, BottomLeft, BottomRight o Custom (posición arrastrada).</summary>
    public string Corner { get; set; } = "TopLeft";

    /// <summary>Posición arrastrada: fracción 0–1 del ancho y alto del monitor.</summary>
    public double CustomX { get; set; } = 0.02;
    public double CustomY { get; set; } = 0.02;

    /// <summary>Vertical (lista) u Horizontal (una barra).</summary>
    public string Layout { get; set; } = "Vertical";

    public int ScalePercent { get; set; } = 100;
    public int OpacityPercent { get; set; } = 85;

    /// <summary>Tecla para mostrar u ocultar el overlay en cualquier momento (F9, F10…, o ninguna).</summary>
    public string Hotkey { get; set; } = "Ctrl+Shift+F10";

    public bool Fps { get; set; } = true;
    public bool FrameTime { get; set; }
    public bool OnePercentLow { get; set; } = true;
    public bool CpuLoad { get; set; } = true;
    public bool CpuTemp { get; set; } = true;
    public bool CpuClock { get; set; } = true;
    public bool CpuPower { get; set; }
    public bool GpuLoad { get; set; } = true;
    public bool GpuTemp { get; set; } = true;
    public bool GpuClock { get; set; } = true;
    public bool GpuMemClock { get; set; }
    public bool GpuPower { get; set; }
    public bool Vram { get; set; } = true;
    public bool Ram { get; set; } = true;
    public bool Ping { get; set; }
}

/// <summary>Ajustes de apps de terceros (Discord…) que hizo esta app.</summary>
public sealed class AppTuningSettings
{
    /// <summary>Ramas de Discord (stable, ptb, canary) donde esta app instaló Vencord: sirve para avisar si una actualización de Discord lo desactiva.</summary>
    public List<string> VencordBranches { get; set; } = new();

    /// <summary>Versión del instalador de Vencord que se descargó (para saber si hay una nueva).</summary>
    public string VencordCliTag { get; set; } = string.Empty;
}

/// <summary>Mira (crosshair) sobre el juego.</summary>
public sealed class CrosshairSettings
{
    public bool Enabled { get; set; }

    /// <summary>Se oculta temporalmente con la tecla de acceso rápido sin apagar la mira.</summary>
    public bool Hidden { get; set; }

    /// <summary>"Games" = solo con un juego delante; "Always" = siempre mientras esté activada.</summary>
    public string When { get; set; } = "Games";

    /// <summary>Cross, CrossDot, Dot, Circle o CircleDot.</summary>
    public string Style { get; set; } = "CrossDot";

    /// <summary>Green, Red, White, Cyan, Yellow o Magenta.</summary>
    public string Color { get; set; } = "Green";

    /// <summary>Largo de cada brazo (o radio del círculo), en píxeles.</summary>
    public int Size { get; set; } = 10;

    public int Thickness { get; set; } = 2;
    public int Gap { get; set; } = 4;
    public int OpacityPercent { get; set; } = 100;
    public bool Outline { get; set; } = true;
    public int OffsetX { get; set; }
    public int OffsetY { get; set; }
    public string Hotkey { get; set; } = "Ctrl+Shift+F9";
}

/// <summary>Configuración local persistente (%AppData%\VGC Optimizer\settings.json).</summary>
public sealed class StutterSettings
{
    /// <summary>Vigilar los tirones del sistema mientras la app está abierta (casi no consume).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Un tirón es una pausa de todo el sistema de al menos tantos milisegundos.</summary>
    public int ThresholdMs { get; set; } = 100;
}

public sealed class AppSettings
{
    /// <summary>Código de idioma de la interfaz ("es" / "en"). Null = detectar del sistema.</summary>
    public string? Language { get; set; }

    /// <summary>Id del último perfil aplicado.</summary>
    public string? ActiveProfileId { get; set; }

    public RamSettings Ram { get; set; } = new();

    public TimerSettings Timer { get; set; } = new();

    public GeneralSettings General { get; set; } = new();

    public CrosshairSettings Crosshair { get; set; } = new();

    public AppTuningSettings AppTuning { get; set; } = new();

    public GameModeSettings GameMode { get; set; } = new();

    public ProcessSettings Processes { get; set; } = new();

    public NetworkSettings Network { get; set; } = new();

    public VibranceSettings Vibrance { get; set; } = new();

    public OverlaySettings Overlay { get; set; } = new();

    public StutterSettings Stutter { get; set; } = new();

    /// <summary>Nombres de las entradas de inicio que añadió esta app (son las únicas que puede quitar).</summary>
    public List<string> StartupAdded { get; set; } = new();
}

public static class SettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly object Gate = new();

    public static string DataDirectory { get; } = ResolveDataDirectory();

    /// <summary>
    /// Carpeta de datos "VGC Optimizer". Si existe la de la versión anterior (llamada "WinForge") se mueve a la nueva,
    /// así no se pierde la configuración, los perfiles ni las copias de los valores originales de los tweaks.
    /// </summary>
    private static string ResolveDataDirectory()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var current = Path.Combine(appData, "VGC Optimizer");
        var legacy = Path.Combine(appData, "WinForge");

        try
        {
            if (!Directory.Exists(current) && Directory.Exists(legacy))
                Directory.Move(legacy, current);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Si no se puede mover, la app arranca con configuración nueva (no es crítico).
        }

        return current;
    }

    public static string SettingsPath { get; } = Path.Combine(DataDirectory, "settings.json");

    public static AppSettings Current { get; private set; } = new();

    /// <summary>Carga la configuración; si no existe o está corrupta se usan los valores por defecto.</summary>
    public static void Load()
    {
        lock (Gate)
        {
            try
            {
                if (File.Exists(SettingsPath))
                {
                    var json = File.ReadAllText(SettingsPath);
                    Current = JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
                    Current.Ram ??= new RamSettings();
                    Current.Timer ??= new TimerSettings();
                    Current.General ??= new GeneralSettings();
                    Current.GameMode ??= new GameModeSettings();
                    Current.Processes ??= new ProcessSettings();
                    Current.Network ??= new NetworkSettings();
                    Current.StartupAdded ??= new List<string>();
                    Current.Vibrance ??= new VibranceSettings();
                    Current.Vibrance.Apps ??= new List<VibranceRule>();
                    Current.Vibrance.Originals ??= new Dictionary<string, int>();
                    return;
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                // Archivo ilegible: se parte de la configuración por defecto.
            }

            Current = new AppSettings();
        }
    }

    /// <summary>Guarda de forma atómica (archivo temporal + reemplazo) para no corromper el JSON.</summary>
    public static void Save()
    {
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(DataDirectory);
                var tmp = SettingsPath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(Current, JsonOptions));
                File.Move(tmp, SettingsPath, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Sin permisos de escritura: la app sigue funcionando, solo no persiste.
            }
        }
    }
}
