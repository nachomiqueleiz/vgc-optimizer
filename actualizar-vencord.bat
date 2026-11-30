@echo off
setlocal EnableExtensions
title VGC Optimizer - Vencord con plugins
cd /d "%~dp0"

echo ==================================================
echo  Compilar Vencord con los plugins propios (1 clic)
echo ==================================================
echo.

where git >nul 2>&1
if errorlevel 1 (
    echo [ERROR] No se encontro "git": https://git-scm.com/download/win
    pause
    exit /b 1
)
where node >nul 2>&1
if errorlevel 1 (
    echo [ERROR] No se encontro "node": https://nodejs.org
    pause
    exit /b 1
)

powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Vencord\build-vencord.ps1"
if errorlevel 1 (
    echo.
    echo [ERROR] No se pudo compilar Vencord. Revisa los mensajes anteriores.
    pause
    exit /b 1
)

pause
exit /b 0
