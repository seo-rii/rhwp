# Installs only a trusted signed package. No certificate is imported or trusted by this script.
[CmdletBinding()]
param([string]$Manifest, [switch]$Launch)
$ErrorActionPreference = 'Stop'
if (!$Manifest) { $Manifest = Join-Path $PSScriptRoot 'install-manifest.json' }
$metadata = Get-Content -LiteralPath $Manifest -Raw -Encoding UTF8 | ConvertFrom-Json
if ($metadata.schema -ne 1 -or !$metadata.signed -or $metadata.name -cne 'Rhwp.WinUI' -or $metadata.file -notmatch '^rhwp-winui-[0-9]+\.[0-9]+\.[0-9]+\.[0-9]+-x64\.msix$' -or $metadata.sha256 -notmatch '^[0-9A-Fa-f]{64}$' -or [IO.Path]::GetFileName($metadata.file) -cne $metadata.file) { throw '서명된 RHWP 설치 정보가 필요합니다.' }
$package = Join-Path (Split-Path -Parent (Resolve-Path -LiteralPath $Manifest).Path) $metadata.file
if ((Get-FileHash -LiteralPath $package -Algorithm SHA256).Hash -cne $metadata.sha256) { throw '패키지가 손상되었습니다. 다시 다운로드하세요.' }
$signature = Get-AuthenticodeSignature -LiteralPath $package
if ($signature.Status -ne 'Valid' -or $null -eq $signature.SignerCertificate -or $signature.SignerCertificate.Subject -cne $metadata.publisher -or $signature.SignerCertificate.Thumbprint -ine $metadata.certificateThumbprint) { throw '패키지의 서명을 신뢰할 수 없습니다. 인증서 또는 신뢰 루트를 자동 설치하지 않습니다.' }
Add-Type -AssemblyName System.IO.Compression.FileSystem
$archive = [IO.Compression.ZipFile]::OpenRead($package)
try {
    $manifests = @($archive.Entries | Where-Object { $_.FullName -ieq 'AppxManifest.xml' })
    if ($manifests.Count -ne 1 -or $manifests[0].Length -gt 1048576) { throw '패키지 manifest가 올바르지 않습니다.' }
    $settings = New-Object Xml.XmlReaderSettings
    $settings.DtdProcessing=[Xml.DtdProcessing]::Prohibit; $settings.XmlResolver=$null; $settings.MaxCharactersInDocument=1048576
    $stream=$manifests[0].Open(); $reader=[Xml.XmlReader]::Create($stream,$settings)
    try { $xml=New-Object Xml.XmlDocument; $xml.XmlResolver=$null; $xml.Load($reader) }
    finally { $reader.Dispose(); $stream.Dispose() }
    $identity=$xml.DocumentElement.SelectSingleNode('*[local-name()="Identity"]')
    if ($identity.GetAttribute('Name') -cne $metadata.name -or $identity.GetAttribute('Publisher') -cne $metadata.publisher -or $identity.GetAttribute('Version') -cne $metadata.version -or $identity.GetAttribute('ProcessorArchitecture') -cne 'x64') { throw '설치 정보와 패키지 식별자가 다릅니다.' }
}
finally { $archive.Dispose() }
$current = @(Get-AppxPackage -Name 'Rhwp.WinUI')
if (@($current | Where-Object { $_.Publisher -cne $metadata.publisher -or $_.Version -ge [version]$metadata.version }).Count) { throw '다른 게시자 또는 같거나 더 새로운 버전이 설치되어 있습니다.' }
# MSIX deployment verifies manifest/signature binding and retains the prior install on transaction failure.
Add-AppxPackage -Path $package -ErrorAction Stop
$installed = @(Get-AppxPackage -Name 'Rhwp.WinUI' | Where-Object { $_.Publisher -ceq $metadata.publisher -and $_.Version -eq [version]$metadata.version })
if ($installed.Count -ne 1) { throw '설치 결과를 확인할 수 없습니다.' }
if ($Launch) { Start-Process -FilePath ([IO.Path]::Combine([Environment]::GetFolderPath([Environment+SpecialFolder]::Windows), 'explorer.exe')) -ArgumentList ('shell:AppsFolder\'+$installed[0].PackageFamilyName+'!App') }
$installed[0] | Select-Object Name,Version,Publisher,PackageFullName
