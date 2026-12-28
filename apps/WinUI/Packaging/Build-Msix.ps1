<#
.SYNOPSIS
Creates an MSIX from the existing self-contained WinUI publish output.
.EXAMPLE
.\Build-Msix.ps1 -PublishDirectory C:\build\winui -OutputDirectory C:\build\signed -Publisher 'CN=Your publisher' -Version 1.0.0.1 -CertificateThumbprint <40-hex-thumbprint>
.EXAMPLE
.\Build-Msix.ps1 -PublishDirectory C:\build\winui -OutputDirectory C:\build\unsigned -Publisher 'CN=Your publisher' -Version 1.0.0.1 -Unsigned
.NOTES
Requires makeappx.exe and signtool.exe from the Windows SDK. The signing certificate
must already be in CurrentUser\My with its private key and a code-signing EKU.
The script does not create certificates, import private keys, or change trust roots.
Unsigned output is for packaging validation and cannot enter the app update feed.
Publish the signed .msix and its .sha256 together as official GitHub release assets.
Each version has its own output directory containing Install-Rhwp.ps1 and install-manifest.json.
No release, workflow or deployment is created by these scripts.
#>
# Package an existing self-contained publish directory. This script never installs certificates.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PublishDirectory,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [Parameter(Mandatory)][string]$Publisher,
    [Parameter(Mandatory)][version]$Version,
    [string]$PublisherDisplayName = 'RHWP',
    [ValidatePattern('^[0-9A-Fa-f]{40}$')][string]$CertificateThumbprint,
    [switch]$Unsigned,
    [string]$MakeAppx,
    [string]$SignTool,
    [uri]$TimestampUrl
)
$ErrorActionPreference = 'Stop'
if ($env:OS -ne 'Windows_NT') { throw 'Windows SDK가 설치된 Windows에서 실행하세요.' }
if ($Version.Revision -lt 0 -or @($Version.Major,$Version.Minor,$Version.Build,$Version.Revision | Where-Object { $_ -gt 65535 }).Count -ne 0) { throw 'MSIX 버전은 0~65535의 정수 네 개로 지정하세요.' }
if ([string]::IsNullOrWhiteSpace($Publisher) -or $Publisher.Length -gt 1024) { throw '서명 인증서 Subject와 동일한 Publisher를 지정하세요.' }
if ($Unsigned.IsPresent -eq ![string]::IsNullOrEmpty($CertificateThumbprint)) { throw '-Unsigned 또는 -CertificateThumbprint 중 하나를 지정하세요.' }
function Find-SdkTool([string]$Tool, [string]$Explicit) {
    if ($Explicit) { return (Resolve-Path -LiteralPath $Explicit).Path }
    $root = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
    $found = Get-ChildItem -LiteralPath $root -Directory | Sort-Object { try { [version]$_.Name } catch { [version]'0.0' } } -Descending |
        ForEach-Object { Join-Path $_.FullName ('x64\' + $Tool) } | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
    if (!$found) { throw ('Windows SDK 도구를 찾을 수 없습니다: ' + $Tool) }
    return $found
}
$MakeAppx = Find-SdkTool 'makeappx.exe' $MakeAppx
$certificate = $null
if (!$Unsigned) {
    $SignTool = Find-SdkTool 'signtool.exe' $SignTool
    $certificate = Get-Item -LiteralPath ('Cert:\CurrentUser\My\' + $CertificateThumbprint)
    if (!$certificate.HasPrivateKey -or $certificate.NotBefore -gt (Get-Date) -or $certificate.NotAfter -le (Get-Date) -or $certificate.Subject -cne $Publisher) { throw '인증서의 개인키, 유효 기간 또는 Publisher가 올바르지 않습니다.' }
    $codeSigning = @($certificate.Extensions | Where-Object { $_ -is [Security.Cryptography.X509Certificates.X509EnhancedKeyUsageExtension] } |
        ForEach-Object { $_.EnhancedKeyUsages } | Where-Object { $_.Value -eq '1.3.6.1.5.5.7.3.3' })
    if (!$codeSigning.Count) { throw '코드 서명 인증서가 필요합니다.' }
}
if ($TimestampUrl -and ($TimestampUrl.Scheme -ne 'https' -or !$TimestampUrl.IsDefaultPort -or $TimestampUrl.UserInfo)) { throw '타임스탬프 주소는 HTTPS 주소로 지정하세요.' }
$publish = (Resolve-Path -LiteralPath $PublishDirectory).Path
$destinationRoot = [IO.Path]::GetFullPath($OutputDirectory).TrimEnd([IO.Path]::DirectorySeparatorChar)
$publishRoot = $publish.TrimEnd([IO.Path]::DirectorySeparatorChar)
if ($destinationRoot -ieq $publishRoot -or $destinationRoot.StartsWith($publishRoot + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) { throw '출력 폴더는 publish 폴더 밖에 지정하세요.' }
if ((Get-Item -LiteralPath $publish -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw '링크가 아닌 실제 publish 폴더를 지정하세요.' }
foreach ($reserved in @('AppxManifest.xml','AppxSignature.p7x','AppxBlockMap.xml','[Content_Types].xml')) {
    if (Test-Path -LiteralPath (Join-Path $publish $reserved)) { throw '이미 패키징된 폴더 대신 원래 publish 폴더를 사용하세요.' }
}
foreach ($required in @('Rhwp.WinUI.exe','rhwp_native_ffi.dll','Rhwp.WinUI.runtimeconfig.json','Microsoft.UI.Xaml.dll')) {
    if (!(Test-Path -LiteralPath (Join-Path $publish $required) -PathType Leaf)) { throw ('자체 포함 publish 파일이 없습니다: ' + $required) }
}
$pending = New-Object 'Collections.Generic.Stack[string]'
$pending.Push($publish)
while ($pending.Count -gt 0) {
    foreach ($item in (Get-ChildItem -LiteralPath $pending.Pop() -Force)) {
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'publish에 링크가 포함되어 있습니다. 실제 파일로 패키징하세요.' }
        if ($item.PSIsContainer) { $pending.Push($item.FullName) }
    }
}
[IO.Directory]::CreateDirectory([IO.Path]::GetFullPath($OutputDirectory)) | Out-Null
$output = (Resolve-Path -LiteralPath $OutputDirectory).Path
if ((Get-Item -LiteralPath $output -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw '링크가 아닌 실제 출력 폴더를 지정하세요.' }
$suffix = if ($Unsigned) { '.unsigned.msix' } else { '.msix' }
$name = 'rhwp-winui-' + $Version.ToString() + '-x64' + $suffix
$releaseDirectory = Join-Path $output ([IO.Path]::GetFileNameWithoutExtension($name))
$final = Join-Path $releaseDirectory $name
if (Test-Path -LiteralPath $releaseDirectory) { throw '이 버전의 패키지가 이미 있습니다. 새 버전 또는 다른 출력 폴더를 지정하세요.' }
$work = Join-Path $output ('.msix-' + [Guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($work) | Out-Null
try {
    $payload = Join-Path $work 'payload'; [IO.Directory]::CreateDirectory($payload) | Out-Null
    Get-ChildItem -LiteralPath $publish -Force | Copy-Item -Destination $payload -Recurse
    # Reuse the project's logo; no generated or third-party branding enters the package.
    $assets = Join-Path $payload 'Assets'; [IO.Directory]::CreateDirectory($assets) | Out-Null
    Add-Type -AssemblyName System.Drawing
    $logoPath = Join-Path $PSScriptRoot '..\..\..\rhwp-desk\icons\128x128@2x.png'
    $logo = [Drawing.Image]::FromFile((Resolve-Path -LiteralPath $logoPath).Path)
    try {
        foreach ($size in @(44,50,150)) {
            $bitmap = New-Object Drawing.Bitmap($size,$size); $graphics = [Drawing.Graphics]::FromImage($bitmap)
            try { $graphics.InterpolationMode=[Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic; $graphics.DrawImage($logo,0,0,$size,$size); $bitmap.Save((Join-Path $assets ('Logo'+$size+'.png')), [Drawing.Imaging.ImageFormat]::Png) }
            finally { $graphics.Dispose(); $bitmap.Dispose() }
        }
    }
    finally { $logo.Dispose() }
    $publisherXml = [Security.SecurityElement]::Escape($Publisher)
    $displayXml = [Security.SecurityElement]::Escape($PublisherDisplayName)
    $manifest = @"
<?xml version="1.0" encoding="utf-8"?>
<Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10" xmlns:uap="http://schemas.microsoft.com/appx/manifest/uap/windows10" xmlns:rescap="http://schemas.microsoft.com/appx/manifest/foundation/windows10/restrictedcapabilities" IgnorableNamespaces="uap rescap">
  <Identity Name="Rhwp.WinUI" Publisher="$publisherXml" Version="$Version" ProcessorArchitecture="x64" />
  <Properties><DisplayName>RHWP</DisplayName><PublisherDisplayName>$displayXml</PublisherDisplayName><Logo>Assets\Logo50.png</Logo></Properties>
  <Dependencies><TargetDeviceFamily Name="Windows.Desktop" MinVersion="10.0.19041.0" MaxVersionTested="10.0.26100.0" /></Dependencies>
  <Resources><Resource Language="ko-KR" /><Resource Language="en-US" /></Resources>
  <Applications><Application Id="App" Executable="Rhwp.WinUI.exe" EntryPoint="Windows.FullTrustApplication">
    <uap:VisualElements DisplayName="RHWP" Description="HWP · HWPX 문서 편집기" BackgroundColor="transparent" Square150x150Logo="Assets\Logo150.png" Square44x44Logo="Assets\Logo44.png" />
    <Extensions><uap:Extension Category="windows.fileTypeAssociation"><uap:FileTypeAssociation Name="rhwp.document"><uap:DisplayName>한글 문서</uap:DisplayName><uap:SupportedFileTypes><uap:FileType>.hwp</uap:FileType><uap:FileType>.hwpx</uap:FileType><uap:FileType>.pdf</uap:FileType></uap:SupportedFileTypes></uap:FileTypeAssociation></uap:Extension></Extensions>
  </Application></Applications>
  <Capabilities><rescap:Capability Name="runFullTrust" /></Capabilities>
</Package>
"@
    [IO.File]::WriteAllText((Join-Path $payload 'AppxManifest.xml'),$manifest,(New-Object Text.UTF8Encoding($false)))
    $bundle = Join-Path $work 'bundle'
    [IO.Directory]::CreateDirectory($bundle) | Out-Null
    $staged = Join-Path $bundle $name
    & $MakeAppx pack /d $payload /p $staged /h SHA256
    if ($LASTEXITCODE -ne 0) { throw ('MakeAppx 실패: ' + $LASTEXITCODE) }
    if (!$Unsigned) {
        $signArgs = @('sign','/fd','SHA256','/sha1',$CertificateThumbprint,'/s','My')
        if ($TimestampUrl) { $signArgs += @('/tr',$TimestampUrl.AbsoluteUri,'/td','SHA256') }
        & $SignTool @signArgs $staged
        if ($LASTEXITCODE -ne 0) { throw ('MSIX 서명 실패: ' + $LASTEXITCODE) }
        & $SignTool verify /pa /all $staged
        if ($LASTEXITCODE -ne 0) { throw ('MSIX 서명 검증 실패: ' + $LASTEXITCODE) }
        $signature = Get-AuthenticodeSignature -LiteralPath $staged
        if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Thumbprint -ine $CertificateThumbprint -or $signature.SignerCertificate.Subject -cne $Publisher) { throw '서명된 패키지의 게시자 또는 인증서가 다릅니다.' }
    }
    $digest = (Get-FileHash -LiteralPath $staged -Algorithm SHA256).Hash
    [IO.File]::WriteAllText(($staged+'.sha256'),($digest+'  '+$name+"`n"),(New-Object Text.UTF8Encoding($false)))
    $certificateDigest = if ($certificate) { $sha=[Security.Cryptography.SHA256]::Create(); try { ([BitConverter]::ToString($sha.ComputeHash($certificate.RawData))).Replace('-','') } finally { $sha.Dispose() } } else { $null }
    $metadata = @{ schema=1; file=$name; sha256=$digest; name='Rhwp.WinUI'; publisher=$Publisher; version=$Version.ToString(); signed=(!$Unsigned); certificateThumbprint=$CertificateThumbprint; certificateSha256=$certificateDigest }
    [IO.File]::WriteAllText((Join-Path $bundle 'install-manifest.json'),($metadata | ConvertTo-Json),(New-Object Text.UTF8Encoding($false)))
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Install-Rhwp.ps1') -Destination (Join-Path $bundle 'Install-Rhwp.ps1')
    [IO.Directory]::Move($bundle, $releaseDirectory)
    [pscustomobject]@{ Package=$final; Sha256=$digest; Signed=(!$Unsigned); Publisher=$Publisher }
}
finally { Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue }
