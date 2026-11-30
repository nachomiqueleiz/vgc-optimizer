using System.Collections.ObjectModel;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using WinForge.Services;

namespace WinForge.Core.Common;

public enum LogLevel
{
    Info,
    Warning,
    Error,
}

public sealed record LogEntry(DateTime Time, LogLevel Level, string Message)
{
    public string Display => $"{Time:yyyy-MM-dd HH:mm:ss}  [{Level.ToString().ToUpperInvariant()}]  {Message}";
}

/// <summary>Registro de cambios: se muestra en Ajustes y se persiste en %AppData%\VGC Optimizer\changes.log.</summary>
public static class ChangeLog
{
    private const int MaxLoadedEntries = 300;
    private static readonly object FileGate = new();

    private static string FilePath => Path.Combine(SettingsService.DataDirectory, "changes.log");

    /// <summary>Colección enlazada a la UI; solo se modifica desde el hilo de interfaz.</summary>
    public static ObservableCollection<LogEntry> Entries { get; } = new();

    public static void Info(string message) => Add(LogLevel.Info, message);
    public static void Warning(string message) => Add(LogLevel.Warning, message);
    public static void Error(string message) => Add(LogLevel.Error, message);

    public static void Add(LogLevel level, string message)
    {
        var entry = new LogEntry(DateTime.Now, level, message);
        Append(entry);

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
            return;

        if (dispatcher.CheckAccess())
            AddToCollection(entry);
        else
            dispatcher.InvokeAsync(() => AddToCollection(entry));
    }

    /// <summary>Carga las últimas entradas del archivo. Llamar una vez al arrancar (hilo de UI).</summary>
    public static void Load()
    {
        try
        {
            if (!File.Exists(FilePath))
                return;

            var pattern = new Regex(@"^(?<t>\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}) \[(?<l>\w+)\] (?<m>.*)$");
            foreach (var line in File.ReadLines(FilePath).TakeLast(MaxLoadedEntries))
            {
                var match = pattern.Match(line);
                if (!match.Success || !DateTime.TryParse(match.Groups["t"].Value, out var time))
                    continue;

                var level = Enum.TryParse<LogLevel>(match.Groups["l"].Value, ignoreCase: true, out var parsed) ? parsed : LogLevel.Info;
                Entries.Insert(0, new LogEntry(time, level, match.Groups["m"].Value));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Sin registro previo: no es crítico.
        }
    }

    public static void Clear()
    {
        lock (FileGate)
        {
            try
            {
                if (File.Exists(FilePath))
                    File.Delete(FilePath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        Entries.Clear();
    }

    private static void AddToCollection(LogEntry entry)
    {
        Entries.Insert(0, entry);
        while (Entries.Count > MaxLoadedEntries * 2)
            Entries.RemoveAt(Entries.Count - 1);
    }

    private static void Append(LogEntry entry)
    {
        lock (FileGate)
        {
            try
            {
                Directory.CreateDirectory(SettingsService.DataDirectory);
                var singleLine = entry.Message.ReplaceLineEndings(" ");
                File.AppendAllText(FilePath,
                    $"{entry.Time:yyyy-MM-dd HH:mm:ss} [{entry.Level.ToString().ToUpperInvariant()}] {singleLine}{Environment.NewLine}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // El log nunca debe romper una optimización.
            }
        }
    }
}
