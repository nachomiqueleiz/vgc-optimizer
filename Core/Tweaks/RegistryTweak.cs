using System.Text.Json;
using WinForge.Core.Common;

namespace WinForge.Core.Tweaks;

/// <summary>
/// Tweak basado en valores de registro. Admite una lista fija o una fábrica dinámica
/// (p. ej. una entrada por cada interfaz de red presente).
/// </summary>
public sealed class RegistryTweak : TweakBase
{
    private readonly Func<IReadOnlyList<RegValue>> _values;

    public RegistryTweak(string id, TweakCategory category, Rating impact, Rating risk, bool requiresReboot,
        params RegValue[] values)
        : this(id, category, impact, risk, requiresReboot, () => values)
    {
    }

    public RegistryTweak(string id, TweakCategory category, Rating impact, Rating risk, bool requiresReboot,
        Func<IReadOnlyList<RegValue>> valuesFactory)
        : base(id, category, impact, risk, requiresReboot)
    {
        _values = valuesFactory;
    }

    public override bool IsActive()
    {
        var values = _values();
        if (values.Count == 0)
            return false;

        foreach (var v in values)
        {
            if (!RegistryAccess.TryRead(v.Hive, v.SubKey, v.Name, out var current, out _)
                || !RegistryAccess.ValuesEqual(current, v.Value))
                return false;
        }

        return true;
    }

    public override void Apply()
    {
        var values = _values();
        if (values.Count == 0)
            throw new TweakNotApplicableException("No registry targets found on this system.");

        // Solo se guarda el original la primera vez y solo si el sistema aún no estaba optimizado:
        // así "revertir" siempre devuelve el estado previo real y no uno ya modificado por nosotros.
        if (!OriginalStore.Has(Id) && !IsActive())
        {
            var snapshot = values.Select(v => RegistryAccess.Capture(v)).ToList();
            OriginalStore.Set(Id, JsonSerializer.Serialize(snapshot));
        }

        foreach (var v in values)
            RegistryAccess.Write(v.Hive, v.SubKey, v.Name, v.Value, v.Kind);
    }

    public override void Revert()
    {
        if (OriginalStore.TryGet(Id, out var json))
        {
            var snapshot = JsonSerializer.Deserialize<List<RegOriginal>>(json) ?? new List<RegOriginal>();
            foreach (var original in snapshot)
                RegistryAccess.Restore(original);

            OriginalStore.Remove(Id);
            return;
        }

        // Sin copia (el sistema ya venía optimizado): valores de fábrica de Windows.
        foreach (var v in _values())
        {
            if (v.Stock is null)
                RegistryAccess.DeleteValue(v.Hive, v.SubKey, v.Name);
            else
                RegistryAccess.Write(v.Hive, v.SubKey, v.Name, v.Stock, v.Kind);
        }
    }
}
