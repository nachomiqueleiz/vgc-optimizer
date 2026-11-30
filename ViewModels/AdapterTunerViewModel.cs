using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.Input;
using WinForge.Core.Common;
using WinForge.Core.Network;
using WinForge.Views;

namespace WinForge.ViewModels;

/// <summary>Un valor posible de un parámetro del adaptador (texto en el idioma de Windows y valor en bruto).</summary>
public sealed record AdapterChoice(string Label, string Registry)
{
    public override string ToString() => Label;
}

/// <summary>Un parámetro avanzado del adaptador, editable: lista de valores o un número libre.</summary>
public sealed class AdapterPropertyItem : LocalizedObject
{
    private AdapterChoice? _selected;
    private string _text;
    private bool _isVisible = true;
    private string? _original;

    public AdapterPropertyItem(AdapterProperty property, Func<AdapterPropertyItem, Task> apply, string? original)
    {
        Property = property;
        _original = original;
        Choices = property.HasChoices
            ? property.ValidDisplay.Select((label, i) => new AdapterChoice(label, property.ValidRegistry[i])).ToList()
            : new List<AdapterChoice>();
        _selected = Choices.FirstOrDefault(c => c.Registry == property.RegistryValue);
        _text = property.RegistryValue;
        ApplyCommand = new AsyncRelayCommand(() => apply(this), () => IsChanged);
        Recommended = AdapterTuner.GamingTweaks.Any(t => t.Keyword.Equals(property.Keyword, StringComparison.OrdinalIgnoreCase));
    }

    public AdapterProperty Property { get; }
    public IReadOnlyList<AdapterChoice> Choices { get; }
    public AsyncRelayCommand ApplyCommand { get; }
    public bool Recommended { get; }

    public string Title => Property.DisplayName.Length > 0 ? Property.DisplayName : Property.Keyword;
    public string Keyword => Property.Keyword;
    public bool HasChoices => Choices.Count > 0;
    public bool IsFree => Choices.Count == 0;
    public string CurrentText => Property.DisplayValue;

    public AdapterChoice? SelectedChoice
    {
        get => _selected;
        set
        {
            if (SetProperty(ref _selected, value))
                Changed();
        }
    }

    public string TextValue
    {
        get => _text;
        set
        {
            if (SetProperty(ref _text, value))
                Changed();
        }
    }

    public bool IsChanged => HasChoices
        ? _selected is not null && _selected.Registry != Property.RegistryValue
        : _text.Length > 0 && _text != Property.RegistryValue;

    /// <summary>Valor en bruto que se aplicaría.</summary>
    public string NewRegistryValue => HasChoices ? _selected?.Registry ?? Property.RegistryValue : _text.Trim();

    public bool IsVisible { get => _isVisible; set => SetProperty(ref _isVisible, value); }

    public string OriginalNote => _original is null ? string.Empty : T("Net.Adp.OriginalWas", OriginalLabel());

    public bool HasOriginal => _original is not null;

    private string OriginalLabel()
    {
        var index = Property.ValidRegistry.ToList().IndexOf(_original ?? string.Empty);
        return index >= 0 && index < Property.ValidDisplay.Count ? Property.ValidDisplay[index] : _original ?? string.Empty;
    }

    private void Changed()
    {
        OnPropertyChanged(nameof(IsChanged));
        ApplyCommand.NotifyCanExecuteChanged();
    }
}

/// <summary>Una mejora recomendada para jugar, con su valor actual y el propuesto.</summary>
public sealed class AdapterRecommendation : LocalizedObject
{
    private bool _isChecked;

    public AdapterRecommendation(AdapterProperty property, AdapterTweak tweak, string targetLabel)
    {
        Property = property;
        Tweak = tweak;
        TargetText = targetLabel;
        _isChecked = !tweak.Optional;
    }

    public AdapterProperty Property { get; }
    public AdapterTweak Tweak { get; }
    public string Title => Property.DisplayName.Length > 0 ? Property.DisplayName : Property.Keyword;
    public string CurrentText => Property.DisplayValue;
    public string TargetText { get; }
    public string Reason => T(Tweak.WhyKey);
    public bool IsOptional => Tweak.Optional;

    public bool IsChecked { get => _isChecked; set => SetProperty(ref _isChecked, value); }
}

/// <summary>Optimizar un adaptador de red: mejoras recomendadas para juegos y edición de todos los parámetros de su controlador, con vuelta atrás.</summary>
public sealed class AdapterTunerViewModel : LocalizedObject
{
    private NetAdapterInfo? _selected;
    private List<AdapterProperty> _properties = new();
    private string _status = string.Empty;
    private string _search = string.Empty;
    private bool _isBusy;
    private bool _loaded;
    private bool _loadingList;
    private int _alreadyOk;

