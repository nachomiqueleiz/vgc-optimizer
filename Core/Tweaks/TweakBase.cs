namespace WinForge.Core.Tweaks;

public enum TweakCategory
{
    Kernel,
    Network,
    Gpu,
    Services,
    Power,
    Interface,
    Privacy,
    Storage,
}

public enum Rating
{
    Low,
    Medium,
    High,
}

/// <summary>El tweak no se puede aplicar en este equipo (p. ej. no hay HPET). No es un fallo del programa.</summary>
public sealed class TweakNotApplicableException : Exception
{
    public TweakNotApplicableException(string message) : base(message)
    {
    }
}

/// <summary>
/// Contrato de toda optimización: consultar el estado real (IsActive), aplicar y revertir.
/// Los textos (nombre y descripción con el impacto real) viven en los diccionarios de idioma
/// con las claves Tweak.{Id}.Name y Tweak.{Id}.Desc.
/// </summary>
public abstract class TweakBase
{
    protected TweakBase(string id, TweakCategory category, Rating impact, Rating risk, bool requiresReboot)
    {
        Id = id;
        Category = category;
        Impact = impact;
        Risk = risk;
        RequiresReboot = requiresReboot;
        Recommended = risk == Rating.Low;
    }

    public string Id { get; }
    public TweakCategory Category { get; }
    public Rating Impact { get; }
    public Rating Risk { get; }
    public bool RequiresReboot { get; }

    /// <summary>Entra en el cálculo del nivel de optimización y en las recomendaciones del panel.</summary>
    public bool Recommended { get; init; }

    public string NameKey => $"Tweak.{Id}.Name";
    public string DescriptionKey => $"Tweak.{Id}.Desc";

    /// <summary>true si el sistema ya está en el estado optimizado (lee el estado REAL, no una bandera guardada).</summary>
    public abstract bool IsActive();

    /// <summary>Aplica la optimización guardando antes el valor original. Lanza excepción si falla.</summary>
    public abstract void Apply();

    /// <summary>Deshace la optimización restaurando el valor original (o el de fábrica si no hay copia).</summary>
    public abstract void Revert();
}
