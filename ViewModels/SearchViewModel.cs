using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using WinForge.Localization;

namespace WinForge.ViewModels;

public enum SearchKind
{
    Goal,
    Page,
    Setting,
    Tweak,
}

/// <summary>Un resultado de la búsqueda, ya con los textos en el idioma actual.</summary>
public sealed class SearchResultItem
{
    public SearchResultItem(SearchKind kind, string glyph, string title, string subtitle, string kindLabel, Action open)
    {
        Kind = kind;
        Glyph = glyph;
        Title = title;
        Subtitle = subtitle;
        KindLabel = kindLabel;
        Open = open;
    }

    public SearchKind Kind { get; }
    public string Glyph { get; }
    public string Title { get; }
    public string Subtitle { get; }
    public string KindLabel { get; }
    public Action Open { get; }
}

/// <summary>Un objetivo en lenguaje normal ("Bajar el ping") que lleva a la función que lo resuelve.</summary>
public sealed record Goal(string Key, string NavKey, bool OnHome);

/// <summary>
/// Buscador global: encuentra secciones, objetivos ("quiero bajar el ping"), ajustes de la app y los 70 tweaks por lo que la gente
/// escribe de verdad (fps, ping, temperatura, color, arranque…), sin acentos, sin importar mayúsculas y tolerando una errata.
/// Los textos y sinónimos salen de los recursos de idioma, así que sigue funcionando al cambiar de idioma.
/// </summary>
public sealed class SearchViewModel : LocalizedObject
{
    public static IReadOnlyList<Goal> Goals { get; } = new Goal[]
    {
        new("Fps", "GameMode", true),
        new("Colors", "Vibrance", true),
        new("Temps", "Monitor", true),
        new("Ping", "Network", true),
        new("Stutter", "Timer", true),
        new("Space", "DiskAnalyzer", true),
        new("Boot", "Startup", true),
        new("Ram", "Ram", true),
        new("Power", "Power", true),
        new("Bloat", "Apps", true),
        new("Cpu", "Processes", true),
        new("Tweaks", "Tweaks", true),
        new("Clean", "Cleaner", false),
        new("Profile", "Profiles", false),
        new("Drivers", "Drivers", false),
        new("Overlay", "Overlay", false),
        new("Repair", "Repair", false),
        new("Check", "Check", false),
        new("Catalog", "Catalog", false),
        new("Crosshair", "Crosshair", false),
        new("AppTuning", "AppTuning", false),
        new("Tests", "Tests", false),
    };

    /// <summary>Ajustes de la propia app que la gente busca: (clave de título, clave de descripción, clave de sinónimos).</summary>
    private static readonly (string Title, string Desc, string Kw)[] SettingEntries =
    {
        ("Settings.AlwaysAdmin", "Settings.AlwaysAdminDesc", "Search.Kw.Setting.Admin"),
        ("Settings.StartWithWindows", "Settings.StartWithWindowsDesc", "Search.Kw.Setting.Autostart"),
        ("Settings.CloseToTray", "Settings.CloseToTrayDesc", "Search.Kw.Setting.Tray"),
        ("Settings.MinimizeToTray", "Settings.MinimizeToTrayDesc", "Search.Kw.Setting.Tray"),
        ("Settings.Language", "Settings.LanguageDesc", "Search.Kw.Setting.Language"),
        ("Settings.ShowHelp", "Settings.ShowHelpDesc", "Search.Kw.Setting.Help"),
    };

    private readonly MainViewModel _main;
    private string _query = string.Empty;
    private bool _isOpen;
    private int _selectedIndex = -1;

    public SearchViewModel(MainViewModel main)
    {
        _main = main;
    }

    public ObservableCollection<SearchResultItem> Results { get; } = new();

    public string Query
    {
        get => _query;
        set
        {
            if (SetProperty(ref _query, value))
            {
                Refresh();
                OnPropertyChanged(nameof(HasQuery));
            }
        }
    }

    public bool HasQuery => _query.Trim().Length > 0;

    /// <summary>Con la búsqueda vacía el desplegable ofrece objetivos para empezar ("Prueba con…").</summary>
    public bool IsSuggestions => !HasQuery;

    public bool NoResults => HasQuery && Results.Count == 0;

    public string NoResultsText => T("Search.NoResults", _query.Trim());

    public bool IsOpen
    {
        get => _isOpen;
        set
        {
            if (SetProperty(ref _isOpen, value) && value)
                Refresh();
        }
    }

    public int SelectedIndex
    {
        get => _selectedIndex;
        set => SetProperty(ref _selectedIndex, value);
    }

    protected override void OnLanguageChanged()
    {
        base.OnLanguageChanged();
        Refresh();
    }

