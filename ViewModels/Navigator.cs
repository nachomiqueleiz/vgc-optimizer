namespace WinForge.ViewModels;

/// <summary>Permite que cualquier vista pida ir a otra pestaña (botones "Ir a Ajustes", "Primeros pasos"…).</summary>
public static class Navigator
{
    /// <summary>La rellena MainViewModel; el argumento es la clave de la pestaña (Dashboard, Tweaks, Ram, Timer…).</summary>
    public static Action<string>? Go { get; set; }
}
