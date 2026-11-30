using System.Diagnostics;
using System.IO;
using Microsoft.Win32;
using WinForge.Core.Common;

namespace WinForge.Core.Startup;

public enum StartupSource
{
    RegistryUser,
    RegistryMachine,
    RegistryMachine32,
    FolderUser,
    FolderCommon,
}

/// <summary>Un programa que arranca con Windows.</summary>
public sealed class StartupEntry
{
    public required string Name { get; init; }
    public required string Command { get; init; }
    public required StartupSource Source { get; init; }
    public required bool Enabled { get; set; }

    /// <summary>Ruta del ejecutable ya resuelta (null si no se pudo determinar).</summary>
    public string? FilePath { get; init; }

    public bool FileExists => FilePath is not null && File.Exists(FilePath);
    public string Publisher { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
}

/// <summary>
/// Programas de inicio de Windows. Activar/desactivar usa la misma clave StartupApproved que el Administrador de tareas:
/// no se borra nada, solo se marca como deshabilitado (y se puede volver a activar).
/// </summary>
public static class StartupManager
{
    private const string RunPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Run32Path = @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run";
    private const string ApprovedBase = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved";

    private static (RegistryHive Hive, string RunKey, string ApprovedKey) Location(StartupSource source) => source switch
    {
        StartupSource.RegistryUser => (RegistryHive.CurrentUser, RunPath, $@"{ApprovedBase}\Run"),
        StartupSource.RegistryMachine => (RegistryHive.LocalMachine, RunPath, $@"{ApprovedBase}\Run"),
        StartupSource.RegistryMachine32 => (RegistryHive.LocalMachine, Run32Path, $@"{ApprovedBase}\Run32"),
        StartupSource.FolderUser => (RegistryHive.CurrentUser, string.Empty, $@"{ApprovedBase}\StartupFolder"),
        _ => (RegistryHive.LocalMachine, string.Empty, $@"{ApprovedBase}\StartupFolder"),
    };

    public static List<StartupEntry> Load()
    {
        var entries = new List<StartupEntry>();

        foreach (var source in new[] { StartupSource.RegistryUser, StartupSource.RegistryMachine, StartupSource.RegistryMachine32 })
        {
            var (hive, runKey, _) = Location(source);
            using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey(runKey, writable: false);
            if (key is null)
                continue;

            foreach (var name in key.GetValueNames())
            {
                if (key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not string command || command.Length == 0)
                    continue;

                entries.Add(Create(name, command, source, ResolveExecutable(command)));
            }
        }

        foreach (var (source, folder) in new[]
                 {
                     (StartupSource.FolderUser, Environment.GetFolderPath(Environment.SpecialFolder.Startup)),
                     (StartupSource.FolderCommon, Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup)),
                 })
        {
            if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
                continue;

            foreach (var file in Directory.EnumerateFiles(folder))
            {
                if (Path.GetFileName(file).Equals("desktop.ini", StringComparison.OrdinalIgnoreCase))
                    continue;

                var target = file.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) ? ResolveShortcut(file) : file;
                entries.Add(Create(Path.GetFileName(file), target ?? file, source, target));
            }
        }

        return entries.OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    private static StartupEntry Create(string name, string command, StartupSource source, string? exe)
    {
        var publisher = string.Empty;
        var description = string.Empty;
        if (exe is not null && File.Exists(exe))
        {
            try
            {
                var info = FileVersionInfo.GetVersionInfo(exe);
                publisher = info.CompanyName ?? string.Empty;
                description = info.FileDescription ?? info.ProductName ?? string.Empty;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Sin metadatos: se muestra solo el nombre.
            }
        }

        return new StartupEntry
        {
            Name = name,
            Command = command,
            Source = source,
            Enabled = ReadEnabled(source, name),
            FilePath = exe,
            Publisher = publisher,
            Description = description,
        };
    }

    // ---------------------------------------------------------------- estado

    private static bool ReadEnabled(StartupSource source, string name)
    {
        var (hive, _, approved) = Location(source);
        if (RegistryAccess.ReadOrNull(hive, approved, name) is not byte[] data || data.Length == 0)
            return true; // sin entrada = habilitado

        // 02 / 06 = habilitado; 03 / 07 = deshabilitado (el bit 0 indica "deshabilitado").
        return (data[0] & 1) == 0;
    }

    public static void SetEnabled(StartupEntry entry, bool enabled)
    {
        var (hive, _, approved) = Location(entry.Source);

        var data = new byte[12];
        data[0] = enabled ? (byte)0x02 : (byte)0x03;
        if (!enabled)
            BitConverter.GetBytes(DateTime.UtcNow.ToFileTimeUtc()).CopyTo(data, 4); // el Administrador de tareas guarda la fecha

        RegistryAccess.Write(hive, approved, entry.Name, data, RegistryValueKind.Binary);
        entry.Enabled = enabled;
    }

    // ----------------------------------------------------- añadir y quitar

    /// <summary>
    /// Añade un programa al inicio del usuario actual (clave Run de HKCU, la misma que usan casi todos los programas; no
    /// necesita permisos de administrador). Devuelve el nombre con el que quedó (si ya existía otro igual se añade un número).
    /// </summary>
    public static string Add(string name, string command)
    {
        var (hive, runKey, approved) = Location(StartupSource.RegistryUser);

        var existing = RegistryAccess.ValueNames(hive, runKey);
        var finalName = name;
        for (var i = 2; existing.Contains(finalName, StringComparer.OrdinalIgnoreCase); i++)
            finalName = $"{name} ({i})";

        RegistryAccess.Write(hive, runKey, finalName, command, RegistryValueKind.String);

        // Marca "habilitado" en el Administrador de tareas por si había una marca de deshabilitado de un nombre igual anterior.
        RegistryAccess.Write(hive, approved, finalName, new byte[12] { 0x02, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, RegistryValueKind.Binary);
        return finalName;
    }

    /// <summary>Quita una entrada de la clave Run del usuario (solo se usa con las que añadió esta app).</summary>
    public static void Remove(StartupEntry entry)
    {
        if (entry.Source != StartupSource.RegistryUser)
            throw new InvalidOperationException("Only entries of the current user can be removed.");

        var (hive, runKey, approved) = Location(entry.Source);
        RegistryAccess.DeleteValue(hive, runKey, entry.Name);
        RegistryAccess.DeleteValue(hive, approved, entry.Name);
    }

    // ------------------------------------------------------------- utilidades

    /// <summary>Extrae la ruta del .exe de una línea de comando: "C:\x y\a.exe" /s  o  C:\x\a.exe -s.</summary>
    public static string? ResolveExecutable(string command)
    {
        var text = Environment.ExpandEnvironmentVariables(command.Trim());
        if (text.Length == 0)
            return null;

        string candidate;
        if (text[0] == '"')
        {
            var end = text.IndexOf('"', 1);
            candidate = end > 1 ? text[1..end] : text[1..];
        }
        else
        {
            var exe = text.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            candidate = exe >= 0 ? text[..(exe + 4)] : text.Split(' ')[0];
        }

        return candidate.Length == 0 ? null : candidate;
    }

    private static string? ResolveShortcut(string lnkPath)
    {
        try
        {
            var type = Type.GetTypeFromProgID("WScript.Shell");
            if (type is null)
                return null;

            dynamic shell = Activator.CreateInstance(type)!;
            dynamic link = shell.CreateShortcut(lnkPath);
            string target = link.TargetPath;
            return string.IsNullOrWhiteSpace(target) ? null : target;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
