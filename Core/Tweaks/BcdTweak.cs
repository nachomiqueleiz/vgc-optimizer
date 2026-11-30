using System.Text.RegularExpressions;
using WinForge.Core.Common;

namespace WinForge.Core.Tweaks;

/// <summary>Acceso a bcdedit. La clave del elemento no se traduce, pero los valores sí ("Yes" / "Sí").</summary>
internal static class Bcd
{
    public static string? Read(string element)
    {
        var result = ProcessRunner.RunTool("bcdedit.exe", "/enum", "{current}");
        if (!result.Success)
            throw new InvalidOperationException($"bcdedit /enum failed: {result.Output}");

        foreach (var line in result.StdOut.Split('\n'))
        {
            var match = Regex.Match(line.TrimEnd('\r'), @"^\s*(\S+)\s+(.+?)\s*$");
            if (match.Success && string.Equals(match.Groups[1].Value, element, StringComparison.OrdinalIgnoreCase))
                return match.Groups[2].Value;
        }

        return null;
    }

    public static void Write(string element, string? value)
    {
        if (value is null)
        {
            // /deletevalue falla si el elemento no existe: nada que borrar.
            if (Read(element) is null)
                return;

            Check(ProcessRunner.RunTool("bcdedit.exe", "/deletevalue", element), $"bcdedit /deletevalue {element}");
            return;
        }

        Check(ProcessRunner.RunTool("bcdedit.exe", "/set", element, value), $"bcdedit /set {element} {value}");
    }

    /// <summary>Unifica "Yes/Sí/True" → "yes" y "No/False" → "no" para comparar sin depender del idioma de Windows.</summary>
    public static string Normalize(string value)
    {
        var v = value.Trim().ToLowerInvariant();
        return v switch
        {
            "yes" or "sí" or "si" or "true" or "on" => "yes",
            "no" or "false" or "off" => "no",
            _ => v,
        };
    }

    /// <summary>"Elemento ausente" y "No" son equivalentes: todos los elementos booleanos de este programa son opt-in.</summary>
    public static bool Same(string? a, string? b) => Canonical(a) == Canonical(b);

    private static string Canonical(string? value)
    {
        if (value is null)
            return string.Empty;

        var normalized = Normalize(value);
        return normalized == "no" ? string.Empty : normalized;
    }

    private static void Check(ProcessResult result, string what)
    {
        if (!result.Success)
            throw new InvalidOperationException($"{what}: {result.Output}");
    }
}

/// <summary>Tweak sobre un elemento del almacén BCD (bcdedit /set o /deletevalue).</summary>
public sealed class BcdTweak : TweakBase
{
    private const string AbsentMarker = "<absent>";

    private readonly string _element;
    private readonly string? _tweakValue;
    private readonly string? _stockValue;

    /// <param name="tweakValue">Valor optimizado; null = el tweak CONSISTE en eliminar el elemento.</param>
    /// <param name="stockValue">Valor de fábrica; null = el elemento no existe por defecto.</param>
    public BcdTweak(string id, TweakCategory category, Rating impact, Rating risk, bool requiresReboot,
        string element, string? tweakValue, string? stockValue = null)
        : base(id, category, impact, risk, requiresReboot)
    {
        _element = element;
        _tweakValue = tweakValue;
        _stockValue = stockValue;
    }

    public override bool IsActive() => Bcd.Same(Bcd.Read(_element), _tweakValue);

    public override void Apply()
    {
        var current = Bcd.Read(_element);

        if (!OriginalStore.Has(Id) && !Bcd.Same(current, _tweakValue))
            OriginalStore.Set(Id, current is null ? AbsentMarker : Bcd.Normalize(current));

        Bcd.Write(_element, _tweakValue);
    }

    public override void Revert()
    {
        var target = _stockValue;
        if (OriginalStore.TryGet(Id, out var saved))
            target = saved == AbsentMarker ? null : saved;

        Bcd.Write(_element, target);
        OriginalStore.Remove(Id);
    }
}
