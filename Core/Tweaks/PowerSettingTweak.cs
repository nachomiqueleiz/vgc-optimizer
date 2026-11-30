using System.Text.RegularExpressions;
using WinForge.Core.Common;

namespace WinForge.Core.Tweaks;

/// <summary>
/// Cambia un ajuste avanzado del plan de energía ACTIVO (powercfg, con enchufe y con batería). Antes de tocar nada guarda los dos
/// valores originales, y «Revertir» los devuelve tal cual estaban.
/// </summary>
public sealed class PowerSettingTweak : TweakBase
{
    private static readonly Regex Hex = new(@"0x[0-9a-fA-F]{8}", RegexOptions.Compiled);

    private readonly string _subgroup;
    private readonly string _setting;
    private readonly uint _tweakValue;
    private readonly uint _stockValue;

    public PowerSettingTweak(string id, TweakCategory category, Rating impact, Rating risk, bool requiresReboot,
        string subgroup, string setting, uint tweakValue, uint stockValue)
        : base(id, category, impact, risk, requiresReboot)
    {
        _subgroup = subgroup;
        _setting = setting;
        _tweakValue = tweakValue;
        _stockValue = stockValue;
    }

    /// <summary>
    /// Valores actuales (con enchufe, con batería) del plan activo: son los dos últimos números hexadecimales de la consulta.
    /// Se usa «/qh» porque «/query» no muestra los ajustes ocultos (como CPMINCORES).
    /// </summary>
    private (uint Ac, uint Dc) Read()
    {
        var result = ProcessRunner.Run(ProcessRunner.System32("powercfg.exe"), new[] { "/qh", "SCHEME_CURRENT", _subgroup, _setting }, 20000);
        if (!result.Success)
            throw new TweakNotApplicableException($"powercfg: {result.Output}");

        var values = Hex.Matches(result.StdOut).Select(m => Convert.ToUInt32(m.Value, 16)).ToList();
        if (values.Count < 2)
            throw new TweakNotApplicableException("This power setting is not available on this PC.");

        return (values[^2], values[^1]);
    }

    private void Write(uint ac, uint dc)
    {
        Run("/setacvalueindex", ac);
        Run("/setdcvalueindex", dc);

        // Sin esto el plan activo no recarga el valor hasta que se vuelva a elegir.
        var active = ProcessRunner.Run(ProcessRunner.System32("powercfg.exe"), new[] { "/setactive", "SCHEME_CURRENT" }, 20000);
        if (!active.Success)
            throw new InvalidOperationException($"powercfg /setactive: {active.Output}");
    }

    private void Run(string verb, uint value)
    {
        var result = ProcessRunner.Run(ProcessRunner.System32("powercfg.exe"),
            new[] { verb, "SCHEME_CURRENT", _subgroup, _setting, value.ToString() }, 20000);
        if (!result.Success)
            throw new InvalidOperationException($"powercfg {verb}: {result.Output}");
    }

    public override bool IsActive()
    {
        try
        {
            var (ac, dc) = Read();
            return ac == _tweakValue && dc == _tweakValue;
        }
        catch (TweakNotApplicableException)
        {
            return false;
        }
    }

    public override void Apply()
    {
        var (ac, dc) = Read();
        if (!OriginalStore.Has(Id) && !(ac == _tweakValue && dc == _tweakValue))
            OriginalStore.Set(Id, $"{ac}|{dc}");

        Write(_tweakValue, _tweakValue);
    }

    public override void Revert()
    {
        var ac = _stockValue;
        var dc = _stockValue;
        if (OriginalStore.TryGet(Id, out var saved))
        {
            var parts = saved.Split('|');
            if (parts.Length == 2 && uint.TryParse(parts[0], out var a) && uint.TryParse(parts[1], out var d))
            {
                ac = a;
                dc = d;
            }
        }

        Write(ac, dc);
        OriginalStore.Remove(Id);
    }
}
