using System.Text.Json.Serialization;
using WinForge.Localization;
using WinForge.Services;

namespace WinForge.Core.Profiles;

/// <summary>
/// Un perfil es un conjunto de tweaks que deben quedar ACTIVOS (+ opcionalmente la configuración del motor de RAM).
/// Al aplicarlo, los tweaks que WinForge había activado y que no están en el perfil se revierten.
/// </summary>
public sealed class Profile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;

    /// <summary>Ids de los tweaks que deben quedar activos.</summary>
    public List<string> TweakIds { get; set; } = new();

    /// <summary>Configuración del motor de RAM; null = no tocar la actual.</summary>
    public RamSettings? Ram { get; set; }

    /// <summary>Perfil "Windows Stock": revierte todo lo que WinForge modificó.</summary>
    public bool RevertAll { get; set; }

    /// <summary>Claves de idioma para los perfiles integrados (los de usuario usan Name/Description).</summary>
    public string? NameKey { get; set; }
    public string? DescriptionKey { get; set; }

    /// <summary>Clave de idioma de un aviso que se muestra antes de aplicar (solo perfiles integrados).</summary>
    [JsonIgnore]
    public string? ConfirmKey { get; set; }

    [JsonIgnore]
    public bool IsBuiltIn { get; set; }

    [JsonIgnore]
    public string DisplayName => NameKey is null ? Name : LocalizationManager.T(NameKey);

    [JsonIgnore]
    public string DisplayDescription => DescriptionKey is null ? Description : LocalizationManager.T(DescriptionKey);

    public Profile Clone() => new()
    {
        Id = Guid.NewGuid().ToString("N"),
        Name = DisplayName,
        Description = DisplayDescription,
        TweakIds = new List<string>(TweakIds),
        Ram = Ram?.Clone(),
        RevertAll = RevertAll,
    };
}