    // ------------------------------------------------------------------ teclado

    public void MoveSelection(int delta)
    {
        if (Results.Count == 0)
            return;

        SelectedIndex = (SelectedIndex + delta + Results.Count) % Results.Count;
    }

    public void OpenSelected()
    {
        if (SelectedIndex >= 0 && SelectedIndex < Results.Count)
            Open(Results[SelectedIndex]);
        else if (Results.Count > 0)
            Open(Results[0]);
    }

    public void Open(SearchResultItem item)
    {
        IsOpen = false;
        Query = string.Empty;
        item.Open();
    }

    public void Close()
    {
        IsOpen = false;
        Query = string.Empty;
    }

    // ----------------------------------------------------------------- búsqueda

    internal sealed record Candidate(SearchKind Kind, string Glyph, string Title, string Desc, string Keywords, Action Open);

    private string KindLabel(SearchKind kind) => T($"Search.Kind.{kind}");

    private IEnumerable<Candidate> Candidates()
    {
        foreach (var goal in Goals)
        {
            var nav = _main.NavItems.FirstOrDefault(n => n.Key == goal.NavKey);
            yield return new Candidate(SearchKind.Goal, nav?.Glyph ?? string.Empty, T($"Goal.{goal.Key}.Title"),
                nav is null ? string.Empty : nav.Title, T($"Goal.{goal.Key}.Kw"), () => Go(goal.NavKey));
        }

        foreach (var item in _main.NavItems)
        {
            yield return new Candidate(SearchKind.Page, item.Glyph, item.Title, item.Description, T($"Search.Kw.{item.Key}"), () => Go(item.Key));
        }

        var settingsGlyph = _main.NavItems.FirstOrDefault(n => n.Key == "Settings")?.Glyph ?? string.Empty;
        foreach (var (title, desc, kw) in SettingEntries)
            yield return new Candidate(SearchKind.Setting, settingsGlyph, T(title), T(desc), T(kw), () => Go("Settings"));

        var tweaksGlyph = _main.NavItems.FirstOrDefault(n => n.Key == "Tweaks")?.Glyph ?? string.Empty;
        foreach (var tweak in _main.Tweaks.AllItems)
        {
            var name = tweak.Name;
            yield return new Candidate(SearchKind.Tweak, tweaksGlyph, name, tweak.Description, string.Empty, () =>
            {
                // Se abre la lista de tweaks ya filtrada por este.
                _main.Tweaks.SearchText = name;
                Go("Tweaks");
            });
        }
    }

    private static void Go(string navKey) => Navigator.Go?.Invoke(navKey);

    private void Refresh()
    {
        Results.Clear();
        SelectedIndex = -1;

        var text = _query.Trim();
        if (text.Length == 0)
        {
            // Sin texto: objetivos para empezar.
            foreach (var goal in Goals.Where(g => g.OnHome).Take(8))
            {
                var nav = _main.NavItems.FirstOrDefault(n => n.Key == goal.NavKey);
                Results.Add(new SearchResultItem(SearchKind.Goal, nav?.Glyph ?? string.Empty, T($"Goal.{goal.Key}.Title"),
                    nav?.Title ?? string.Empty, KindLabel(SearchKind.Goal), () => Go(goal.NavKey)));
            }
        }
        else
        {
            foreach (var hit in Rank(text).Take(10))
                Results.Add(new SearchResultItem(hit.Kind, hit.Glyph, hit.Title, hit.Desc, KindLabel(hit.Kind), hit.Open));
        }

        if (Results.Count > 0)
            SelectedIndex = 0;

        OnPropertyChanged(nameof(IsSuggestions));
        OnPropertyChanged(nameof(NoResults));
        OnPropertyChanged(nameof(NoResultsText));
    }

    /// <summary>Candidatos que contienen TODAS las palabras escritas, del más al menos relevante.</summary>
    internal IEnumerable<Candidate> Rank(string query)
    {
        var tokens = Words(Normalize(query)).ToList();
        if (tokens.Count == 0)
            return Enumerable.Empty<Candidate>();

        var scored = new List<(Candidate Candidate, int Score)>();
        foreach (var candidate in Candidates())
        {
            var score = Score(candidate, tokens);
            if (score > 0)
                scored.Add((candidate, score));
        }

        return scored
            .OrderByDescending(s => s.Score)
            .ThenBy(s => s.Candidate.Kind)
            .ThenBy(s => s.Candidate.Title, StringComparer.CurrentCultureIgnoreCase)
            .Select(s => s.Candidate);
    }