    public AdapterTunerViewModel()
    {
        RefreshCommand = new AsyncRelayCommand(ReloadAsync, () => !IsBusy);
        ApplyRecommendedCommand = new AsyncRelayCommand(ApplyRecommendedAsync, () => !IsBusy && Recommendations.Any(r => r.IsChecked));
        RestoreCommand = new AsyncRelayCommand(RestoreAsync, () => !IsBusy && HasOriginals);
    }

    public ObservableCollection<NetAdapterInfo> Adapters { get; } = new();
    public ObservableCollection<AdapterRecommendation> Recommendations { get; } = new();
    public ObservableCollection<AdapterPropertyItem> Properties { get; } = new();

    public AsyncRelayCommand RefreshCommand { get; }
    public AsyncRelayCommand ApplyRecommendedCommand { get; }
    public AsyncRelayCommand RestoreCommand { get; }

    public string Status { get => _status; private set => SetProperty(ref _status, value); }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
                NotifyCommands();
        }
    }

    public bool HasAdapters => Adapters.Count > 0;
    public bool HasRecommendations => Recommendations.Count > 0;
    public bool NothingToRecommend => _loaded && Recommendations.Count == 0 && _properties.Count > 0;
    public string AlreadyOkText => _loaded ? T("Net.Adp.AlreadyOk", _alreadyOk) : string.Empty;
    public bool HasOriginals => _selected is not null && AdapterTuner.HasOriginals(_selected);

    public NetAdapterInfo? SelectedAdapter
    {
        get => _selected;
        set
        {
            if (SetProperty(ref _selected, value) && value is not null && !_loadingList)
                _ = ReloadAsync();
        }
    }

    public string SearchText
    {
        get => _search;
        set
        {
            if (SetProperty(ref _search, value ?? string.Empty))
                ApplyFilter();
        }
    }

    public string SelectedSummary => _selected is null
        ? string.Empty
        : $"{_selected.Description} · {_selected.LinkSpeed}{(_selected.IsUp ? string.Empty : "  (" + _selected.Status + ")")}";

    // ------------------------------------------------------------------ carga

    /// <summary>Se llama la primera vez que se abre la pestaña Red: lista los adaptadores y lee los parámetros del primero activo.</summary>
    public async Task EnsureLoadedAsync()
    {
        if (_loaded || IsBusy)
            return;

        IsBusy = true;
        Status = T("Net.Adp.Loading");
        try
        {
            var list = await Task.Run(AdapterTuner.ListAdapters);
            _loadingList = true;
            Adapters.Clear();
            foreach (var adapter in list)
                Adapters.Add(adapter);

            _selected = list.FirstOrDefault(a => a.IsUp) ?? list.FirstOrDefault();
            _loadingList = false;
            OnPropertyChanged(nameof(SelectedAdapter));
            OnPropertyChanged(nameof(HasAdapters));
            OnPropertyChanged(nameof(SelectedSummary));

            if (_selected is null)
            {
                Status = T("Net.Adp.NoAdapters");
                _loaded = true;
                return;
            }

            await LoadPropertiesAsync();
        }
        catch (Exception ex)
        {
            _loadingList = false;
            Status = ex.Message;
            ChangeLog.Error(ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task ReloadAsync()
    {
        if (_selected is null)
        {
            _loaded = false;
            await EnsureLoadedAsync();
            return;
        }

        IsBusy = true;
        try
        {
            await LoadPropertiesAsync();
        }
        catch (Exception ex)
        {
            Status = ex.Message;
            ChangeLog.Error(ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task LoadPropertiesAsync()
    {
        var adapter = _selected!;
        Status = T("Net.Adp.Loading");
        _properties = await Task.Run(() => AdapterTuner.ReadProperties(adapter.Name));
        BuildLists(adapter);
        _loaded = true;
        Status = _properties.Count == 0 ? T("Net.Adp.NoProperties") : string.Empty;
        OnPropertyChanged(nameof(SelectedSummary));
        OnPropertyChanged(nameof(HasOriginals));
        OnPropertyChanged(nameof(NothingToRecommend));
        NotifyCommands();
    }

    private void BuildLists(NetAdapterInfo adapter)
    {
        var originals = AdapterTuner.Originals(adapter);

        Properties.Clear();
        foreach (var property in _properties)
        {
            originals.TryGetValue(property.Keyword, out var original);
            Properties.Add(new AdapterPropertyItem(property, ApplyOneAsync, original));
        }

        Recommendations.Clear();
        _alreadyOk = 0;
        foreach (var tweak in AdapterTuner.GamingTweaks)
        {
            var property = _properties.FirstOrDefault(p => p.Keyword.Equals(tweak.Keyword, StringComparison.OrdinalIgnoreCase));
            if (property is null || !property.HasChoices)
                continue;

            var index = property.ValidRegistry.ToList().IndexOf(tweak.RecommendedRegistry);
            if (index < 0)
                continue;

            if (property.RegistryValue == tweak.RecommendedRegistry)
            {
                _alreadyOk++;
                continue;
            }

            var recommendation = new AdapterRecommendation(property, tweak, property.ValidDisplay[index]);
            recommendation.PropertyChanged += (_, _) => ApplyRecommendedCommand.NotifyCanExecuteChanged();
            Recommendations.Add(recommendation);
        }

        OnPropertyChanged(nameof(HasRecommendations));
        OnPropertyChanged(nameof(AlreadyOkText));
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        var text = SearchText.Trim();
        foreach (var item in Properties)
        {
            item.IsVisible = text.Length == 0
                || item.Title.Contains(text, StringComparison.CurrentCultureIgnoreCase)
                || item.Keyword.Contains(text, StringComparison.CurrentCultureIgnoreCase);
        }
    }

    // ------------------------------------------------------------------ cambios

    private bool Confirm(string messageKey, params object[] args) =>
        Dialogs.Show(T(messageKey, args), T("Common.ConfirmTitle"), MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;

    private async Task ApplyRecommendedAsync()
    {
        var adapter = _selected;
        var chosen = Recommendations.Where(r => r.IsChecked).ToList();
        if (adapter is null || chosen.Count == 0 || !Confirm("Net.Adp.ConfirmApply", chosen.Count, adapter.Name))
            return;

        var changes = chosen.ToDictionary(r => r.Property.Keyword, r => r.Tweak.RecommendedRegistry, StringComparer.OrdinalIgnoreCase);
        await ApplyAsync(adapter, changes, T("Net.Adp.Applied", chosen.Count));
    }

    private async Task ApplyOneAsync(AdapterPropertyItem item)
    {
        var adapter = _selected;
        if (adapter is null || !item.IsChanged || !Confirm("Net.Adp.ConfirmApply", 1, adapter.Name))
            return;

        var changes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [item.Keyword] = item.NewRegistryValue };
        await ApplyAsync(adapter, changes, T("Net.Adp.AppliedOne", item.Title));
    }

    private async Task ApplyAsync(NetAdapterInfo adapter, Dictionary<string, string> changes, string successText)
    {
        IsBusy = true;
        Status = T("Net.Adp.Applying", adapter.Name);
        try
        {
            var current = _properties;
            await Task.Run(() => AdapterTuner.Apply(adapter, current, changes));
            foreach (var (keyword, value) in changes)
                ChangeLog.Info(T("Log.AdapterTweaked", adapter.Name, keyword, value));

            // Se vuelve a leer lo que dice el controlador DESPUÉS del cambio: lo que se ve es lo real, no lo que se pidió.
            await Task.Delay(1500);
            await LoadPropertiesAsync();

            var notApplied = changes.Where(c => _properties.FirstOrDefault(p => p.Keyword.Equals(c.Key, StringComparison.OrdinalIgnoreCase))?.RegistryValue != c.Value).ToList();
            Status = notApplied.Count == 0
                ? successText
                : T("Net.Adp.NotAll", string.Join(", ", notApplied.Select(c => c.Key)));
        }
        catch (Exception ex)
        {
            Status = ex.Message;
            ChangeLog.Error(ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RestoreAsync()
    {
        var adapter = _selected;
        if (adapter is null || !Confirm("Net.Adp.ConfirmRestore", adapter.Name))
            return;

        IsBusy = true;
        Status = T("Net.Adp.Restoring");
        try
        {
            var count = await Task.Run(() => AdapterTuner.Restore(adapter));
            ChangeLog.Info(T("Log.AdapterRestored", adapter.Name, count));
            await Task.Delay(1500);
            await LoadPropertiesAsync();
            Status = T("Net.Adp.Restored", count);
        }
        catch (Exception ex)
        {
            Status = ex.Message;
            ChangeLog.Error(ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void NotifyCommands()
    {
        RefreshCommand.NotifyCanExecuteChanged();
        ApplyRecommendedCommand.NotifyCanExecuteChanged();
        RestoreCommand.NotifyCanExecuteChanged();
    }
}
