using CommunityToolkit.Mvvm.ComponentModel;
using WinForge.Localization;

namespace WinForge.ViewModels;

/// <summary>
/// Base de los view-models con texto traducible: al cambiar de idioma se notifican TODAS las propiedades
/// (PropertyChanged con nombre vacío), así los textos calculados con <see cref="T(string)"/> se actualizan al instante.
/// Las instancias se registran con referencia débil: los view-models efímeros (tarjetas, recomendaciones…)
/// no quedan retenidos por el evento estático de idioma.
/// </summary>
public abstract class LocalizedObject : ObservableObject
{
    private static readonly List<WeakReference<LocalizedObject>> Instances = new();

    static LocalizedObject()
    {
        LocalizationManager.LanguageChanged += (_, _) => NotifyAll();
    }

    protected LocalizedObject()
    {
        lock (Instances)
            Instances.Add(new WeakReference<LocalizedObject>(this));
    }

    protected virtual void OnLanguageChanged() => OnPropertyChanged(string.Empty);

    protected static string T(string key) => LocalizationManager.T(key);

    protected static string T(string key, params object?[] args) => LocalizationManager.T(key, args);

    private static void NotifyAll()
    {
        List<LocalizedObject> alive = new();
        lock (Instances)
        {
            Instances.RemoveAll(reference => !reference.TryGetTarget(out _));
            foreach (var reference in Instances)
            {
                if (reference.TryGetTarget(out var target))
                    alive.Add(target);
            }
        }

        foreach (var instance in alive)
            instance.OnLanguageChanged();
    }
}
