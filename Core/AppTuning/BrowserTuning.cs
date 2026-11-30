using System.IO;
using WinForge.Core.Common;
using WinForge.Core.Tweaks;

namespace WinForge.Core.AppTuning;

/// <summary>Un navegador basado en Chromium instalado en este equipo, con las políticas de empresa que usa para sus ajustes.</summary>
public sealed record BrowserInfo(string Key, string Name, string PolicyKey, string ExePath);

/// <summary>Una opción de rendimiento de un navegador (se aplica como política del registro y se revierte con la copia del valor original).</summary>
public sealed class BrowserOption
{
    public BrowserOption(BrowserInfo browser, string id, string policyName, uint value)
    {
        Browser = browser;
        Id = id;
        Tweak = new RegistryTweak($"App.{browser.Key}.{id}", TweakCategory.Services, Rating.Low, Rating.Low, false,
            RegValue.Lm(browser.PolicyKey, policyName, value));
    }

    public BrowserInfo Browser { get; }
    public string Id { get; }

    /// <summary>Usa el mismo mecanismo de copia y restauración que los tweaks: «revertir» devuelve el valor que había antes (o lo borra).</summary>
    public RegistryTweak Tweak { get; }
}

/// <summary>
/// Chrome, Edge y Brave leen sus ajustes de empresa de unas claves de política del registro. Con eso se puede apagar lo que gasta recursos
/// aunque el navegador esté cerrado: que siga corriendo en segundo plano, que se precargue al arrancar Windows y (opcional) la aceleración por
/// hardware. Efecto secundario real: el navegador muestra «Administrado por tu organización» mientras haya políticas aplicadas.
/// </summary>
public static class BrowserTuning
{
    public static List<BrowserInfo> Find()
    {
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        var candidates = new[]
        {
            new BrowserInfo("Chrome", "Google Chrome", @"SOFTWARE\Policies\Google\Chrome", Path.Combine(pf, @"Google\Chrome\Application\chrome.exe")),
            new BrowserInfo("Chrome", "Google Chrome", @"SOFTWARE\Policies\Google\Chrome", Path.Combine(pf86, @"Google\Chrome\Application\chrome.exe")),
            new BrowserInfo("Chrome", "Google Chrome", @"SOFTWARE\Policies\Google\Chrome", Path.Combine(local, @"Google\Chrome\Application\chrome.exe")),
            new BrowserInfo("Edge", "Microsoft Edge", @"SOFTWARE\Policies\Microsoft\Edge", Path.Combine(pf86, @"Microsoft\Edge\Application\msedge.exe")),
            new BrowserInfo("Edge", "Microsoft Edge", @"SOFTWARE\Policies\Microsoft\Edge", Path.Combine(pf, @"Microsoft\Edge\Application\msedge.exe")),
            new BrowserInfo("Brave", "Brave", @"SOFTWARE\Policies\BraveSoftware\Brave", Path.Combine(pf, @"BraveSoftware\Brave-Browser\Application\brave.exe")),
            new BrowserInfo("Brave", "Brave", @"SOFTWARE\Policies\BraveSoftware\Brave", Path.Combine(pf86, @"BraveSoftware\Brave-Browser\Application\brave.exe")),
            new BrowserInfo("Brave", "Brave", @"SOFTWARE\Policies\BraveSoftware\Brave", Path.Combine(local, @"BraveSoftware\Brave-Browser\Application\brave.exe")),
        };

        return candidates.Where(b => File.Exists(b.ExePath)).GroupBy(b => b.Key).Select(g => g.First()).ToList();
    }

    public static List<BrowserOption> OptionsFor(BrowserInfo browser) => new()
    {
        new BrowserOption(browser, "Background", "BackgroundModeEnabled", 0),
        new BrowserOption(browser, "Startup", "StartupBoostEnabled", 0),
        new BrowserOption(browser, "HwAccel", "HardwareAccelerationModeEnabled", 0),
    };
}
