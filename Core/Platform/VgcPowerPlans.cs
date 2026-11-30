using System.Globalization;
using System.Text.RegularExpressions;
using WinForge.Core.Common;

namespace WinForge.Core.Platform;

public enum VgcPlanKind
{
    Max,
    Balanced,
    Saver,
}

/// <summary>Un ajuste de un plan de energía: valor con corriente (AC) y con batería (DC).</summary>
/// <param name="Optional">Ajustes que no existen en todos los equipos (p. ej. los de CPU híbrida): si Windows no los acepta se ignoran.</param>
public sealed record PlanValue(string Subgroup, string Setting, int Ac, int Dc, bool Optional = false);

public sealed record VgcPlanDefinition(VgcPlanKind Kind, string Guid, string Name, string Description, IReadOnlyList<PlanValue> Values);

public enum VgcPlanState
{
    NotInstalled,
    Ready,
    Modified,
}

public sealed record VgcPlanStatus(VgcPlanState State, int Correct, int Total);

/// <summary>
/// Los tres planes propios: VGC MAX (rendimiento), VGC Balanced (equilibrado) y VGC Saver (ahorro).
/// Tienen un GUID fijo (se reconocen aunque se les cambie el nombre), se crean a partir del plan "Equilibrado" de Windows y
/// después se escribe y se VERIFICA con powercfg cada uno de sus valores. Solo se usan ajustes oficiales de Windows dentro
/// de sus rangos válidos (nada de desactivar estados de reposo del procesador ni otros trucos que dan inestabilidad).
/// Si alguien los modifica, se pueden restaurar con un clic.
/// </summary>
public static class VgcPowerPlans
{
    // Subgrupos
    private const string Processor = "54533251-82be-4824-96c1-47b60b740d00";
    private const string Sleep = "238c9fa8-0aad-41ed-83f4-97be242c8f20";
    private const string Video = "7516b95f-f776-4464-8c53-06167f40cc99";
    private const string Disk = "0012ee47-9041-4b5d-9b77-535fba8b1442";
    private const string Usb = "2a737441-1930-4402-8d77-b2bebba308a3";
    private const string Pcie = "501a4d13-42af-4429-9fd1-a8218c268e20";
    private const string Wireless = "19cbb8fa-5279-450e-9fac-8a3d5fedd0c1";

    // Ajustes
    private const string MinState = "893dee8e-2bef-41e0-89c6-b55d0929964c";
    private const string MaxState = "bc5038f7-23e0-4960-96da-33abaf5935ec";
    private const string MinStateClass1 = "893dee8e-2bef-41e0-89c6-b55d0929964d";
    private const string MaxStateClass1 = "bc5038f7-23e0-4960-96da-33abaf5935ed";
    private const string BoostMode = "be337238-0d82-4146-a960-4f3749d470c7";
    private const string Epp = "36687f9e-e3a5-4dbf-b1dc-15eb381c6863";
    private const string EppClass1 = "36687f9e-e3a5-4dbf-b1dc-15eb381c6864";
    private const string MinCores = "0cc5b647-c1df-4637-891a-dec35c318583";
    private const string MaxCores = "ea062031-0e34-4ff1-9b6d-eb1059334028";
    private const string CoolingPolicy = "94d3a615-a899-4ac5-ae2b-e4d8f634367f";
    private const string StandbyIdle = "29f6c1db-86da-48c5-9fdb-f2b67b1f44da";
    private const string VideoIdle = "3c0bc021-c8a8-4e07-a973-6b14cbcb2b7e";
    private const string DiskIdle = "6738e2c4-e8a5-4a42-b16a-e040e769756e";
    private const string UsbSuspend = "48e6b7a6-50f5-4782-a5d4-53bb8f07e226";
    private const string LinkState = "ee12f906-d277-404b-b6da-e5fa1a576df5";
    private const string WirelessMode = "12bbebe6-58d6-4636-95bb-3217ef867c1a";

    private const string BalancedGuid = "381b4222-f694-41f0-9685-ff5bb260df2e";

    private static readonly Regex GuidPattern =
        new(@"[0-9a-fA-F]{8}(?:-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}", RegexOptions.Compiled);

    private static readonly Regex HexPattern = new(@"0x[0-9a-fA-F]{8}", RegexOptions.Compiled);

