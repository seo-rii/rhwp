[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $Repository,
    [Parameter(Mandatory)][string] $Output,
    [Parameter(Mandatory)][string] $Baseline,
    [Parameter(Mandatory)][string] $Evidence
)

$ErrorActionPreference = 'Stop'
$assetsPath = Join-Path $Repository 'apps/WinUI/obj/project.assets.json'
$assets = Get-Content -Raw -LiteralPath $assetsPath | ConvertFrom-Json -AsHashtable
$nonEditor = 'Microsoft\.WindowsAppSDK(?:/|\.(?:AI|ML|Search|Widgets)/)|Microsoft\.Windows\.AI\.MachineLearning/'
$optIns = @($assets.libraries.Keys | Where-Object { $_ -match $nonEditor })
$componentNames = @($assets.libraries.Keys | Where-Object { $_ -match '^Microsoft\.WindowsAppSDK\.' } | Sort-Object)
$bundleRoot = Join-Path $env:RUNNER_TEMP 'rhwp-native-launch/bundle'
$bundleFiles = @(Get-ChildItem -LiteralPath $bundleRoot -Recurse -File)
$optionalPayload = @($bundleFiles | Where-Object { $_.Name -match
    'onnxruntime|directml|Microsoft\.Windows\.(AI|Search|Widgets)|Windows\.AI\.MachineLearning' } |
    Select-Object -ExpandProperty Name -Unique)
$before = (Get-Item -LiteralPath (Join-Path $Baseline 'Rhwp.WinUI.exe')).Length
$after = (Get-Item -LiteralPath (Join-Path $Output 'Rhwp.WinUI.exe')).Length
[ordered] @{
    sourceRevision = $env:RHWP_APP_SOURCE
    previousExeBytes = $before
    currentExeBytes = $after
    exeBytesSaved = $before - $after
    newExtractedBytes = ($bundleFiles | Measure-Object -Property Length -Sum).Sum
    newExtractedFileCount = $bundleFiles.Count
    windowsAppSdkPackages = $componentNames
    optionalPackages = $optIns
    optionalExtractedLibraryNames = $optionalPayload
} | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $Evidence 'package-footprint.json') -Encoding utf8
if ($optIns -or $optionalPayload) { throw "Unexpected optional SDK packages/files: $optIns $optionalPayload" }
if ($after -ge $before) { throw 'The granular WinUI package did not reduce standalone executable size.' }
