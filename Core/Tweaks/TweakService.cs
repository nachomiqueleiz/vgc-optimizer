using WinForge.Core.Common;
using WinForge.Localization;

namespace WinForge.Core.Tweaks;

public sealed record TweakResult(bool Success, string? Error, bool NotApplicable = false);

/// <summary>Aplica y revierte tweaks con verificación posterior y registro en el log de cambios.</summary>
public sealed class TweakService
{
    public IReadOnlyList<TweakBase> All { get; } = TweakCatalog.Create();

    public TweakBase? Find(string id) => All.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.Ordinal));

    public bool SafeIsActive(TweakBase tweak)
    {
        try
        {
            return tweak.IsActive();
        }
        catch (Exception ex)
        {
            ChangeLog.Warning(LocalizationManager.T("Log.StateReadFailed", DisplayName(tweak), ex.Message));
            return false;
        }
    }

    /// <summary>true si WinForge modificó este tweak (hay copia del estado original).</summary>
    public bool HasBackup(TweakBase tweak) => OriginalStore.Has(tweak.Id);

    public TweakResult Apply(TweakBase tweak)
    {
        try
        {
            tweak.Apply();

            if (!tweak.IsActive())
            {
                var message = LocalizationManager.T("Log.VerifyFailed");
                ChangeLog.Error(LocalizationManager.T("Log.ApplyFailed", DisplayName(tweak), message));
                return new TweakResult(false, message);
            }

            ChangeLog.Info(LocalizationManager.T("Log.Applied", DisplayName(tweak)));
            return new TweakResult(true, null);
        }
        catch (TweakNotApplicableException ex)
        {
            ChangeLog.Warning(LocalizationManager.T("Log.NotApplicable", DisplayName(tweak), ex.Message));
            return new TweakResult(false, ex.Message, NotApplicable: true);
        }
        catch (Exception ex)
        {
            ChangeLog.Error(LocalizationManager.T("Log.ApplyFailed", DisplayName(tweak), ex.Message));
            return new TweakResult(false, ex.Message);
        }
    }

    public TweakResult Revert(TweakBase tweak)
    {
        try
        {
            tweak.Revert();
            ChangeLog.Info(LocalizationManager.T("Log.Reverted", DisplayName(tweak)));
            return new TweakResult(true, null);
        }
        catch (Exception ex)
        {
            ChangeLog.Error(LocalizationManager.T("Log.RevertFailed", DisplayName(tweak), ex.Message));
            return new TweakResult(false, ex.Message);
        }
    }

    /// <summary>Revierte todo lo que WinForge modificó (los tweaks con copia del original). Devuelve cuántos se revirtieron.</summary>
    public int RevertAllModified()
    {
        var reverted = 0;
        foreach (var tweak in All.Where(HasBackup).ToList())
        {
            if (Revert(tweak).Success)
                reverted++;
        }

        return reverted;
    }

    private static string DisplayName(TweakBase tweak) => LocalizationManager.T(tweak.NameKey);
}
