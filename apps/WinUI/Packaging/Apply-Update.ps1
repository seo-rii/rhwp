[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PackagePath,
    [Parameter(Mandatory)][ValidatePattern('^[0-9A-Fa-f]{64}$')][string]$ExpectedSha256,
    [Parameter(Mandatory)][string]$IdentityName,
    [Parameter(Mandatory)][string]$Publisher,
    [Parameter(Mandatory)][version]$Version,
    [Parameter(Mandatory)][string]$FamilyName,
    [Parameter(Mandatory)][string]$PreviousFullName,
    [Parameter(Mandatory)][int]$WaitProcessId,
    [Parameter(Mandatory)][string]$ResultPath,
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-f]{32}$')][string]$OperationId,
    [Parameter(Mandatory)][string]$CancelPath,
    [ValidateRange(1,120)][int]$WaitTimeoutSeconds = 120
)
$ErrorActionPreference = 'Stop'
function Save-Result([string]$Status, [string]$Message, [bool]$PreviousRetained) {
    $value = @{ operationId=$OperationId; status=$Status; message=$Message; previousRetained=$PreviousRetained; updatedUtc=[DateTime]::UtcNow.ToString('o') }
    $staged = $ResultPath + '.' + $OperationId + '.tmp'
    [IO.File]::WriteAllText($staged, ($value | ConvertTo-Json -Compress), (New-Object Text.UTF8Encoding($false)))
    # Same-directory publication keeps readers from observing partial JSON.
    if ([IO.File]::Exists($ResultPath)) { [IO.File]::Replace($staged, $ResultPath, [NullString]::Value) }
    else { [IO.File]::Move($staged, $ResultPath) }
}
function Current-Package {
    @(Get-AppxPackage -Name $IdentityName | Where-Object { $_.Publisher -ceq $Publisher -and $_.PackageFamilyName -ceq $FamilyName })
}
function Assert-Package {
    if (!(Test-Path -LiteralPath $PackagePath -PathType Leaf) -or (Get-FileHash -LiteralPath $PackagePath -Algorithm SHA256).Hash -cne $ExpectedSha256.ToUpperInvariant()) { throw '다운로드한 패키지의 해시가 바뀌었습니다.' }
    $signature = Get-AuthenticodeSignature -LiteralPath $PackagePath
    if ($signature.Status -ne 'Valid' -or $null -eq $signature.SignerCertificate -or $signature.SignerCertificate.Subject -cne $Publisher) { throw '업데이트 서명 또는 게시자가 현재 설치와 일치하지 않습니다.' }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [IO.Compression.ZipFile]::OpenRead($PackagePath)
    try {
        $manifests = @($archive.Entries | Where-Object { $_.FullName -ieq 'AppxManifest.xml' })
        if ($manifests.Count -ne 1 -or $manifests[0].Length -gt 1048576) { throw '패키지 manifest를 확인할 수 없습니다.' }
        $settings = New-Object Xml.XmlReaderSettings
        $settings.DtdProcessing = [Xml.DtdProcessing]::Prohibit; $settings.XmlResolver = $null; $settings.MaxCharactersInDocument = 1048576
        $stream = $manifests[0].Open(); $reader = [Xml.XmlReader]::Create($stream, $settings)
        try { $manifest = New-Object Xml.XmlDocument; $manifest.XmlResolver=$null; $manifest.Load($reader) }
        finally { $reader.Dispose(); $stream.Dispose() }
        $identity = $manifest.DocumentElement.SelectSingleNode('*[local-name()="Identity"]')
        if ($identity.GetAttribute('Name') -cne $IdentityName -or $identity.GetAttribute('Publisher') -cne $Publisher -or $identity.GetAttribute('Version') -cne $Version.ToString() -or $identity.GetAttribute('ProcessorArchitecture') -cne 'x64') { throw '업데이트 식별자, 게시자 또는 버전이 변경되었습니다.' }
    }
    finally { $archive.Dispose() }
    $current = @(Current-Package)
    if ($current.Count -ne 1 -or $current[0].PackageFullName -cne $PreviousFullName -or $current[0].Version -ge $Version) { throw '현재 설치 버전이 변경되었습니다. 업데이트를 다시 확인하세요.' }
}
$exitCode = 1
try {
    Assert-Package
    if (Test-Path -LiteralPath $CancelPath) { throw [OperationCanceledException]::new('업데이트 준비가 취소되었습니다.') }
    Save-Result 'waiting' '문서 창 종료를 기다리는 중' $true
    $deadline = [DateTime]::UtcNow.AddSeconds($WaitTimeoutSeconds)
    while ($null -ne (Get-Process -Id $WaitProcessId -ErrorAction SilentlyContinue)) {
        if (Test-Path -LiteralPath $CancelPath) { throw [OperationCanceledException]::new('업데이트 준비가 취소되었습니다.') }
        if ([DateTime]::UtcNow -ge $deadline) { throw '앱이 종료되지 않아 업데이트를 설치하지 않았습니다.' }
        Start-Sleep -Milliseconds 100
    }
    # Keep the verified package immutable until Windows finishes its deployment transaction.
    $packageLock = [IO.File]::Open($PackagePath, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    try {
        Assert-Package
        if (Test-Path -LiteralPath $CancelPath) { throw [OperationCanceledException]::new('업데이트 준비가 취소되었습니다.') }
        Add-AppxPackage -Path $PackagePath -ErrorAction Stop
    }
    finally { $packageLock.Dispose() }
    $installed = @(Current-Package)
    if ($installed.Count -ne 1 -or $installed[0].Version -ne $Version) { throw '업데이트 설치 결과를 확인할 수 없습니다.' }
    Save-Result 'installed' $Version.ToString() $false
    $exitCode = 0
    $cacheDirectory = Split-Path -Parent ([IO.Path]::GetFullPath($PackagePath))
    $cacheId = [Guid]::Empty
    if ([Guid]::TryParseExact((Split-Path -Leaf $cacheDirectory), 'N', [ref]$cacheId) -and
        (Split-Path -Parent $cacheDirectory) -ieq (Split-Path -Parent ([IO.Path]::GetFullPath($ResultPath)))) {
        Remove-Item -LiteralPath $PackagePath -Force -ErrorAction SilentlyContinue
    }
}
catch {
    $retained = @((Current-Package) | Where-Object { $_.PackageFullName -ceq $PreviousFullName }).Count -eq 1
    $status = if ($_.Exception -is [OperationCanceledException]) { 'canceled' } else { 'failed' }
    Save-Result $status $_.Exception.Message $retained
}
finally {
    # A failed deployment keeps the previous package; relaunch whichever trusted identity is installed.
    if (!(Test-Path -LiteralPath $CancelPath) -and $null -eq (Get-Process -Id $WaitProcessId -ErrorAction SilentlyContinue) -and @(Current-Package).Count -eq 1) {
        Start-Process -FilePath ([IO.Path]::Combine([Environment]::GetFolderPath([Environment+SpecialFolder]::Windows), 'explorer.exe')) -ArgumentList ('shell:AppsFolder\' + $FamilyName + '!App')
    }
    Remove-Item -LiteralPath $PSCommandPath -Force -ErrorAction SilentlyContinue
}
exit $exitCode
