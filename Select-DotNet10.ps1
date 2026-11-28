[CmdletBinding()]
param([Parameter(Mandatory)][string] $Evidence)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$versions = @(
    dotnet --list-sdks | ForEach-Object {
        if ($_ -match '^(10\.0\.[0-9]+)\s') { [version]$Matches[1] }
    } | Sort-Object -Descending
)
if (-not $versions) { throw 'A stable .NET 10 SDK was not installed.' }
$expected = $versions[0].ToString()
@{ sdk = @{ version = $expected; rollForward = 'disable' } } | ConvertTo-Json -Depth 3 |
    Set-Content -LiteralPath './global.json' -Encoding utf8
$actual = dotnet --version
if ($actual -ne $expected) { throw "Unexpected .NET SDK version $actual." }
$destination = [IO.Path]::GetFullPath($Evidence)
$null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($destination))
@{ expected = $expected; actual = $actual; workspaceSdkManifestOutsideSource = $true } |
    ConvertTo-Json | Set-Content -LiteralPath $destination -Encoding utf8
