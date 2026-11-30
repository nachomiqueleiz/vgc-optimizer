using WinForge.Core.Common;

namespace WinForge.Core.Tweaks;

/// <summary>Atajos para ejecutar herramientas del sistema desde los tweaks personalizados.</summary>
internal static class Shell
{
    /// <summary>Ejecuta un script de PowerShell y devuelve su salida; lanza excepción si falla.</summary>
    public static string Ps(string script)
    {
        var result = ProcessRunner.RunPowerShell(script);
        if (!result.Success)
            throw new InvalidOperationException($"PowerShell: {result.Output}");

        return result.StdOut.Trim();
    }

    public static void Tool(string exeInSystem32, int timeoutMs, params string[] args)
    {
        var result = ProcessRunner.Run(ProcessRunner.System32(exeInSystem32), args, timeoutMs);
        if (!result.Success)
            throw new InvalidOperationException($"{exeInSystem32} {string.Join(' ', args)}: {result.Output}");
    }
}

/// <summary>Tweak definido por tres funciones: leer el estado, aplicar y revertir (para casos que no son solo registro).</summary>
public sealed class DelegateTweak : TweakBase
{
    private readonly Func<bool> _isActive;
    private readonly Action _apply;
    private readonly Action _revert;

    public DelegateTweak(string id, TweakCategory category, Rating impact, Rating risk, bool requiresReboot,
        Func<bool> isActive, Action apply, Action revert)
        : base(id, category, impact, risk, requiresReboot)
    {
        _isActive = isActive;
        _apply = apply;
        _revert = revert;
    }

    public override bool IsActive() => _isActive();

    public override void Apply() => _apply();

    public override void Revert() => _revert();
}
