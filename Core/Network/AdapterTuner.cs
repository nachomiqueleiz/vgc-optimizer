using System.IO;
using System.Text.Json;
using WinForge.Core.Common;
using WinForge.Services;

namespace WinForge.Core.Network;

/// <summary>Un adaptador de red físico.</summary>
public sealed record NetAdapterInfo(string Name, string Description, string Status, string LinkSpeed, string InterfaceGuid)
{
    public bool IsUp => Status.Equals("Up", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Un parámetro avanzado del controlador del adaptador, tal y como lo informa Windows (nombre y valores en el idioma del sistema).</summary>
/// <param name="Keyword">Nombre interno del parámetro (no cambia con el idioma): *InterruptModeration, *EEE…</param>
/// <param name="RegistryValue">Valor actual en bruto (0, 1, 3…).</param>
/// <param name="ValidDisplay">Textos de los valores posibles; vacío si el parámetro es libre (un número, p. ej. búferes).</param>
/// <param name="ValidRegistry">Valores en bruto equivalentes a <paramref name="ValidDisplay"/>.</param>
public sealed record AdapterProperty(string Keyword, string DisplayName, string DisplayValue, string RegistryValue, IReadOnlyList<string> ValidDisplay, IReadOnlyList<string> ValidRegistry)
{
    public bool HasChoices => ValidRegistry.Count > 0 && ValidRegistry.Count == ValidDisplay.Count;
}

/// <summary>Una mejora recomendada para jugar (menos latencia y jitter): qué parámetro, a qué valor y por qué.</summary>
public sealed record AdapterTweak(string Keyword, string RecommendedRegistry, string WhyKey, bool Optional);

/// <summary>
/// Optimiza un adaptador de red cambiando parámetros reales de su controlador (los mismos de «Propiedades del adaptador → Configurar → Opciones avanzadas»).
/// Antes de tocar nada guarda el valor original de cada parámetro y puede devolverlo.
/// </summary>
public static class AdapterTuner
{
    /// <summary>
    /// Parámetros que, desactivados, bajan la latencia y la variación del ping en juegos. Solo se proponen los que el controlador
    /// del adaptador realmente tiene. «Optional» = discutible según el equipo: se muestra, pero desmarcado.
    /// </summary>
    public static readonly IReadOnlyList<AdapterTweak> GamingTweaks = new AdapterTweak[]
    {
        new("*InterruptModeration", "0", "Net.Adp.Why.Interrupts", false),
        new("*EEE", "0", "Net.Adp.Why.Power", false),
        new("AdvancedEEE", "0", "Net.Adp.Why.Power", false),
        new("EEELinkAdvertisement", "0", "Net.Adp.Why.Power", false),
        new("EnableGreenEthernet", "0", "Net.Adp.Why.Power", false),
        new("GreenEthernet", "0", "Net.Adp.Why.Power", false),
        new("PowerSavingMode", "0", "Net.Adp.Why.Power", false),
        new("ULPMode", "0", "Net.Adp.Why.Power", false),
        new("GigaLite", "0", "Net.Adp.Why.Power", false),
        new("AutoDisableGigabit", "0", "Net.Adp.Why.AutoGiga", false),
        new("*FlowControl", "0", "Net.Adp.Why.FlowControl", false),
        new("*LsoV2IPv4", "0", "Net.Adp.Why.Lso", true),
        new("*LsoV2IPv6", "0", "Net.Adp.Why.Lso", true),
    };

    /// <summary>Parámetros que no se muestran para editar: cambiarlos puede dejar el equipo sin red o con una dirección repetida.</summary>
    private static readonly HashSet<string> Hidden = new(StringComparer.OrdinalIgnoreCase) { "NetworkAddress", "RegVlanid", "VlanID", "*VlanID" };

    private static string Quote(string value) => "'" + value.Replace("'", "''") + "'";

    // ------------------------------------------------------------------ lectura

    public static List<NetAdapterInfo> ListAdapters()
    {
        const string script = """
            $items = @(Get-NetAdapter -Physical -ErrorAction SilentlyContinue | ForEach-Object {
                [pscustomobject]@{ Name = [string]$_.Name; Description = [string]$_.InterfaceDescription; Status = [string]$_.Status; Speed = [string]$_.LinkSpeed; Guid = [string]$_.InterfaceGuid }
            })
            if ($items.Count -eq 0) { '[]' } else { ConvertTo-Json -InputObject $items -Compress }
            """;

        var adapters = new List<NetAdapterInfo>();
        using var document = JsonDocument.Parse(RunPs(script));
        foreach (var item in document.RootElement.EnumerateArray())
        {
            adapters.Add(new NetAdapterInfo(Text(item, "Name"), Text(item, "Description"), Text(item, "Status"), Text(item, "Speed"), Text(item, "Guid")));
        }

        return adapters.OrderByDescending(a => a.IsUp).ThenBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    public static List<AdapterProperty> ReadProperties(string adapterName)
    {
        var script = $$"""
            $items = @(Get-NetAdapterAdvancedProperty -Name {{Quote(adapterName)}} -ErrorAction Stop | ForEach-Object {
                [pscustomobject]@{
                    Keyword = [string]$_.RegistryKeyword
                    Name = [string]$_.DisplayName
                    Value = [string]$_.DisplayValue
                    Reg = (@($_.RegistryValue) -join ',')
                    ValidNames = @($_.ValidDisplayValues | ForEach-Object { [string]$_ })
                    ValidRegs = @($_.ValidRegistryValues | ForEach-Object { [string]$_ })
                }
            })
            if ($items.Count -eq 0) { '[]' } else { ConvertTo-Json -InputObject $items -Compress -Depth 4 }
            """;

        var properties = new List<AdapterProperty>();
        using var document = JsonDocument.Parse(RunPs(script));
        foreach (var item in document.RootElement.EnumerateArray())
        {
            var keyword = Text(item, "Keyword");
            if (keyword.Length == 0 || Hidden.Contains(keyword))
                continue;

            properties.Add(new AdapterProperty(keyword, Text(item, "Name"), Text(item, "Value"), Text(item, "Reg"),
                Strings(item, "ValidNames"), Strings(item, "ValidRegs")));
        }

        return properties;
    }

    // ------------------------------------------------------------------ cambios

    /// <summary>
    /// Cambia uno o varios parámetros y reinicia el adaptador UNA vez al final (se pierde la conexión unos segundos).
    /// Guarda antes el valor original de cada uno (solo la primera vez). Devuelve los que se cambiaron.
    /// </summary>
    public static void Apply(NetAdapterInfo adapter, IReadOnlyList<AdapterProperty> current, IReadOnlyDictionary<string, string> changes)
    {
        if (changes.Count == 0)
            return;

        var originals = LoadOriginals();
        if (!originals.TryGetValue(adapter.InterfaceGuid, out var saved))
            originals[adapter.InterfaceGuid] = saved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (keyword, _) in changes)
        {
            var before = current.FirstOrDefault(p => p.Keyword.Equals(keyword, StringComparison.OrdinalIgnoreCase));
            if (before is not null && !saved.ContainsKey(keyword))
                saved[keyword] = before.RegistryValue;
        }

        SaveOriginals(originals);

        var lines = changes.Select(change =>
            $"Set-NetAdapterAdvancedProperty -Name {Quote(adapter.Name)} -RegistryKeyword {Quote(change.Key)} -RegistryValue {Quote(change.Value)} -NoRestart -ErrorAction Stop");
        RunPs(string.Join("\n", lines) + $"\nRestart-NetAdapter -Name {Quote(adapter.Name)} -ErrorAction Stop");
    }

    public static bool HasOriginals(NetAdapterInfo adapter) =>
        LoadOriginals().TryGetValue(adapter.InterfaceGuid, out var saved) && saved.Count > 0;

    public static IReadOnlyDictionary<string, string> Originals(NetAdapterInfo adapter) =>
        LoadOriginals().TryGetValue(adapter.InterfaceGuid, out var saved) ? saved : new Dictionary<string, string>();

    /// <summary>Devuelve todos los parámetros que se cambiaron en este adaptador a su valor original y olvida la copia.</summary>
    public static int Restore(NetAdapterInfo adapter)
    {
        var originals = LoadOriginals();
        if (!originals.TryGetValue(adapter.InterfaceGuid, out var saved) || saved.Count == 0)
            return 0;

        var lines = saved.Select(pair =>
            $"Set-NetAdapterAdvancedProperty -Name {Quote(adapter.Name)} -RegistryKeyword {Quote(pair.Key)} -RegistryValue {Quote(pair.Value)} -NoRestart -ErrorAction Stop");
        RunPs(string.Join("\n", lines) + $"\nRestart-NetAdapter -Name {Quote(adapter.Name)} -ErrorAction Stop");

        var count = saved.Count;
        originals.Remove(adapter.InterfaceGuid);
        SaveOriginals(originals);
        return count;
    }

    // ------------------------------------------------------------------ copia de los valores originales

    private static string OriginalsPath => Path.Combine(SettingsService.DataDirectory, "adapter-originals.json");

    private static Dictionary<string, Dictionary<string, string>> LoadOriginals()
    {
        try
        {
            if (File.Exists(OriginalsPath))
                return JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string>>>(File.ReadAllText(OriginalsPath))
                       ?? new Dictionary<string, Dictionary<string, string>>();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // Copia ilegible: se empieza de cero (no se pierde nada del adaptador, solo el "volver atrás").
        }

        return new Dictionary<string, Dictionary<string, string>>();
    }

    private static void SaveOriginals(Dictionary<string, Dictionary<string, string>> originals)
    {
        Directory.CreateDirectory(SettingsService.DataDirectory);
        File.WriteAllText(OriginalsPath, JsonSerializer.Serialize(originals, new JsonSerializerOptions { WriteIndented = true }));
    }

    // ------------------------------------------------------------------ utilidades

    private static string RunPs(string script)
    {
        var result = ProcessRunner.RunPowerShell(script);
        if (!result.Success)
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(result.Output) ? "PowerShell error" : result.Output);

        return result.StdOut.Trim();
    }

    private static string Text(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? value.ToString() : string.Empty;

    private static string[] Strings(JsonElement item, string name)
    {
        if (!item.TryGetProperty(name, out var value))
            return Array.Empty<string>();

        return value.ValueKind switch
        {
            JsonValueKind.Array => value.EnumerateArray().Select(v => v.ToString()).ToArray(),
            JsonValueKind.String => new[] { value.GetString() ?? string.Empty },
            _ => Array.Empty<string>(),
        };
    }
}
