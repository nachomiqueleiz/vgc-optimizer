# Compila Vencord (fijado a un commit probado) con los plugins propios de la carpeta "plugin"
# y copia el resultado a "bundle", que es lo que WinForge.csproj incrusta en VGCOptimizer.exe.
# Requisitos: git, Node.js y acceso a internet. No hace falta tener pnpm: se usa con npx.
#
# Para actualizar Vencord: cambia $Commit por otro commit de https://github.com/Vendicated/Vencord y vuelve a ejecutar.
# Vencord es GPL-3.0: el código de nuestros plugins está en "plugin" y las licencias de terceros van en bundle\*.LEGAL.txt.

$ErrorActionPreference = 'Stop'
$Commit = 'ff5810de5ac334c912321d7528d6d923d28c2db5'

$here   = Split-Path -Parent $MyInvocation.MyCommand.Path
$work   = Join-Path $env:TEMP 'vgc-vencord-build'
$bundle = Join-Path $here 'bundle'

function Step($text) { Write-Host "`n== $text" -ForegroundColor Cyan }
function Run($exe, [string[]]$arguments) {
    & $exe @arguments
    if ($LASTEXITCODE -ne 0) { throw "$exe $($arguments -join ' ') fallo (codigo $LASTEXITCODE)" }
}

Step "Descargando Vencord ($($Commit.Substring(0, 10)))"
if (Test-Path $work) { Remove-Item $work -Recurse -Force }
New-Item -ItemType Directory $work | Out-Null
Push-Location $work
try {
    Run git @('init', '-q')
    Run git @('remote', 'add', 'origin', 'https://github.com/Vendicated/Vencord.git')
    Run git @('fetch', '--depth', '1', '-q', 'origin', $Commit)
    Run git @('checkout', '-q', 'FETCH_HEAD')

    Step 'Copiando los plugins propios'
    $userPlugins = Join-Path $work 'src\userplugins'
    New-Item -ItemType Directory $userPlugins -Force | Out-Null
    Copy-Item (Join-Path $here 'plugin\*') $userPlugins -Recurse -Force

    Step 'Instalando dependencias'
    Run npx @('-y', 'pnpm@latest', 'install', '--frozen-lockfile')

    Step 'Compilando (sin actualizador propio: las actualizaciones las hace VGC Optimizer)'
    Run npx @('-y', 'pnpm@latest', 'build', '--disable-updater')

    Step 'Copiando a bundle'
    if (Test-Path $bundle) { Remove-Item $bundle -Recurse -Force }
    New-Item -ItemType Directory $bundle | Out-Null
    foreach ($name in 'patcher.js', 'preload.js', 'renderer.js', 'renderer.css', 'patcher.js.LEGAL.txt', 'renderer.js.LEGAL.txt') {
        $src = Join-Path $work "dist\$name"
        if (-not (Test-Path $src)) { throw "Falta dist\$name tras compilar" }

        # Los mapas de origen (.map) no se incluyen: pesan ~3 MB cada uno y solo sirven para depurar.
        Copy-Item $src (Join-Path $bundle $name)
    }

    foreach ($plugin in Get-ChildItem (Join-Path $here 'plugin') -Directory) {
        $needle = $plugin.Name.Substring(0, 1).ToUpper() + $plugin.Name.Substring(1)
        if (-not (Select-String -Path (Join-Path $bundle 'renderer.js') -Pattern $needle -Quiet)) {
            throw "El plugin $needle no aparece en renderer.js"
        }
    }
}
finally {
    Pop-Location
}

Step 'Listo'
Get-ChildItem $bundle | ForEach-Object { '{0,-24} {1,10:N0} bytes' -f $_.Name, $_.Length }
Write-Host "`nAhora recompila VGC Optimizer (build.bat / build-installer.bat)." -ForegroundColor Green
