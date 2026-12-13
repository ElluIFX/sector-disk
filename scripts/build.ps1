param(
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Release',
    [switch]$Publish
)
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path $PSScriptRoot -Parent
$appProject = Join-Path $projectRoot 'src/Sector.App/Sector.App.csproj'
$buildRoot = Join-Path $projectRoot 'build'
$outputDir = Join-Path $buildRoot 'output'
$publishStage = $null

Get-Process -Name 'Sector' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 250

try {
    & (Join-Path $PSScriptRoot 'build-native.ps1') -Configuration $Configuration
    if (-not $Publish) {
        & dotnet build $appProject -c $Configuration -p:Platform=x64 -p:SkipNativeBuild=true
        if ($LASTEXITCODE -ne 0) { throw 'Application build failed.' }
        $builtDir = Join-Path $buildRoot ("bin/Sector.App/" + $Configuration.ToLowerInvariant() + "_win-x64")
        if (-not (Test-Path -LiteralPath (Join-Path $builtDir 'Sector.exe'))) {
            $builtDir = (Get-ChildItem -Path (Join-Path $buildRoot 'bin/Sector.App') -Filter 'Sector.exe' -Recurse | Sort-Object LastWriteTime -Descending | Select-Object -First 1).DirectoryName
        }
        if (-not $builtDir -or -not (Test-Path -LiteralPath (Join-Path $builtDir 'Sector.exe'))) {
            throw 'Built Sector.exe could not be located under build/bin.'
        }
        if (Test-Path -LiteralPath $outputDir) { Remove-Item -LiteralPath $outputDir -Recurse -Force }
        New-Item -ItemType Directory -Path $outputDir -Force | Out-Null
        Copy-Item -Path (Join-Path $builtDir '*') -Destination $outputDir -Recurse -Force
        $executable = Join-Path $outputDir 'Sector.exe'
        [pscustomobject]@{ Executable = $executable; Configuration = $Configuration; Bytes = (Get-Item -LiteralPath $executable).Length }
    }
    if ($Publish) {
        $publishStage = Join-Path $buildRoot ('publish-stage/' + [Guid]::NewGuid().ToString('N'))
        & dotnet publish $appProject -c $Configuration -p:Platform=x64 -p:SkipNativeBuild=true -p:PublishProfile=SingleFile --self-contained true -o $publishStage
        if ($LASTEXITCODE -ne 0) { throw 'Application publish failed.' }
        $publishedFiles = @(Get-ChildItem -LiteralPath $publishStage -Force)
        if ($publishedFiles.Count -ne 1 -or $publishedFiles[0].Name -ne 'Sector.exe' -or $publishedFiles[0].PSIsContainer) {
            throw 'The single-file publish contains unexpected external files.'
        }
        $releaseDir = Join-Path $buildRoot 'release'
        New-Item -ItemType Directory -Path $releaseDir -Force | Out-Null
        $executable = Join-Path $releaseDir 'Sector.exe'
        Copy-Item -LiteralPath $publishedFiles[0].FullName -Destination $executable -Force
        $archive = Join-Path $releaseDir 'Sector-win-x64.zip'
        Compress-Archive -LiteralPath $executable -DestinationPath $archive -CompressionLevel Optimal -Force
        [pscustomobject]@{ Executable = $executable; Archive = $archive; Bytes = (Get-Item -LiteralPath $executable).Length }
    }
} finally {
    if ($publishStage -and (Test-Path -LiteralPath $publishStage)) {
        Remove-Item -LiteralPath $publishStage -Recurse -Force
    }
}
