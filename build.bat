@echo off
setlocal EnableExtensions
title VGC Optimizer - Build
cd /d "%~dp0"

echo ==================================================
echo  VGC Optimizer - compilacion y publicacion (1 clic)
echo ==================================================
echo.

where dotnet >nul 2>&1
if errorlevel 1 (
    echo [ERROR] No se encontro "dotnet". Instala el SDK de .NET 8 o superior:
    echo         https://dotnet.microsoft.com/download/dotnet/8.0
    echo.
    pause
    exit /b 1
)

rem El .exe resultante NO incluye el runtime (--self-contained false):
rem el equipo destino necesita ".NET 8 Desktop Runtime" (x64).
dotnet --list-runtimes | findstr /C:"Microsoft.WindowsDesktop.App 8." >nul 2>&1
if errorlevel 1 (
    echo [AVISO] No se detecto ".NET 8 Desktop Runtime" en este equipo.
    echo         Compilara igualmente, pero para EJECUTAR el .exe necesitaras instalarlo:
    echo         https://dotnet.microsoft.com/download/dotnet/8.0
    echo.
)

set "OUT=%~dp0dist"
if exist "%OUT%" rmdir /s /q "%OUT%"

echo [1/2] Restaurando y publicando...
dotnet publish "%~dp0WinForge.csproj" -r win-x64 -c Release -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true --self-contained false -o "%OUT%"
if errorlevel 1 (
    echo.
    echo [ERROR] La compilacion fallo. Revisa los mensajes anteriores.
    pause
    exit /b 1
)

echo.
echo [2/2] Listo.
echo       Ejecutable: %OUT%\VGCOptimizer.exe
echo       (pide permisos de Administrador al abrirse)
echo.
explorer "%OUT%"
pause
exit /b 0