    public static IReadOnlyList<VgcPlanDefinition> All { get; } = new[]
    {
        new VgcPlanDefinition(VgcPlanKind.Max, "7c0e9a21-3d54-4b6e-8f10-5a2d4c9b7e01", "VGC MAX",
            "VGC Optimizer: maximum performance. Fast ramp-up, no core parking, active cooling.",
            new PlanValue[]
            {
                // Procesador: siempre listo, sin aparcar núcleos y con refrigeración activa.
                new(Processor, MinState, 100, 50),
                new(Processor, MaxState, 100, 100),
                new(Processor, MinStateClass1, 100, 50, Optional: true),
                new(Processor, MaxStateClass1, 100, 100, Optional: true),
                new(Processor, BoostMode, 2, 2),
                new(Processor, Epp, 0, 20, Optional: true),
                new(Processor, EppClass1, 0, 20, Optional: true),
                new(Processor, MinCores, 100, 100, Optional: true),
                new(Processor, MaxCores, 100, 100, Optional: true),
                new(Processor, CoolingPolicy, 1, 1, Optional: true),
                // Dispositivos: sin ahorros que añadan latencia.
                new(Usb, UsbSuspend, 0, 0),
                new(Pcie, LinkState, 0, 1),
                new(Wireless, WirelessMode, 0, 0, Optional: true),
                new(Disk, DiskIdle, 0, 1200),
                new(Video, VideoIdle, 900, 300),
                new(Sleep, StandbyIdle, 3600, 900),
            }),

        new VgcPlanDefinition(VgcPlanKind.Balanced, "7c0e9a21-3d54-4b6e-8f10-5a2d4c9b7e02", "VGC Balanced",
            "VGC Optimizer: balanced. Reacts fast when you need it and rests when you don't.",
            new PlanValue[]
            {
                new(Processor, MinState, 5, 5),
                new(Processor, MaxState, 100, 100),
                new(Processor, MinStateClass1, 5, 5, Optional: true),
                new(Processor, MaxStateClass1, 100, 100, Optional: true),
                new(Processor, BoostMode, 2, 1),
                new(Processor, Epp, 33, 60, Optional: true),
                new(Processor, EppClass1, 33, 60, Optional: true),
                new(Processor, MinCores, 50, 10, Optional: true),
                new(Processor, MaxCores, 100, 100, Optional: true),
                new(Processor, CoolingPolicy, 1, 0, Optional: true),
                new(Usb, UsbSuspend, 1, 1),
                new(Pcie, LinkState, 1, 1),
                new(Wireless, WirelessMode, 0, 2, Optional: true),
                new(Disk, DiskIdle, 1200, 600),
                new(Video, VideoIdle, 600, 300),
                new(Sleep, StandbyIdle, 1800, 900),
            }),

        new VgcPlanDefinition(VgcPlanKind.Saver, "7c0e9a21-3d54-4b6e-8f10-5a2d4c9b7e03", "VGC Saver",
            "VGC Optimizer: power saving. Lower clocks, no turbo, quick sleep.",
            new PlanValue[]
            {
                new(Processor, MinState, 5, 5),
                new(Processor, MaxState, 80, 70),
                new(Processor, MinStateClass1, 5, 5, Optional: true),
                new(Processor, MaxStateClass1, 80, 70, Optional: true),
                new(Processor, BoostMode, 0, 0),
                new(Processor, Epp, 70, 90, Optional: true),
                new(Processor, EppClass1, 70, 90, Optional: true),
                new(Processor, MinCores, 10, 5, Optional: true),
                new(Processor, MaxCores, 100, 100, Optional: true),
                new(Processor, CoolingPolicy, 0, 0, Optional: true),
                new(Usb, UsbSuspend, 1, 1),
                new(Pcie, LinkState, 2, 2),
                new(Wireless, WirelessMode, 2, 3, Optional: true),
                new(Disk, DiskIdle, 600, 300),
                new(Video, VideoIdle, 300, 120),
                new(Sleep, StandbyIdle, 900, 300),
            }),
    };

    public static VgcPlanDefinition Get(VgcPlanKind kind) => All.First(p => p.Kind == kind);

    public static bool IsVgcPlan(string guid) => All.Any(p => p.Guid.Equals(guid, StringComparison.OrdinalIgnoreCase));

    // ------------------------------------------------------------------ estado

    /// <summary>Lee de verdad los valores del plan (powercfg /qh) y los compara con la definición.</summary>
    public static VgcPlanStatus GetStatus(VgcPlanDefinition plan, IReadOnlyList<PowerPlans.Plan>? plans = null)
    {
        plans ??= PowerPlans.List();
        if (plans.All(p => !p.Guid.Equals(plan.Guid, StringComparison.OrdinalIgnoreCase)))
            return new VgcPlanStatus(VgcPlanState.NotInstalled, 0, plan.Values.Count(v => !v.Optional));

        var actual = ReadValues(plan.Guid);
        var required = plan.Values.Where(v => !v.Optional).ToList();
        var correct = required.Count(v => actual.TryGetValue(v.Setting, out var pair) && pair.Ac == v.Ac && pair.Dc == v.Dc);

        // Los opcionales solo cuentan si el equipo los tiene (aparecen en la lectura): entonces también deben coincidir.
        var optionalPresent = plan.Values.Where(v => v.Optional && actual.ContainsKey(v.Setting)).ToList();
        var optionalOk = optionalPresent.Count(v => actual[v.Setting].Ac == v.Ac && actual[v.Setting].Dc == v.Dc);

        var total = required.Count + optionalPresent.Count;
        var ok = correct + optionalOk;
        return new VgcPlanStatus(ok == total ? VgcPlanState.Ready : VgcPlanState.Modified, ok, total);
    }

