[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$NativeDll,
    [Parameter(Mandatory)][string]$Evidence,
    [string]$Dotnet = 'dotnet',
    [string]$VerifiedPackageDirectory
)
$ErrorActionPreference='Stop'
if ($env:OS -ne 'Windows_NT') { throw 'Run the package check with the Windows SDK installed.' }
$repo=(Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\..')).Path
$dll=(Resolve-Path -LiteralPath $NativeDll).Path
$workingParent=[IO.Path]::GetTempPath()
if ($VerifiedPackageDirectory) {
    $destination=$ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($VerifiedPackageDirectory)
    $workingParent=[IO.Path]::GetDirectoryName($destination)
    if (!$workingParent -or ![IO.Directory]::Exists($workingParent) -or (Test-Path -LiteralPath $destination)) {
        throw 'Choose a new package directory under an existing parent.'
    }
}
$work=Join-Path $workingParent ('rhwp-msix-check-'+[guid]::NewGuid().ToString('N'))
$publish=Join-Path $work 'publish'
$report=[ordered]@{status='failed';stage='publish';nativeSha256=(Get-FileHash -LiteralPath $dll -Algorithm SHA256).Hash}
$null=[IO.Directory]::CreateDirectory($work)
function Entry-Hash($entry) {
    $stream=$entry.Open(); $sha=[Security.Cryptography.SHA256]::Create()
    try { return [BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-','') }
    finally { $stream.Dispose(); $sha.Dispose() }
}
try {
    & $Dotnet publish (Join-Path $repo 'apps\WinUI\Rhwp.WinUI.csproj') -c Release -r win-x64 --self-contained true `
        '-p:Platform=x64' '-p:WindowsAppSDKSelfContained=true' '-p:EnableMsixTooling=true' '-p:PublishSingleFile=false' `
        ('-p:RhwpNativeDll='+$dll) -o $publish
    if ($LASTEXITCODE -ne 0) { throw ('WinUI MSIX publish failed: '+$LASTEXITCODE) }
    $packager=Join-Path $repo 'apps\WinUI\Packaging\Build-Msix.ps1'
    $report.stage='pack'
    $outputs=@(& $packager -PublishDirectory $publish -OutputDirectory (Join-Path $work 'packages') -Publisher 'CN=RHWP Packaging Test' -Version '1.0.0.1' -Unsigned)
    $result=@($outputs | Where-Object { $_.PSObject.Properties['Package'] }) | Select-Object -Last 1
    if (!$result -or $result.Signed -or $result.Package -notlike '*.unsigned.msix') { throw 'Expected an explicitly unsigned test package.' }
    $package=$result.Package; $directory=Split-Path -LiteralPath $package
    $report.stage='verify bundle'
    $digest=(Get-FileHash -LiteralPath $package -Algorithm SHA256).Hash
    $metadata=Get-Content -LiteralPath (Join-Path $directory 'install-manifest.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($digest -cne $result.Sha256 -or $metadata.sha256 -cne $digest -or $metadata.signed -or
        [IO.File]::ReadAllText($package+'.sha256').Trim() -cne ($digest+'  '+[IO.Path]::GetFileName($package))) {
        throw 'Package checksum or installation manifest mismatch.'
    }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive=[IO.Compression.ZipFile]::OpenRead($package)
    try {
        foreach ($name in @('AppxManifest.xml','AppxBlockMap.xml','[Content_Types].xml','Assets/Logo44.png','Assets/Logo50.png','Assets/Logo150.png',
            'Rhwp.WinUI.exe','rhwp_native_ffi.dll','Rhwp.WinUI.runtimeconfig.json')) {
            $entry=$archive.GetEntry($name)
            if (!$entry -or !$entry.Length) { throw ('Required package entry is missing: '+$name) }
        }
        $publishedXaml=@(Get-ChildItem -LiteralPath $publish -File | Where-Object { $_.Name -ieq 'Microsoft.UI.Xaml.dll' })
        $packagedXaml=@($archive.Entries | Where-Object { $_.FullName -ieq 'Microsoft.UI.Xaml.dll' })
        if ($publishedXaml.Count -ne 1 -or $packagedXaml.Count -ne 1 -or !$packagedXaml[0].Length) {
            throw 'Expected one XAML runtime in the publish output and the MSIX root.'
        }
        $report.xamlRuntime=$packagedXaml[0].FullName
        $report.xamlSha256=Entry-Hash $packagedXaml[0]
        if ($report.xamlSha256 -cne (Get-FileHash -LiteralPath $publishedXaml[0].FullName -Algorithm SHA256).Hash) {
            throw 'The package changed the published XAML runtime.'
        }
        if ($archive.GetEntry('AppxSignature.p7x')) { throw 'The packaging fixture unexpectedly contains a signature.' }
        if ((Entry-Hash ($archive.GetEntry('rhwp_native_ffi.dll'))) -cne $report.nativeSha256 -or
            (Entry-Hash ($archive.GetEntry('Rhwp.WinUI.exe'))) -cne (Get-FileHash (Join-Path $publish 'Rhwp.WinUI.exe') -Algorithm SHA256).Hash) {
            throw 'The package changed the native DLL or app executable.'
        }
        $reader=New-Object IO.StreamReader($archive.GetEntry('AppxManifest.xml').Open())
        try { [xml]$manifest=$reader.ReadToEnd() } finally { $reader.Dispose() }
        $identity=$manifest.DocumentElement.SelectSingleNode('*[local-name()="Identity"]')
        if (!$identity -or $identity.GetAttribute('Name') -cne 'Rhwp.WinUI' -or $identity.GetAttribute('Publisher') -cne $metadata.publisher -or
            $identity.GetAttribute('Version') -cne $metadata.version -or $identity.GetAttribute('ProcessorArchitecture') -cne 'x64') { throw 'Package identity mismatch.' }
        $types=@($manifest.SelectNodes('//*[local-name()="FileType"]') | ForEach-Object { $_.InnerText })
        if ($types -cnotcontains '.hwp' -or $types -cnotcontains '.hwpx' -or $types -cnotcontains '.pdf') { throw 'RHWP file associations are missing.' }
    }
    finally { $archive.Dispose() }
    $refused=$false
    try { & (Join-Path $directory 'Install-Rhwp.ps1') }
    catch { if (!$_.Exception.Message.Contains('서명된 RHWP 설치 정보')) { throw }; $refused=$true }
    if (!$refused) { throw 'The first-install helper accepted an unsigned validation package.' }
    $report.packageSha256=$digest; $report.packageBytes=(Get-Item -LiteralPath $package).Length
    $report.packageFile=[IO.Path]::GetFileName($package); $report.fileTypes=$types; $report.unsignedRejected=$true
    if ($VerifiedPackageDirectory) {
        $report.stage='retain verified package'
        [IO.Directory]::Move($directory,$destination)
    }
    $report.status='passed'; $report.stage='complete'
}
catch { $report.error=$_.Exception.Message; throw }
finally {
    [IO.File]::WriteAllText($Evidence,($report | ConvertTo-Json -Depth 5),(New-Object Text.UTF8Encoding($false)))
    Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
}
