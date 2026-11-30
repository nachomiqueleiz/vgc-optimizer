using WinForge.Core.Common;

namespace WinForge.Core.Tweaks;

/// <summary>
/// Deshabilita el dispositivo HPET (ACPI\PNP0103) del Administrador de dispositivos. Con el HPET fuera de juego
/// Windows usa el TSC del procesador (mucho menor coste de lectura que el HPET). Se localiza por Hardware ID,
/// no por nombre, para que funcione en cualquier idioma de Windows.
/// </summary>
public sealed class HpetDeviceTweak : TweakBase
{
    private const string Finder =
        "Get-PnpDevice -PresentOnly | Where-Object { $_.HardwareID -contains 'ACPI\\PNP0103' }";

    public HpetDeviceTweak(string id, TweakCategory category, Rating impact, Rating risk, bool requiresReboot)
        : base(id, category, impact, risk, requiresReboot)
    {
    }

    /// <summary>Instancias HPET con su estado: (InstanceId, deshabilitado).</summary>
    private static List<(string InstanceId, bool Disabled)> Query()
    {
        var script = $"{Finder} | ForEach-Object {{ $_.InstanceId + '|' + $_.Problem }}";
        var result = ProcessRunner.RunPowerShell(script);
        if (!result.Success)
            throw new InvalidOperationException($"PowerShell: {result.Output}");

        var devices = new List<(string, bool)>();
        foreach (var line in result.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Trim().Split('|');
            if (parts[0].Length == 0)
                continue;

            devices.Add((parts[0], parts.Length > 1 && parts[1].Contains("DISABLED", StringComparison.OrdinalIgnoreCase)));
        }

        return devices;
    }

    public override bool IsActive()
    {
        var devices = Query();
        return devices.Count > 0 && devices.All(d => d.Disabled);
    }

    public override void Apply()
    {
        if (Query().Count == 0)
            throw new TweakNotApplicableException("No HPET device (ACPI\\PNP0103) found on this system.");

        Run("Disable-PnpDevice -Confirm:$false");
    }

    public override void Revert()
    {
        if (Query().Count == 0)
            return;

        Run("Enable-PnpDevice -Confirm:$false");
    }

    private static void Run(string cmdlet)
    {
        var result = ProcessRunner.RunPowerShell($"{Finder} | ForEach-Object {{ {cmdlet} -InstanceId $_.InstanceId }}");
        if (!result.Success)
            throw new InvalidOperationException($"PowerShell: {result.Output}");
    }
}
