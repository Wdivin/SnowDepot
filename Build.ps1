# Собирает программу одним файлом в папку Portable. Версия нужна только тестовым выпускам: 0.2.0.1 — это 0.2.0-rc.1.
param([version]$Version)
$ErrorActionPreference = 'Stop'
$properties = @()
if ($Version) { $properties += "-p:Version=$Version" }
dotnet publish (Join-Path $PSScriptRoot 'src/App/App.csproj') -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true `
    -p:DebugType=None -o (Join-Path $PSScriptRoot 'Portable') @properties
if ($LASTEXITCODE -ne 0) { throw 'Сборка не удалась.' }
