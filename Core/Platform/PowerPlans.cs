using System.Text.RegularExpressions;
using WinForge.Core.Common;

namespace WinForge.Core.Platform;

/// <summary>Planes de energía de Windows (powercfg). Se usa para cambiar de plan al jugar y volver al anterior después.</summary>
public static class PowerPlans
{
    public const string UltimateGuid = "e9a42b02-d5df-448d-aa00-03f14749eb61";
    public const string HighPerformanceGuid = "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c";
    public const string BalancedGuid = "381b4222-f694-41f0-9685-ff5bb260df2e";

    /// <summary>
    /// Pasa a VGC MAX (lo crea y verifica si hace falta). Devuelve el GUID del plan que estaba activo antes, o null si ya estaba
    /// VGC MAX activo. Es lo que usan el Modo Juego y los perfiles: nunca se crea ni se usa otro plan de máximo rendimiento.
    /// </summary>
    public static string? SwitchToVgcMax()
    {
        var max = VgcPowerPlans.Get(VgcPlanKind.Max);
        var current = ActiveGuid();
        if (current is not null && current.Equals(max.Guid, StringComparison.OrdinalIgnoreCase)
            && VgcPowerPlans.GetStatus(max).State == VgcPlanState.Ready)
        {
            return null;
        }

        VgcPowerPlans.Activate(max);
        return current;
    }

    private static readonly Regex GuidPattern =
        new(@"[0-9a-fA-F]{8}(?:-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}", RegexOptions.Compiled);

    private static readonly Regex NamePattern = new(@"\((?<name>[^()]*)\)\s*\*?\s*$", RegexOptions.Compiled);

    public sealed record Plan(string Guid, string Line, bool IsActive)
    {
        /// <summary>Nombre del plan tal como lo muestra powercfg (lo que va entre paréntesis).</summary>
        public string Name
        {
            get
            {
                var match = NamePattern.Match(Line);
                var name = match.Success ? match.Groups["name"].Value.Trim() : string.Empty;
                return name.Length > 0 ? name : Guid;
            }
        }
    }

    public static List<Plan> List()
    {
        var result = ProcessRunner.RunTool("powercfg.exe", "/list");
        if (!result.Success)
            throw new InvalidOperationException($"powercfg /list: {result.Output}");

        var plans = new List<Plan>();
        foreach (var line in result.StdOut.Split('\n'))
        {
            var match = GuidPattern.Match(line);
            if (match.Success)
                plans.Add(new Plan(match.Value.ToLowerInvariant(), line.Trim(), line.TrimEnd().EndsWith('*')));
        }

        return plans;
    }

    public static string? ActiveGuid() => List().FirstOrDefault(p => p.IsActive)?.Guid;

    /// <summary>
    /// Plan creado por el tweak "Plan de energía de máximo rendimiento" ("VGC Ultimate Performance"; también se reconoce el
    /// nombre de la versión anterior). Los planes VGC MAX / Balanced / Saver son otros y los gestiona <see cref="VgcPowerPlans"/>.
    /// </summary>
    public static bool IsOwn(string line) =>
        line.Contains("VGC Ultimate", StringComparison.OrdinalIgnoreCase) || line.Contains("WinForge", StringComparison.OrdinalIgnoreCase);

    public static bool SetActive(string guid) =>
        ProcessRunner.RunTool("powercfg.exe", "/setactive", guid).Success;

    /// <summary>
    /// Plan de máximo rendimiento a usar: el propio de la app si existe, después "Ultimate Performance",
    /// después "Alto rendimiento"; null si el equipo no tiene ninguno (p. ej. algunos portátiles).
    /// </summary>
    public static string? FindMaxPerformance()
    {
        var plans = List();

        // Primero el VGC MAX (verificado y estable); si no está creado, lo que hubiera antes.
        if (plans.Any(p => p.Guid == VgcPowerPlans.Get(VgcPlanKind.Max).Guid))
            return VgcPowerPlans.Get(VgcPlanKind.Max).Guid;

        var own = plans.FirstOrDefault(p => IsOwn(p.Line));
        if (own is not null)
            return own.Guid;

        foreach (var wanted in new[] { UltimateGuid, HighPerformanceGuid })
        {
            if (plans.Any(p => p.Guid == wanted))
                return wanted;
        }

        return null;
    }
}
