@echo off
setlocal EnableExtensions
title VGC Optimizer - Instalador
cd /d "%~dp0"

echo ==================================================
echo  VGC Optimizer - crear el instalador (1 clic)
echo ==================================================
echo.

where dotnet >nul 2>&1
if errorlevel 1 (
    echo [ERROR] No se encontro "dotnet". Instala el SDK de .NET 8 o superior:
    echo         https://dotnet.microsoft.com/download/dotnet/8.0
    pause
    exit /b 1
)

rem Busca Inno Setup (programa gratuito que genera el asistente de instalacion).
set "ISCC="
if exist "%LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe" set "ISCC=%LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe"
if exist "%ProgramFiles(x86)%\Inno Setup 6\ISCC.exe" set "ISCC=%ProgramFiles(x86)%\Inno Setup 6\ISCC.exe"
if exist "%ProgramFiles%\Inno Setup 6\ISCC.exe" set "ISCC=%ProgramFiles%\Inno Setup 6\ISCC.exe"
if not defined ISCC (
    echo [ERROR] No se encontro Inno Setup 6. Instalalo con:
    echo         winget install JRSoftware.InnoSetup
    pause
    exit /b 1
)

echo [1/2] Publicando la version autocontenida ^(incluye .NET, no hay que instalar nada mas^)...
if exist "%~dp0dist-standalone" rmdir /s /q "%~dp0dist-standalone"
dotnet publish "%~dp0WinForge.csproj" -r win-x64 -c Release --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o "%~dp0dist-standalone"
if errorlevel 1 (
    echo.
    echo [ERROR] La compilacion fallo. Revisa los mensajes anteriores.
    pause
    exit /b 1
)

echo.
echo [2/2] Creando el asistente de instalacion...
set "APPVER=1.1.0"
for /f "delims=" %%v in ('dotnet msbuild "%~dp0WinForge.csproj" -getProperty:Version -nologo') do set "APPVER=%%v"
echo Version de la app: %APPVER%
"%ISCC%" /DAppVersion=%APPVER% "%~dp0installer\VGCOptimizer.iss"
if errorlevel 1 (
    echo.
    echo [ERROR] No se pudo crear el instalador.
    pause
    exit /b 1
)

echo.
echo Listo. Instalador: %~dp0installer\Output\VGCOptimizer-Setup.exe
echo Es el unico archivo que tienes que pasarles a tus amigos.
echo.
explorer "%~dp0installer\Output"
pause
exit /b 0