    private static int Score(Candidate candidate, List<string> tokens)
    {
        var title = Normalize(candidate.Title);
        var titleWords = Words(title).ToList();
        var keywordWords = Words(Normalize(candidate.Keywords)).ToList();
        var desc = Normalize(candidate.Desc);

        var total = 0;
        var matched = 0;
        foreach (var token in tokens)
        {
            var best = 0;

            for (var i = 0; i < titleWords.Count; i++)
            {
                var word = titleWords[i];
                if (word.StartsWith(token, StringComparison.Ordinal))
                    best = Math.Max(best, i == 0 ? 120 : 100);
                else if (word.Contains(token, StringComparison.Ordinal))
                    best = Math.Max(best, 60);
            }

            if (title.Contains(token, StringComparison.Ordinal))
                best = Math.Max(best, 55);

            foreach (var word in keywordWords)
            {
                if (word.StartsWith(token, StringComparison.Ordinal))
                    best = Math.Max(best, 45);
                else if (token.Length >= 3 && word.Contains(token, StringComparison.Ordinal))
                    best = Math.Max(best, 25);
            }

            if (best == 0 && token.Length >= 3 && desc.Contains(token, StringComparison.Ordinal))
                best = 12;

            // Una errata ("tempratura", "disko"): se acepta una letra de diferencia al comparar con el principio de la palabra.
            if (best == 0 && token.Length >= 4)
            {
                foreach (var word in titleWords.Concat(keywordWords))
                {
                    if (word.Length >= token.Length - 1 && Within1(word.Length > token.Length + 1 ? word[..(token.Length + 1)] : word, token))
                    {
                        best = 30;
                        break;
                    }
                }
            }

            if (best == 0)
            {
                // Las palabras de relleno ("al", "de", "my") y los números sueltos ("100") no deben anular una búsqueda
                // en lenguaje natural como "cpu al 100"; cualquier otra palabra debe aparecer en algún sitio.
                if (IsFiller(token))
                    continue;

                return 0;
            }

            matched++;
            total += best;
        }

        // Si todas las palabras eran de relleno no hay nada que buscar.
        if (matched == 0)
            return 0;

        // A igualdad de coincidencia, un objetivo o una sección van antes que un tweak concreto.
        total += candidate.Kind switch
        {
            SearchKind.Goal => 30,
            SearchKind.Page => 25,
            SearchKind.Setting => 10,
            _ => 0,
        };

        return total;
    }

    private static readonly HashSet<string> Fillers = new(StringComparer.Ordinal)
    {
        // es
        "a", "al", "de", "del", "el", "la", "las", "los", "lo", "un", "una", "unos", "unas", "en", "y", "o", "que", "mi", "mis", "tu",
        "para", "por", "con", "sin", "se", "me", "es", "ya", "como", "quiero", "mas", "menos", "muy",
        // en
        "an", "the", "of", "to", "in", "my", "is", "it", "for", "with", "and", "or", "i", "want", "how", "do", "more", "less", "very",
    };

    private static bool IsFiller(string token) => Fillers.Contains(token) || token.All(char.IsDigit);

    // ------------------------------------------------------------- normalización

    /// <summary>Minúsculas, sin acentos y solo letras y números separados por espacios.</summary>
    internal static string Normalize(string text)
    {
        var decomposed = text.Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);
        foreach (var c in decomposed)
        {
            var category = CharUnicodeInfo.GetUnicodeCategory(c);
            if (category == UnicodeCategory.NonSpacingMark)
                continue;

            builder.Append(char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : ' ');
        }

        return builder.ToString();
    }

    private static IEnumerable<string> Words(string normalized) =>
        normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>true si las dos palabras difieren como mucho en una letra (cambiada, añadida, quitada o dos intercambiadas).</summary>
    internal static bool Within1(string a, string b)
    {
        if (a == b)
            return true;

        if (Math.Abs(a.Length - b.Length) > 1)
            return false;

        if (a.Length == b.Length)
        {
            var diff = 0;
            var firstDiff = -1;
            for (var i = 0; i < a.Length; i++)
            {
                if (a[i] != b[i])
                {
                    diff++;
                    if (firstDiff < 0)
                        firstDiff = i;
                }
            }

            if (diff <= 1)
                return true;

            // Dos letras seguidas intercambiadas ("tempreatura").
            return diff == 2 && firstDiff + 1 < a.Length && a[firstDiff] == b[firstDiff + 1] && a[firstDiff + 1] == b[firstDiff];
        }

        var longer = a.Length > b.Length ? a : b;
        var shorter = a.Length > b.Length ? b : a;
        var skipped = false;
        for (int i = 0, j = 0; i < longer.Length; i++)
        {
            if (j < shorter.Length && longer[i] == shorter[j])
            {
                j++;
            }
            else if (skipped)
            {
                return false;
            }
            else
            {
                skipped = true;
            }
        }

        return true;
    }
}
