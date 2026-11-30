using System.Text.Json;
using WinForge.Core.Common;

namespace WinForge.Core.Tweaks;

/// <summary>
/// Ajustes avanzados de las tarjetas de red físicas orientados a latencia: sin Energy-Efficient Ethernet / Green Ethernet /
/// ahorro de energía, sin control de flujo y sin moderación de interrupciones. Solo se tocan las propiedades que el driver
/// de la tarjeta realmente expone (cada fabricante usa unas distintas), y se guarda el valor original de cada una.
/// </summary>
public sealed class NicAdvancedTweak : TweakBase
{
    private static readonly string[] Keywords =
    {
        "*EEE", "EEE", "AdvancedEEE", "EnableGreenEthernet", "GreenEthernet", "PowerSavingMode", "ULPMode",
        "*FlowControl", "*InterruptModeration",
    };

    private sealed record Property(string Adapter, string Keyword, string Value);

    public NicAdvancedTweak(string id, TweakCategory category, Rating impact, Rating risk, bool requiresReboot)
        : base(id, category, impact, risk, requiresReboot)
    {
    }

    private static string KeywordList => string.Join(",", Keywords.Select(k => $"'{k}'"));

    private static List<Property> ReadAll()
    {
        var script = $$"""
            $keys = @({{KeywordList}})
            $out = @(Get-NetAdapter -Physical -ErrorAction SilentlyContinue | ForEach-Object {
                $n = $_.Name
                Get-NetAdapterAdvancedProperty -Name $n -ErrorAction SilentlyContinue |
                    Where-Object { $keys -contains $_.RegistryKeyword } |
                    ForEach-Object { [pscustomobject]@{ Adapter = $n; Keyword = $_.RegistryKeyword; Value = [string]($_.RegistryValue | Select-Object -First 1) } }
            })
            if ($out.Count -eq 0) { '[]' } else { ConvertTo-Json -InputObject $out -Compress }
            """;

        var result = ProcessRunner.RunPowerShell(script);
        if (!result.Success)
            throw new InvalidOperationException(result.Output);

        var list = new List<Property>();
        using var document = JsonDocument.Parse(result.StdOut.Trim());
        foreach (var item in document.RootElement.EnumerateArray())
        {
            list.Add(new Property(
                item.GetProperty("Adapter").GetString() ?? string.Empty,
                item.GetProperty("Keyword").GetString() ?? string.Empty,
                item.GetProperty("Value").GetString() ?? string.Empty));
        }

        return list;
    }

    private static void Write(IEnumerable<Property> properties)
    {
        foreach (var p in properties)
        {
            var adapter = p.Adapter.Replace("'", "''");
            var script = $"Set-NetAdapterAdvancedProperty -Name '{adapter}' -RegistryKeyword '{p.Keyword}' -RegistryValue '{p.Value}' -NoRestart";
            var result = ProcessRunner.RunPowerShell(script);
            if (!result.Success)
                throw new InvalidOperationException($"{p.Adapter} / {p.Keyword}: {result.Output}");
        }
    }

    public override bool IsActive()
    {
        var all = ReadAll();
        return all.Count > 0 && all.All(p => p.Value == "0");
    }

    public override void Apply()
    {
        var all = ReadAll();
        if (all.Count == 0)
            throw new TweakNotApplicableException("The network adapter drivers do not expose any of the latency-related settings.");

        if (!OriginalStore.Has(Id) && !all.All(p => p.Value == "0"))
            OriginalStore.Set(Id, JsonSerializer.Serialize(all));

        Write(all.Where(p => p.Value != "0").Select(p => p with { Value = "0" }));
    }

    public override void Revert()
    {
        if (OriginalStore.TryGet(Id, out var json))
        {
            var saved = JsonSerializer.Deserialize<List<Property>>(json) ?? new List<Property>();
            Write(saved);
            OriginalStore.Remove(Id);
            return;
        }

        // Sin copia: valores habituales de fábrica (ahorro de energía y control de flujo activados, moderación habilitada).
        Write(ReadAll().Select(p => p with { Value = p.Keyword is "*FlowControl" ? "3" : p.Keyword is "*InterruptModeration" ? "1" : "1" }));
    }
}
