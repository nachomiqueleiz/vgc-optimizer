using System.Text.Json;
using WinForge.Core.Common;
using WinForge.Core.Platform;

namespace WinForge.Core.Tweaks;

/// <summary>
/// "Plan de energía de máximo rendimiento": activa el plan VGC MAX (el mismo, verificado, de la pestaña Energía; ya no se crea
/// ningún otro plan aparte). Al revertir se reactiva el plan que había antes. Si la app tenía creado el plan de versiones
/// anteriores ("VGC Ultimate Performance" / "WinForge Ultimate Performance"), se sustituye por VGC MAX.
/// </summary>
public sealed class PowerPlanTweak : TweakBase
{
    // Internos (no privados) para que System.Text.Json pueda construirlos al deserializar.
    // Original = plan que había antes; Created = GUID de VGC MAX si lo creó este ajuste (así se elimina al revertir), si no vacío.
    internal sealed record Saved(string Original, string Created);

    public PowerPlanTweak(string id, TweakCategory category, Rating impact, Rating risk, bool requiresReboot)
        : base(id, category, impact, risk, requiresReboot)
    {
    }

    private static VgcPlanDefinition Max => VgcPowerPlans.Get(VgcPlanKind.Max);

    /// <summary>Un plan de máximo rendimiento de versiones anteriores de la app (se reconoce para migrarlo).</summary>
    private static bool IsLegacy(PowerPlans.Plan plan) => PowerPlans.IsOwn(plan.Line);

    public override bool IsActive()
    {
        var active = PowerPlans.List().FirstOrDefault(p => p.IsActive);
        if (active is null)
            return false;

        return active.Guid.Equals(Max.Guid, StringComparison.OrdinalIgnoreCase) || IsLegacy(active);
    }

    public override void Apply()
    {
        var plans = PowerPlans.List();
        var active = plans.FirstOrDefault(p => p.IsActive)
                     ?? throw new InvalidOperationException("No active power plan found.");

        var existed = plans.Any(p => p.Guid.Equals(Max.Guid, StringComparison.OrdinalIgnoreCase));

        // Se guarda el plan de partida solo la primera vez y nunca uno de los nuestros.
        if (!OriginalStore.Has(Id))
        {
            var original = active.Guid.Equals(Max.Guid, StringComparison.OrdinalIgnoreCase) || IsLegacy(active)
                ? string.Empty
                : active.Guid;

            OriginalStore.Set(Id, JsonSerializer.Serialize(new Saved(original, existed ? string.Empty : Max.Guid)));
        }

        // Crea VGC MAX si falta (o lo repara si alguien lo cambió), lo verifica valor a valor y lo activa.
        VgcPowerPlans.Activate(Max);

        // El plan propio de versiones anteriores sobra: ya se usa VGC MAX.
        foreach (var legacy in PowerPlans.List().Where(p => IsLegacy(p) && !p.IsActive))
            ProcessRunner.RunTool("powercfg.exe", "/delete", legacy.Guid);
    }

    public override void Revert()
    {
        var plans = PowerPlans.List();
        Saved? saved = null;
        if (OriginalStore.TryGet(Id, out var json))
            saved = JsonSerializer.Deserialize<Saved>(json);

        // Se vuelve al plan que había antes; si ya no existe (o no se sabe), al Equilibrado de Windows.
        var target = saved?.Original;
        if (string.IsNullOrEmpty(target) || plans.All(p => !p.Guid.Equals(target, StringComparison.OrdinalIgnoreCase)))
            target = plans.FirstOrDefault(p => p.Guid == PowerPlans.BalancedGuid)?.Guid
                     ?? plans.FirstOrDefault(p => !p.Guid.Equals(Max.Guid, StringComparison.OrdinalIgnoreCase) && !IsLegacy(p))?.Guid;

        if (target is not null)
        {
            var result = ProcessRunner.RunTool("powercfg.exe", "/setactive", target);
            if (!result.Success)
                throw new InvalidOperationException($"powercfg /setactive {target}: {result.Output}");
        }

        // VGC MAX se elimina solo si lo creó este ajuste (si ya existía antes, el usuario lo conserva) y ya no está activo.
        // Los registros de versiones anteriores guardaban el GUID de otro plan en "Created": no cuentan.
        if (saved is not null && saved.Created.Equals(Max.Guid, StringComparison.OrdinalIgnoreCase) && target is not null)
            ProcessRunner.RunTool("powercfg.exe", "/delete", Max.Guid);

        foreach (var legacy in PowerPlans.List().Where(p => IsLegacy(p) && !p.IsActive))
            ProcessRunner.RunTool("powercfg.exe", "/delete", legacy.Guid);

        OriginalStore.Remove(Id);
    }
}
