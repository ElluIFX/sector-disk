param(
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Debug'
)
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path $PSScriptRoot -Parent
$nativeSource = Join-Path $projectRoot 'native'
$nativeBuild = Join-Path $projectRoot 'build/native'
$cmakeCommand = Get-Command cmake -ErrorAction Stop
if (-not (Test-Path -LiteralPath (Join-Path $nativeBuild 'CMakeCache.txt'))) {
    & $cmakeCommand.Source -S $nativeSource -B $nativeBuild -G 'Visual Studio 18 2026' -A x64
    if ($LASTEXITCODE -ne 0) { throw 'Native CMake configuration failed.' }
}
& $cmakeCommand.Source --build $nativeBuild --config $Configuration --parallel
if ($LASTEXITCODE -ne 0) { throw 'Native build failed.' }
