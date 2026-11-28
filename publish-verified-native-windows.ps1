[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $Repository,

    [Parameter(Mandatory)]
    [string] $InputReceipt,

    [Parameter(Mandatory)]
    [string] $Output
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Output)
if (Test-Path -LiteralPath $output) { throw "Choose a fresh publish directory: $output" }
$source = Get-Content -Raw -LiteralPath $InputReceipt | ConvertFrom-Json -AsHashtable
$dll = Get-Item -LiteralPath $env:RHWP_VERIFIED_NATIVE_DLL
if ($source.sourceRevision -ne $env:RHWP_SKIA_SOURCE -or $source.sourceTree -ne $env:RHWP_SKIA_TREE -or
    (Get-FileHash -Algorithm SHA256 -LiteralPath $dll.FullName).Hash -ne $source.nativeSha256) {
    throw 'The Native DLL does not match the verified source input.'
}

Push-Location -LiteralPath $Repository
try {
    $head = git rev-parse HEAD
    if ($head -ne $env:RHWP_APP_SOURCE -or (git rev-parse 'HEAD^{tree}') -ne $env:RHWP_APP_TREE) {
        throw 'Unexpected app source for the filtered publish.'
    }
    if (git status --porcelain '--untracked-files=no') { throw 'Tracked source is modified.' }
    $PSNativeCommandUseErrorActionPreference = $false
    $webExamples = git grep -in -e 'WebView2' -e 'rhwp-studio' -e 'wasm' -- 'apps/WinUI/*.cs' 'apps/WinUI/*.xaml' 'apps/WinUI/*.csproj'
    if ($LASTEXITCODE -ne 1) { throw "Unexpected web editor code or Git probe failure: $webExamples" }
    $PSNativeCommandUseErrorActionPreference = $true

    $publishArgs = @(
        'publish', 'apps/WinUI/Rhwp.WinUI.csproj', '-c', 'Release', '-r', 'win-x64',
        '--self-contained', 'true', '-p:Platform=x64', '-p:WindowsAppSDKSelfContained=true',
        '-p:EnableMsixTooling=true', '-p:IncludeAllContentForSelfExtract=true',
        '-p:PublishSingleFile=true', "-p:RhwpNativeDll=$($dll.FullName)", '-o', $output
    )
    dotnet @publishArgs
    $exe = Get-Item -LiteralPath (Join-Path $output 'Rhwp.WinUI.exe')
    $reader = [IO.BinaryReader]::new([IO.File]::OpenRead($exe.FullName))
    try {
        if ($reader.ReadUInt16() -ne 0x5A4D) { throw 'The published file has no MZ header.' }
        $reader.BaseStream.Position = 0x3C
        $reader.BaseStream.Position = $reader.ReadInt32()
        if ($reader.ReadUInt32() -ne 0x4550 -or $reader.ReadUInt16() -ne 0x8664) {
            throw 'The published file is not a Windows x64 PE executable.'
        }
    }
    finally {
        $reader.Dispose()
    }

    Copy-Item -LiteralPath 'LICENSE', 'THIRD_PARTY.md', 'THIRD_PARTY_LICENSES.md', 'licenses' -Destination $output -Recurse
    [ordered] @{
        sourceRevision = $head
        sourceTree = $env:RHWP_APP_TREE
        target = 'x86_64-pc-windows-msvc'
        nativeSourceRevision = $source.sourceRevision
        nativeSourceTree = $source.sourceTree
        nativeBuildRun = $env:RHWP_SKIA_RUN
        nativeSha256 = $source.nativeSha256
        nativeCapabilities = $source.nativeCapabilities
        nativeAcceptanceProfileOverrides = $source.acceptanceProfileOverrides
        executable = $exe.Name
        executableBytes = $exe.Length
        executableSha256 = (Get-FileHash -Algorithm SHA256 -LiteralPath $exe.FullName).Hash.ToLowerInvariant()
    } | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $output 'build-receipt.json') -Encoding utf8
}
finally {
    Pop-Location
}
