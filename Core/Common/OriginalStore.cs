using System.IO;
using System.Text.Json;
using WinForge.Services;

namespace WinForge.Core.Common;

/// <summary>
/// Guarda, por tweak, el estado ORIGINAL previo a que WinForge lo tocara (%AppData%\VGC Optimizer\originals.json).
/// Revertir restaura exactamente ese estado; si no hay copia se usan los valores de fábrica del tweak.
/// </summary>
public static class OriginalStore
{
    private static readonly object Gate = new();
    private static Dictionary<string, string>? _data;

    private static string FilePath => Path.Combine(SettingsService.DataDirectory, "originals.json");

    private static Dictionary<string, string> Data => _data ??= Load();

    public static bool Has(string tweakId)
    {
        lock (Gate)
            return Data.ContainsKey(tweakId);
    }

    public static bool TryGet(string tweakId, out string value)
    {
        lock (Gate)
        {
            if (Data.TryGetValue(tweakId, out var found))
            {
                value = found;
                return true;
            }
        }

        value = string.Empty;
        return false;
    }

    public static void Set(string tweakId, string value)
    {
        lock (Gate)
        {
            Data[tweakId] = value;
            Save();
        }
    }

    public static void Remove(string tweakId)
    {
        lock (Gate)
        {
            if (Data.Remove(tweakId))
                Save();
        }
    }

    public static IReadOnlyCollection<string> Ids
    {
        get
        {
            lock (Gate)
                return Data.Keys.ToArray();
        }
    }

    private static Dictionary<string, string> Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var loaded = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(FilePath));
                if (loaded is not null)
                    return new Dictionary<string, string>(loaded, StringComparer.Ordinal);
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // Copia ilegible: se empieza vacía (los tweaks revertirán a valores de fábrica).
        }

        return new Dictionary<string, string>(StringComparer.Ordinal);
    }

    private static void Save()
    {
        Directory.CreateDirectory(SettingsService.DataDirectory);
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(Data, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, FilePath, overwrite: true);
    }
}
