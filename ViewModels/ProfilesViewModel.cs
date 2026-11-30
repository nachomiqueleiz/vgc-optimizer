using WinForge.Views;
using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using WinForge.Core.Common;
using WinForge.Core.Platform;
using WinForge.Core.Profiles;
using WinForge.Core.Tweaks;
using WinForge.Services;

namespace WinForge.ViewModels;

/// <summary>Tarjeta de un perfil en la lista.</summary>
public sealed class ProfileCard : LocalizedObject
{
    public ProfileCard(Profile profile) => Profile = profile;

    public Profile Profile { get; }
    public string Name => Profile.DisplayName;
    public string Description => Profile.DisplayDescription;
    public bool IsBuiltIn => Profile.IsBuiltIn;
    public bool IsActive => string.Equals(SettingsService.Current.ActiveProfileId, Profile.Id, StringComparison.Ordinal);

    /// <summary>El perfil «Portátil» se destaca en equipos con batería (cuida batería y temperatura).</summary>
    public bool IsForYou => Profile.Id == ProfileService.NotebookId && Core.Platform.SystemMetrics.IsLaptop;

    public string Summary => Profile.RevertAll
        ? T("Profiles.SummaryRevertAll")
        : T("Profiles.SummaryTweaks", Profile.TweakIds.Count);

    public void Refresh() => OnPropertyChanged(string.Empty);
}

/// <summary>Casilla de un tweak dentro del editor de perfiles.</summary>
public sealed class ProfileTweakChoice : LocalizedObject
{
    private bool _isSelected;

    public ProfileTweakChoice(TweakBase tweak, bool selected)
    {
        Tweak = tweak;
        _isSelected = selected;
    }

    public TweakBase Tweak { get; }
    public string Name => T(Tweak.NameKey);
    public string Category => T($"Tweaks.Category.{Tweak.Category}");

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

/// <summary>Vista "Perfiles": aplicar, crear, editar, duplicar, eliminar, exportar e importar.</summary>
public sealed class ProfilesViewModel : LocalizedObject
{
    private readonly ProfileService _service;
    private readonly TweaksViewModel _tweaks;
    private readonly RamViewModel _ram;

    private ProfileCard? _selected;
    private bool _isBusy;
    private bool _isEditing;
    private string _statusText = string.Empty;

    private Profile? _editing;
    private string _editName = string.Empty;
    private string _editDescription = string.Empty;
    private bool _editIncludeRam = true;

    public ProfilesViewModel(ProfileService service, TweaksViewModel tweaks, RamViewModel ram)
    {
        _service = service;
        _tweaks = tweaks;
        _ram = ram;

        ApplyCommand = new AsyncRelayCommand(ApplySelectedAsync, () => Selected is not null && !IsBusy);
        ReviewCommand = new AsyncRelayCommand(ReviewSelectedAsync, () => Selected is not null && !IsBusy);
        NewCommand = new RelayCommand(BeginNew, () => !IsBusy);
        EditCommand = new RelayCommand(BeginEdit, () => Selected is not null && !IsBusy);
        DeleteCommand = new RelayCommand(DeleteSelected, () => Selected is { IsBuiltIn: false } && !IsBusy);
        ExportCommand = new RelayCommand(ExportSelected, () => Selected is not null);
        ImportCommand = new RelayCommand(Import, () => !IsBusy);
        SelectAllCommand = new RelayCommand(() => SetChoices(_ => true));
        SelectNoneCommand = new RelayCommand(() => SetChoices(_ => false));
        SelectRecommendedCommand = new RelayCommand(() => SetChoices(c => c.Tweak.Recommended));
        SaveEditCommand = new RelayCommand(SaveEdit);
        CancelEditCommand = new RelayCommand(() => IsEditing = false);
        ClearActiveCommand = new RelayCommand(ClearActive);

        Reload();
        Selected = Cards.FirstOrDefault(c => c.IsActive) ?? Cards.FirstOrDefault();
    }

    public ObservableCollection<ProfileCard> Cards { get; } = new();
    public ObservableCollection<ProfileTweakChoice> EditChoices { get; } = new();

    public AsyncRelayCommand ApplyCommand { get; }

    /// <summary>Carga el perfil en Tweaks como borrador: cada cambio se acepta o se rechaza por separado, y no se aplica nada hasta entonces.</summary>
    public AsyncRelayCommand ReviewCommand { get; }

    public RelayCommand NewCommand { get; }
    public RelayCommand EditCommand { get; }
    public RelayCommand DeleteCommand { get; }
    public RelayCommand ExportCommand { get; }
    public RelayCommand ImportCommand { get; }
    public RelayCommand SelectAllCommand { get; }
    public RelayCommand SelectNoneCommand { get; }
    public RelayCommand SelectRecommendedCommand { get; }
    public RelayCommand SaveEditCommand { get; }
    public RelayCommand CancelEditCommand { get; }

