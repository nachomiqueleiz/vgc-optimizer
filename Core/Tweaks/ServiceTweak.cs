using Microsoft.Win32;
using WinForge.Core.Common;

namespace WinForge.Core.Tweaks;

/// <summary>Un servicio y su tipo de inicio de fábrica (0 boot, 1 system, 2 auto, 3 manual, 4 deshabilitado).</summary>
public sealed record ServiceSpec(string Name, int StockStart, bool StockDelayed = false);

internal static class Scm
{
    private const string ServicesRoot = @"SYSTEM\CurrentControlSet\Services";

    public static bool TryRead(string service, out int start, out bool delayed)
    {
        start = 0;
        delayed = false;

        var path = $@"{ServicesRoot}\{service}";
        if (!RegistryAccess.TryRead(RegistryHive.LocalMachine, path, "Start", out var raw, out _) || raw is not int s)
            return false;

        start = s;
        delayed = RegistryAccess.ReadOrNull(RegistryHive.LocalMachine, path, "DelayedAutostart") is int d && d == 1;
        return true;
    }

    /// <summary>sc config actualiza el SCM en caliente (editar el registro directamente solo surte efecto tras reiniciar).</summary>
    public static void SetStart(string service, int start, bool delayed)
    {
        var mode = start switch
        {
            0 => "boot",
            1 => "system",
            2 => delayed ? "delayed-auto" : "auto",
            3 => "demand",
            _ => "disabled",
        };

        var result = ProcessRunner.RunTool("sc.exe", "config", service, "start=", mode);
        if (!result.Success)
            throw new InvalidOperationException($"sc config {service} start= {mode}: {result.Output}");
    }

    public static void StopBestEffort(string service) =>
        ProcessRunner.Run(ProcessRunner.System32("sc.exe"), new[] { "stop", service }, 15000);

    public static void StartBestEffort(string service) =>
        ProcessRunner.Run(ProcessRunner.System32("sc.exe"), new[] { "start", service }, 15000);
}

/// <summary>Deshabilita uno o varios servicios de Windows (y los detiene al momento).</summary>
public sealed class ServiceTweak : TweakBase
{
    private readonly ServiceSpec[] _services;

    public ServiceTweak(string id, TweakCategory category, Rating impact, Rating risk, bool requiresReboot,
        params ServiceSpec[] services)
        : base(id, category, impact, risk, requiresReboot)
    {
        _services = services;
    }

    public override bool IsActive()
    {
        foreach (var spec in _services)
        {
            if (!Scm.TryRead(spec.Name, out var start, out _))
                continue; // el servicio no existe en esta edición de Windows

            if (start != 4)
                return false;
        }

        // Si ninguno de los servicios existe no hay nada que optimizar: se considera aplicado.
        return true;
    }

    public override void Apply()
    {
        var existing = new List<(ServiceSpec Spec, int Start, bool Delayed)>();
        foreach (var spec in _services)
        {
            if (Scm.TryRead(spec.Name, out var start, out var delayed))
                existing.Add((spec, start, delayed));
        }

        if (existing.Count == 0)
            throw new TweakNotApplicableException("None of the target services exist on this system.");

        if (!OriginalStore.Has(Id) && !IsActive())
        {
            OriginalStore.Set(Id, string.Join(";",
                existing.Select(e => $"{e.Spec.Name}|{e.Start}|{(e.Delayed ? 1 : 0)}")));
        }

        var errors = new List<string>();
        foreach (var (spec, _, _) in existing)
        {
            try
            {
                Scm.SetStart(spec.Name, 4, false);
                Scm.StopBestEffort(spec.Name);
            }
            catch (Exception ex)
            {
                errors.Add(ex.Message);
            }
        }

        if (errors.Count > 0)
            throw new InvalidOperationException(string.Join(" | ", errors));
    }

    public override void Revert()
    {
        var saved = new Dictionary<string, (int Start, bool Delayed)>(StringComparer.OrdinalIgnoreCase);
        if (OriginalStore.TryGet(Id, out var raw))
        {
            foreach (var entry in raw.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = entry.Split('|');
                if (parts.Length == 3 && int.TryParse(parts[1], out var start))
                    saved[parts[0]] = (start, parts[2] == "1");
            }
        }

        var errors = new List<string>();
        foreach (var spec in _services)
        {
            if (!Scm.TryRead(spec.Name, out _, out _))
                continue;

            var (start, delayed) = saved.TryGetValue(spec.Name, out var original)
                ? original
                : (spec.StockStart, spec.StockDelayed);

            try
            {
                Scm.SetStart(spec.Name, start, delayed);
                if (start == 2)
                    Scm.StartBestEffort(spec.Name);
            }
            catch (Exception ex)
            {
                errors.Add(ex.Message);
            }
        }

        OriginalStore.Remove(Id);

        if (errors.Count > 0)
            throw new InvalidOperationException(string.Join(" | ", errors));
    }
}
