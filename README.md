# VGC Optimizer

Optimizador de Windows (C# / .NET 8 / WPF), tema oscuro, interfaz ES/EN con cambio en caliente.

## Compilar

Doble clic en `build.bat` (requiere el SDK de .NET 8 o superior). Genera `dist\VGCOptimizer.exe`,
un único ejecutable portable. En el equipo donde se ejecute hace falta el *.NET 8 Desktop Runtime* (x64).
Por defecto la app se reinicia sola con permisos de Administrador (Ajustes → "Abrir siempre como administrador").
Para depurar sin elevar: `VGCOptimizer.exe --no-elevate`.

## Instalador para compartir

Doble clic en `build-installer.bat` (necesita el SDK de .NET 8 e Inno Setup 6: `winget install JRSoftware.InnoSetup`).
Genera `installer\Output\VGCOptimizer-Setup.exe`: un asistente de instalación (español/inglés) que lleva .NET incluido,
crea los accesos directos, ofrece iniciar con Windows y deja un desinstalador. Es el único archivo que hay que pasar.

## Funciones

| Pestaña | Qué hace |
|---|---|
| Panel | Estado general, nivel de optimización, recomendaciones y "Primeros pasos" |
| Monitor | CPU por núcleo, RAM, GPU, disco y red en tiempo real |
| Tweaks | 70 optimizaciones reversibles (kernel, red, GPU, servicios, energía, interfaz, privacidad, almacenamiento) |
| Modo Juego | Detecta tus juegos y optimiza el PC solo mientras juegas; restaura todo al cerrar |
| Perfiles | Gaming, Productividad, Máximo, Todo activado, Windows Stock y perfiles propios (.json) |
| RAM | Limpieza manual, periódica e inteligente de Standby List / working sets |
| Timer | Resolución del temporizador, auto-ajuste del delta de Sleep(1) y modo global |
| Procesos | Reglas permanentes (prioridad, núcleos, modo eficiencia) y equilibrio automático de CPU |
| Inicio de Windows | Activar/desactivar programas de inicio (sin borrar nada) |
| Red y DNS | Ping/jitter en vivo y test de DNS con cambio de un clic |
| Limpieza de disco | Temporales y cachés + buscador de archivos grandes |
| Apps de Windows | Desinstalar aplicaciones de Microsoft Store sobrantes |
| Ajustes | Idioma, segundo plano (X y minimizar → bandeja), inicio con Windows, punto de restauración, registro |

Al cerrar o minimizar, VGC Optimizer se oculta en la bandeja y sigue trabajando; mientras está oculto se detienen todos los
sondeos de la interfaz y se libera memoria.

## Estructura

| Carpeta | Contenido |
|---|---|
| `Localization/` | `Strings.es.xaml`, `Strings.en.xaml`, `LocalizationManager` (cambio de idioma en caliente) |
| `Core/Memory/` | Motor de RAM: P/Invoke a ntdll/psapi, limpieza manual, periódica e inteligente |
| `Core/Tweaks/` | `TweakBase` (IsActive / Apply / Revert), tipos de tweak y `TweakCatalog` (26 optimizaciones) |
| `Core/Profiles/` | Perfiles Gaming / Productividad / Windows Stock + perfiles de usuario en JSON |
| `Core/Common/` | Registro, procesos, copia del estado original (`OriginalStore`), log de cambios |
| `Core/Platform/` | Métricas del sistema, puntos de restauración, barra de título oscura |
| `ViewModels/`, `Views/`, `Themes/` | Interfaz (MVVM con CommunityToolkit.Mvvm) |

## Datos del usuario (`%AppData%\VGC Optimizer`)

* `settings.json` – idioma, perfil activo, configuración del motor de RAM
* `originals.json` – estado original de cada tweak modificado (permite revertir con exactitud)
* `profiles\*.json` – perfiles de usuario
* `changes.log` – registro de cambios

## Cómo añadir un tweak

1. Añadir una línea en `Core/Tweaks/TweakCatalog.cs` (`RegistryTweak`, `BcdTweak`, `ServiceTweak`, `ScheduledTaskTweak`…).
2. Añadir `Tweak.<Id>.Name` y `Tweak.<Id>.Desc` en `Strings.es.xaml` y `Strings.en.xaml`.
3. (Opcional) incluir su Id en un perfil integrado en `Core/Profiles/ProfileService.cs`.