    /// <summary>Quita la marca de «perfil aplicado»: la app queda sin ningún perfil (no se deshace ningún tweak).</summary>
    public RelayCommand ClearActiveCommand { get; }

    public bool HasActive => SettingsService.Current.ActiveProfileId is not null;

    public bool RestorePointFirst
    {
        get => SettingsService.Current.General.RestorePointBeforeProfile;
        set
        {
            if (SettingsService.Current.General.RestorePointBeforeProfile == value)
                return;

            SettingsService.Current.General.RestorePointBeforeProfile = value;
            SettingsService.Save();
            OnPropertyChanged();
        }
    }

    /// <summary>Vuelve a leer cuál es el perfil aplicado (puede haber cambiado desde Tweaks).</summary>
    public void RefreshActive()
    {
        foreach (var card in Cards)
            card.Refresh();

        OnPropertyChanged(nameof(HasActive));
    }

    private void ClearActive()
    {
        _service.ClearActive();
        RefreshActive();
        StatusText = T("Profiles.ActiveCleared");
    }

    public ProfileCard? Selected
    {
        get => _selected;
        set
        {
            if (SetProperty(ref _selected, value))
                NotifyCommands();
        }
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                OnPropertyChanged(nameof(IsIdle));
                NotifyCommands();
            }
        }
    }

    public bool IsIdle => !_isBusy;

    public bool IsEditing
    {
        get => _isEditing;
        private set
        {
            if (SetProperty(ref _isEditing, value))
                OnPropertyChanged(nameof(IsNotEditing));
        }
    }

    public bool IsNotEditing => !_isEditing;

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public string EditName { get => _editName; set => SetProperty(ref _editName, value); }
    public string EditDescription { get => _editDescription; set => SetProperty(ref _editDescription, value); }
    public bool EditIncludeRam { get => _editIncludeRam; set => SetProperty(ref _editIncludeRam, value); }

    // ------------------------------------------------------------ aplicar

    /// <summary>Aplica un perfil integrado por su id (lo usa el asistente de bienvenida): mismas confirmaciones y punto de restauración que desde la lista.</summary>
    public async Task ApplyBuiltInAsync(string profileId)
    {
        var card = Cards.FirstOrDefault(c => c.Profile.Id == profileId);
        if (card is null)
            return;

        Selected = card;
        await ApplySelectedAsync();
    }

    private async Task ReviewSelectedAsync()
    {
        if (Selected is null)
            return;

        Navigator.Go?.Invoke("Tweaks");
        await _tweaks.LoadDraftAsync(Selected.Profile);
    }

    private async Task ApplySelectedAsync()
    {
        if (Selected is null)
            return;

        var profile = Selected.Profile;
        var confirmKey = profile.ConfirmKey ?? (profile.RevertAll ? "Profiles.ConfirmStock" : null);
        if (confirmKey is not null)
        {
            var answer = Dialogs.Show(T(confirmKey), T("Common.ConfirmTitle"),
                MessageBoxButton.YesNo, profile.ConfirmKey is not null ? MessageBoxImage.Warning : MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes)
                return;
        }

        IsBusy = true;

        try
        {
            // Antes de tocar nada: un punto de restauración de Windows, por si hubiera que volver atrás (no hace falta al deshacer todo).
            if (RestorePointFirst && !profile.RevertAll)
            {
                StatusText = T("Profiles.CreatingRestorePoint");
                var restore = await RestorePointService.CreateAsync(T("Profiles.RestorePointName", profile.DisplayName));
                if (!restore.Success)
                {
                    ChangeLog.Warning(T("Drv.RestorePointFailed", restore.Message));
                    if (Dialogs.Show(T("Profiles.RestorePointFailedAsk", restore.Message), T("Common.ConfirmTitle"), MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                    {
                        StatusText = T("Profiles.Cancelled");
                        return;
                    }
                }
                else
                {
                    ChangeLog.Info(T("Log.RestorePointOk", profile.DisplayName));
                }
            }

            StatusText = T("Profiles.Applying");
            var result = await Task.Run(() => _service.Apply(profile));

            _ram.ReloadFromSettings();
            if (result.NeedsReboot)
                _tweaks.FlagReboot();

            await _tweaks.ScanAsync();

            StatusText = T("Profiles.ResultFmt", result.Applied, result.Reverted, result.Failed)
                         + (result.NeedsReboot ? "  " + T("Common.RebootRequired") : string.Empty);
        }
        catch (Exception ex)
        {
            ChangeLog.Error(ex.Message);
            StatusText = ex.Message;
        }
        finally
        {
            IsBusy = false;
            foreach (var card in Cards)
                card.Refresh();
        }
    }

    // ------------------------------------------------------------- editor

    private void BeginNew()
    {
        _editing = new Profile();
        EditName = string.Empty;
        EditDescription = string.Empty;
        EditIncludeRam = true;
        FillChoices(_tweaks.AllItems.Where(i => i.IsActive).Select(i => i.Id).ToHashSet());
        IsEditing = true;
    }

    private void BeginEdit()
    {
        if (Selected is null)
            return;

        var source = Selected.Profile;

        // Los perfiles integrados no se modifican: se edita una copia.
        _editing = source.IsBuiltIn ? source.Clone() : source;
        if (source.IsBuiltIn)
            _editing.Name = $"{source.DisplayName} {T("Profiles.CopySuffix")}";

        EditName = _editing.Name;
        EditDescription = _editing.Description;
        EditIncludeRam = _editing.Ram is not null;
        FillChoices(_editing.TweakIds.ToHashSet());
        IsEditing = true;
    }

    private void SetChoices(Func<ProfileTweakChoice, bool> selector)
    {
        foreach (var choice in EditChoices)
            choice.IsSelected = selector(choice);
    }

    private void FillChoices(HashSet<string> selectedIds)
    {
        EditChoices.Clear();
        foreach (var tweak in _tweaks.Service.All)
            EditChoices.Add(new ProfileTweakChoice(tweak, selectedIds.Contains(tweak.Id)));
    }

    private void SaveEdit()
    {
        if (_editing is null)
            return;

        if (string.IsNullOrWhiteSpace(EditName))
        {
            StatusText = T("Profiles.NameRequired");
            return;
        }

        _editing.NameKey = null;
        _editing.DescriptionKey = null;
        _editing.IsBuiltIn = false;
        _editing.RevertAll = false;
        _editing.Name = EditName.Trim();
        _editing.Description = EditDescription.Trim();
        _editing.TweakIds = EditChoices.Where(c => c.IsSelected).Select(c => c.Tweak.Id).ToList();
        _editing.Ram = EditIncludeRam ? SettingsService.Current.Ram.Clone() : null;

        try
        {
            _service.Save(_editing);
            var id = _editing.Id;
            IsEditing = false;
            Reload();
            Selected = Cards.FirstOrDefault(c => c.Profile.Id == id);
            StatusText = T("Profiles.Saved");
            ChangeLog.Info(T("Log.ProfileSaved", _editing.Name));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusText = ex.Message;
        }
    }

    // ----------------------------------------------- borrar / exportar / importar

    private void DeleteSelected()
    {
        if (Selected is not { IsBuiltIn: false } card)
            return;

        var answer = Dialogs.Show(T("Profiles.ConfirmDelete", card.Name), T("Common.ConfirmTitle"),
            MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
            return;

        try
        {
            _service.Delete(card.Profile);
            Reload();
            Selected = Cards.FirstOrDefault();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusText = ex.Message;
        }
    }

    private void ExportSelected()
    {
        if (Selected is null)
            return;

        var dialog = new SaveFileDialog
        {
            Filter = "VGC Optimizer profile (*.json)|*.json",
            FileName = SafeFileName(Selected.Name) + ".json",
            DefaultExt = ".json",
        };

        if (dialog.ShowDialog() != true)
            return;

        try
        {
            _service.Export(Selected.Profile, dialog.FileName);
            StatusText = T("Profiles.Exported", dialog.FileName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusText = ex.Message;
        }
    }

    private void Import()
    {
        var dialog = new OpenFileDialog
        {
            Filter = "VGC Optimizer profile (*.json)|*.json",
            DefaultExt = ".json",
        };

        if (dialog.ShowDialog() != true)
            return;

        try
        {
            var imported = _service.Import(dialog.FileName);
            Reload();
            Selected = Cards.FirstOrDefault(c => c.Profile.Id == imported.Id);
            StatusText = T("Profiles.Imported", imported.Name);
            ChangeLog.Info(T("Log.ProfileImported", imported.Name));
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            StatusText = $"{T("Profiles.ImportFailed")} ({ex.Message})";
        }
    }

    // ------------------------------------------------------------ utilidades

    private void Reload()
    {
        Cards.Clear();
        foreach (var profile in _service.LoadAll())
            Cards.Add(new ProfileCard(profile));
    }

    private void NotifyCommands()
    {
        ApplyCommand.NotifyCanExecuteChanged();
        ReviewCommand.NotifyCanExecuteChanged();
        NewCommand.NotifyCanExecuteChanged();
        EditCommand.NotifyCanExecuteChanged();
        DeleteCommand.NotifyCanExecuteChanged();
        ExportCommand.NotifyCanExecuteChanged();
        ImportCommand.NotifyCanExecuteChanged();
    }

    private static string SafeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray()).Trim();
        return cleaned.Length == 0 ? "profile" : cleaned;
    }
}
