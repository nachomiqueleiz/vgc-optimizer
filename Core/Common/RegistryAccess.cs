using System.Globalization;
using Microsoft.Win32;

namespace WinForge.Core.Common;

/// <summary>
/// Un valor de registro que un tweak establece. <see cref="Stock"/> es el valor de fábrica de Windows
/// (null = el valor no existe por defecto, así que revertir lo elimina).
/// </summary>
public sealed class RegValue
{
    public RegistryHive Hive { get; }
    public string SubKey { get; }
    public string Name { get; }
    public object Value { get; }
    public object? Stock { get; }
    public RegistryValueKind Kind { get; }

    public RegValue(RegistryHive hive, string subKey, string name, object value, object? stock, RegistryValueKind kind)
    {
        Hive = hive;
        SubKey = subKey;
        Name = name;
        Kind = kind;
        Value = RegistryAccess.Normalize(value);
        Stock = stock is null ? null : RegistryAccess.Normalize(stock);
    }

    /// <summary>DWORD en HKEY_LOCAL_MACHINE.</summary>
    public static RegValue Lm(string subKey, string name, uint value, uint? stock = null) =>
        new(RegistryHive.LocalMachine, subKey, name, value, stock, RegistryValueKind.DWord);

    /// <summary>DWORD en HKEY_CURRENT_USER.</summary>
    public static RegValue Cu(string subKey, string name, uint value, uint? stock = null) =>
        new(RegistryHive.CurrentUser, subKey, name, value, stock, RegistryValueKind.DWord);

    /// <summary>REG_SZ en HKEY_CURRENT_USER.</summary>
    public static RegValue CuString(string subKey, string name, string value, string? stock = null) =>
        new(RegistryHive.CurrentUser, subKey, name, value, stock, RegistryValueKind.String);

    /// <summary>REG_SZ en HKEY_LOCAL_MACHINE.</summary>
    public static RegValue LmString(string subKey, string name, string value, string? stock = null) =>
        new(RegistryHive.LocalMachine, subKey, name, value, stock, RegistryValueKind.String);
}

/// <summary>Estado original de un valor de registro, serializable a JSON para poder revertir con exactitud.</summary>
public sealed class RegOriginal
{
    public string Hive { get; set; } = string.Empty;
    public string SubKey { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public bool Existed { get; set; }
    public string Kind { get; set; } = nameof(RegistryValueKind.DWord);
    public string Data { get; set; } = string.Empty;
}

/// <summary>Acceso al registro de 64 bits (la app es x64) con helpers para capturar y restaurar valores.</summary>
public static class RegistryAccess
{
    private static RegistryKey Base(RegistryHive hive) => RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);

    public static object Normalize(object value) => value switch
    {
        uint u => unchecked((int)u),
        ulong ul => unchecked((long)ul),
        _ => value,
    };

    public static bool ValuesEqual(object? a, object? b)
    {
        if (a is null || b is null)
            return a is null && b is null;

        a = Normalize(a);
        b = Normalize(b);

        if (a is string sa && b is string sb)
            return string.Equals(sa, sb, StringComparison.OrdinalIgnoreCase);

        if (a is int ia && b is int ib) return ia == ib;
        if (a is long la && b is long lb) return la == lb;

        return a.Equals(b);
    }

    public static bool TryRead(RegistryHive hive, string subKey, string name, out object? value, out RegistryValueKind kind)
    {
        value = null;
        kind = RegistryValueKind.Unknown;

        using var baseKey = Base(hive);
        using var key = baseKey.OpenSubKey(subKey, writable: false);
        if (key is null)
            return false;

        value = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        if (value is null)
            return false;

        kind = key.GetValueKind(name);
        return true;
    }

    public static object? ReadOrNull(RegistryHive hive, string subKey, string name) =>
        TryRead(hive, subKey, name, out var value, out _) ? value : null;

    public static void Write(RegistryHive hive, string subKey, string name, object value, RegistryValueKind kind)
    {
        using var baseKey = Base(hive);
        using var key = baseKey.CreateSubKey(subKey, writable: true)
                        ?? throw new InvalidOperationException($"Cannot open or create registry key {subKey}");
        key.SetValue(name, value, kind);
    }

    public static void DeleteValue(RegistryHive hive, string subKey, string name)
    {
        using var baseKey = Base(hive);
        using var key = baseKey.OpenSubKey(subKey, writable: true);
        key?.DeleteValue(name, throwOnMissingValue: false);
    }

    public static string[] ValueNames(RegistryHive hive, string subKey)
    {
        using var baseKey = Base(hive);
        using var key = baseKey.OpenSubKey(subKey, writable: false);
        return key?.GetValueNames() ?? Array.Empty<string>();
    }

    public static string[] SubKeyNames(RegistryHive hive, string subKey)
    {
        using var baseKey = Base(hive);
        using var key = baseKey.OpenSubKey(subKey, writable: false);
        return key?.GetSubKeyNames() ?? Array.Empty<string>();
    }

    // ---------------------------------------------------- captura / restauración

    public static RegOriginal Capture(RegValue value) => Capture(value.Hive, value.SubKey, value.Name);

    public static RegOriginal Capture(RegistryHive hive, string subKey, string name)
    {
        var original = new RegOriginal { Hive = hive.ToString(), SubKey = subKey, Name = name };

        if (TryRead(hive, subKey, name, out var value, out var kind) && value is not null)
        {
            original.Existed = true;
            original.Kind = kind.ToString();
            original.Data = Encode(value, kind);
        }

        return original;
    }

    public static void Restore(RegOriginal original)
    {
        var hive = Enum.Parse<RegistryHive>(original.Hive);

        if (!original.Existed)
        {
            DeleteValue(hive, original.SubKey, original.Name);
            return;
        }

        var kind = Enum.Parse<RegistryValueKind>(original.Kind);
        Write(hive, original.SubKey, original.Name, Decode(original.Data, kind), kind);
    }

    private static string Encode(object value, RegistryValueKind kind) => kind switch
    {
        RegistryValueKind.DWord => Convert.ToInt32(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture),
        RegistryValueKind.QWord => Convert.ToInt64(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture),
        RegistryValueKind.Binary => Convert.ToBase64String((byte[])value),
        RegistryValueKind.MultiString => string.Join("\n", (string[])value),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty,
    };

    private static object Decode(string data, RegistryValueKind kind) => kind switch
    {
        RegistryValueKind.DWord => int.Parse(data, CultureInfo.InvariantCulture),
        RegistryValueKind.QWord => long.Parse(data, CultureInfo.InvariantCulture),
        RegistryValueKind.Binary => Convert.FromBase64String(data),
        RegistryValueKind.MultiString => data.Split('\n'),
        _ => data,
    };
}
