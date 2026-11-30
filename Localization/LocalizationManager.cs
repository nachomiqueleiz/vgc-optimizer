using System.Globalization;
using System.Windows;
using WinForge.Services;

namespace WinForge.Localization;

public sealed record LanguageInfo(string Code, string NativeName);

/// <summary>
/// Cambio de idioma en caliente. Cada idioma es un ResourceDictionary (Strings.{code}.xaml);
/// al cambiar de idioma se añade el nuevo diccionario al final de Application.Resources.MergedDictionaries
/// (gana en la búsqueda) y se retira el anterior. Todo lo enlazado con {DynamicResource Clave}
/// se actualiza al instante. Desde código usa <see cref="T(string)"/>.
/// </summary>
public static class LocalizationManager
{
    public const string DefaultLanguage = "en";

    private static readonly LanguageInfo[] Languages =
    {
        new("es", "Español"),
        new("en", "English"),
    };

    private static readonly Dictionary<string, ResourceDictionary> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static ResourceDictionary? _active;

    public static IReadOnlyList<LanguageInfo> SupportedLanguages => Languages;

    public static string CurrentLanguage { get; private set; } = DefaultLanguage;

    /// <summary>Se dispara en el hilo de UI después de aplicar un nuevo idioma. El argumento es el código.</summary>
    public static event EventHandler<string>? LanguageChanged;

    /// <summary>
    /// Llamar una vez al arrancar (App.OnStartup). Usa el idioma guardado; si no hay,
    /// el del sistema (si está soportado) y en último caso inglés.
    /// </summary>
    public static void Initialize(string? savedCode)
    {
        Apply(Resolve(savedCode), raiseEvent: false);
    }

    /// <summary>Cambia el idioma al instante y, opcionalmente, lo guarda en settings.json.</summary>
    public static bool SetLanguage(string code, bool persist = true)
    {
        var normalized = Normalize(code);
        if (normalized is null)
            return false;

        if (!string.Equals(normalized, CurrentLanguage, StringComparison.OrdinalIgnoreCase) || _active is null)
            Apply(normalized, raiseEvent: true);

        if (persist)
        {
            SettingsService.Current.Language = normalized;
            SettingsService.Save();
        }

        return true;
    }

    /// <summary>Traduce una clave desde código. Si falta en el idioma actual cae al inglés y luego a la propia clave.</summary>
    public static string T(string key)
    {
        if (Lookup(_active, key) is { } text)
            return text;

        if (Lookup(LoadDictionary(DefaultLanguage), key) is { } fallback)
            return fallback;

        return key;
    }

    /// <summary>Traduce una clave y aplica string.Format con los argumentos indicados.</summary>
    public static string T(string key, params object?[] args)
    {
        var template = T(key);
        try
        {
            return string.Format(CultureInfo.CurrentUICulture, template, args);
        }
        catch (FormatException)
        {
            return template;
        }
    }

    /// <summary>
    /// Diagnóstico: devuelve las claves que existen en un idioma y faltan en otro.
    /// Lista vacía = todos los idiomas tienen exactamente las mismas claves.
    /// </summary>
    public static IReadOnlyList<string> ValidateParity()
    {
        var problems = new List<string>();
        var keysByLanguage = Languages.ToDictionary(
            l => l.Code,
            l => LoadDictionary(l.Code).Keys.OfType<string>().ToHashSet(StringComparer.Ordinal));

        var all = keysByLanguage.Values.SelectMany(k => k).ToHashSet(StringComparer.Ordinal);
        foreach (var (code, keys) in keysByLanguage)
            foreach (var missing in all.Except(keys).OrderBy(k => k, StringComparer.Ordinal))
                problems.Add($"[{code}] falta la clave: {missing}");

        return problems;
    }

    // ------------------------------------------------------------------

    private static string? Normalize(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
            return null;

        var two = code.Trim().Split('-', '_')[0];
        return Languages.FirstOrDefault(l => string.Equals(l.Code, two, StringComparison.OrdinalIgnoreCase))?.Code;
    }

    private static string Resolve(string? savedCode)
    {
        return Normalize(savedCode)
               ?? Normalize(CultureInfo.CurrentUICulture.TwoLetterISOLanguageName)
               ?? DefaultLanguage;
    }

    private static string? Lookup(ResourceDictionary? dictionary, string key)
    {
        return dictionary is not null && dictionary.Contains(key) ? dictionary[key] as string : null;
    }

    private static ResourceDictionary LoadDictionary(string code)
    {
        if (!Cache.TryGetValue(code, out var dictionary))
        {
            dictionary = new ResourceDictionary
            {
                Source = new Uri($"pack://application:,,,/Localization/Strings.{code}.xaml", UriKind.Absolute)
            };
            Cache[code] = dictionary;
        }

        return dictionary;
    }

    private static void Apply(string code, bool raiseEvent)
    {
        var app = Application.Current
                  ?? throw new InvalidOperationException("LocalizationManager requiere una Application WPF activa.");

        if (!app.Dispatcher.CheckAccess())
        {
            app.Dispatcher.Invoke(() => Apply(code, raiseEvent));
            return;
        }

        var next = LoadDictionary(code);
        var previous = _active;

        if (!ReferenceEquals(previous, next))
        {
            // Primero se añade el nuevo (queda al final y por tanto gana) y después se retira el viejo:
            // así nunca hay un instante en el que falten las claves.
            app.Resources.MergedDictionaries.Add(next);
            if (previous is not null)
                app.Resources.MergedDictionaries.Remove(previous);
            _active = next;
        }

        CurrentLanguage = code;

        var culture = CultureInfo.GetCultureInfo(code);
        CultureInfo.CurrentUICulture = culture;
        CultureInfo.DefaultThreadCurrentUICulture = culture;

        if (raiseEvent)
            LanguageChanged?.Invoke(null, code);
    }
}