    /// <summary>Todos los valores (AC, DC) de un plan, indexados por GUID del ajuste, en una sola llamada a powercfg.</summary>
    private static Dictionary<string, (int Ac, int Dc)> ReadValues(string planGuid)
    {
        var result = ProcessRunner.RunTool("powercfg.exe", "/qh", planGuid);
        if (!result.Success)
            throw new InvalidOperationException($"powercfg /qh: {result.Output}");

        var wanted = All.SelectMany(p => p.Values).Select(v => v.Setting).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var values = new Dictionary<string, (int, int)>(StringComparer.OrdinalIgnoreCase);

        string? current = null;
        var hex = new List<int>();

        void Flush()
        {
            if (current is not null && hex.Count >= 2)
                values[current] = (hex[^2], hex[^1]); // al final de cada bloque: índice con corriente y con batería

            hex.Clear();
        }

        foreach (var line in result.StdOut.Split('\n'))
        {
            var guid = GuidPattern.Match(line);
            if (guid.Success)
            {
                Flush();
                current = wanted.Contains(guid.Value) ? guid.Value.ToLowerInvariant() : null;
                continue;
            }

            if (current is null)
                continue;

            foreach (Match match in HexPattern.Matches(line))
                hex.Add(int.Parse(match.Value[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture));
        }

        Flush();
        return values.ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase);
    }

    // ---------------------------------------------------------------- acciones

    /// <summary>Crea el plan si falta (o lo repara si alguien lo cambió) y comprueba que quedó exactamente como se definió.</summary>
    public static void Install(VgcPlanDefinition plan)
    {
        var plans = PowerPlans.List();
        var exists = plans.Any(p => p.Guid.Equals(plan.Guid, StringComparison.OrdinalIgnoreCase));

        if (!exists)
        {
            var source = plans.Any(p => p.Guid == BalancedGuid)
                ? BalancedGuid
                : (plans.FirstOrDefault(p => p.IsActive) ?? plans.First()).Guid;

            Run("-duplicatescheme", source, plan.Guid);
        }

        Run("-changename", plan.Guid, plan.Name, plan.Description);

        foreach (var value in plan.Values)
        {
            var ac = ProcessRunner.RunTool("powercfg.exe", "-setacvalueindex", plan.Guid, value.Subgroup, value.Setting, value.Ac.ToString(CultureInfo.InvariantCulture));
            var dc = ProcessRunner.RunTool("powercfg.exe", "-setdcvalueindex", plan.Guid, value.Subgroup, value.Setting, value.Dc.ToString(CultureInfo.InvariantCulture));

            if (!value.Optional && !(ac.Success && dc.Success))
                throw new InvalidOperationException($"{plan.Name}: {(ac.Success ? dc : ac).Output}");
        }

        var status = GetStatus(plan);
        if (status.State != VgcPlanState.Ready)
            throw new InvalidOperationException($"{plan.Name}: {status.Correct}/{status.Total}");
    }

    /// <summary>Instala/repara si hace falta y lo pone como plan activo.</summary>
    public static void Activate(VgcPlanDefinition plan)
    {
        if (GetStatus(plan).State != VgcPlanState.Ready)
            Install(plan);

        Run("/setactive", plan.Guid);
    }

    /// <summary>Elimina el plan. Si estaba activo antes se pasa al Equilibrado de Windows (Windows no deja borrar el activo).</summary>
    public static void Remove(VgcPlanDefinition plan)
    {
        var plans = PowerPlans.List();
        if (plans.FirstOrDefault(p => p.IsActive)?.Guid.Equals(plan.Guid, StringComparison.OrdinalIgnoreCase) == true)
        {
            var fallback = plans.FirstOrDefault(p => p.Guid == BalancedGuid)
                           ?? plans.FirstOrDefault(p => !p.Guid.Equals(plan.Guid, StringComparison.OrdinalIgnoreCase));

            if (fallback is null)
                throw new InvalidOperationException("No other power plan to switch to.");

            Run("/setactive", fallback.Guid);
        }

        Run("/delete", plan.Guid);
    }

    private static void Run(params string[] args)
    {
        var result = ProcessRunner.RunTool("powercfg.exe", args);
        if (!result.Success)
            throw new InvalidOperationException($"powercfg {args[0]}: {result.Output}");
    }
}
