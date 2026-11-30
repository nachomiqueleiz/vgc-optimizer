@echo off
setlocal EnableExtensions
title VGC Optimizer - Publicar version
cd /d "%~dp0"
rem Publica la version actual como una "Release" de GitHub para que las apps instaladas puedan actualizarse solas.
rem Requisitos: GitHub CLI (winget install GitHub.cli), haber hecho "gh auth login" y que el repositorio sea PUBLICO.
rem Uso:  publicar-version.bat usuario/repositorio "Notas de esta version"
if "%~1"=="" (
    echo Uso: publicar-version.bat usuario/repositorio "Notas de esta version"
    pause
    exit /b 1
)
where gh >nul 2>&1
if errorlevel 1 (
    echo [ERROR] Falta GitHub CLI: winget install GitHub.cli   y despues:  gh auth login
    pause
    exit /b 1
)
set "APPVER=1.1.0"
for /f "delims=" %%v in ('dotnet msbuild "%~dp0WinForge.csproj" -getProperty:Version -nologo') do set "APPVER=%%v"
set "SETUP=%~dp0installer\Output\VGCOptimizer-Setup.exe"
if not exist "%SETUP%" (
    echo [ERROR] No existe %SETUP%. Ejecuta antes build-installer.bat
    pause
    exit /b 1
)
echo Publicando la version %APPVER% en %~1 ...
gh release create "v%APPVER%" "%SETUP%" --repo "%~1" --title "VGC Optimizer %APPVER%" --notes "%~2"
if errorlevel 1 (
    echo [ERROR] No se pudo publicar. Revisa los mensajes anteriores.
    pause
    exit /b 1
)
echo.
echo Listo: las apps con "%~1" configurado veran la version %APPVER% como actualizacion.
pause
exit /b 0
