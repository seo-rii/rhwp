# Isolated deployment simulation: never invokes real Add-AppxPackage, trust-store operations, or Explorer.
[CmdletBinding()]
param([string]$Helper)
$ErrorActionPreference = 'Stop'
if (!$Helper) { $Helper = Join-Path $PSScriptRoot '../WinUI/Packaging/Apply-Update.ps1' }
$root = Join-Path ([IO.Path]::GetTempPath()) ('rhwp-update-contract-' + [Guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($root) | Out-Null
try {
    Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
    $fixture = Join-Path $root 'fixture.msix'
    $zip = [IO.Compression.ZipFile]::Open($fixture,[IO.Compression.ZipArchiveMode]::Create)
    try {
        $entry=$zip.CreateEntry('AppxManifest.xml'); $writer=New-Object IO.StreamWriter($entry.Open())
        try { $writer.Write('<Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10"><Identity Name="Rhwp.WinUI" Publisher="CN=RHWP" Version="1.0.1.0" ProcessorArchitecture="x64" /></Package>') }
        finally { $writer.Dispose() }
    }
    finally { $zip.Dispose() }
    $hash=(Get-FileHash -LiteralPath $fixture -Algorithm SHA256).Hash
    foreach ($scenario in @('success','installFailure','cancel','cancelAtExit','hash','publisher','timeout')) {
        $directory=Join-Path $root $scenario; [IO.Directory]::CreateDirectory($directory) | Out-Null
        $copy=Join-Path $directory 'apply.ps1'; Copy-Item -LiteralPath $Helper -Destination $copy
        $runner=Join-Path $directory 'run.ps1'
        $body=@'
param([string]$Scenario,[string]$Directory,[string]$Fixture,[string]$Digest)
$ErrorActionPreference='Stop'
$global:UpdateScenario=$Scenario
$global:UpdateWaitTicks=0
$global:UpdateInstalls=0
$global:UpdateRestarts=0
$global:UpdatePackage=[pscustomobject]@{ Publisher='CN=RHWP'; PackageFamilyName='Rhwp.WinUI_family'; PackageFullName='previous'; Version=[version]'1.0.0.0' }
function global:Get-AppxPackage { param([string]$Name) return $global:UpdatePackage }
function global:Get-AuthenticodeSignature {
    param([string]$LiteralPath)
    $subject=if($global:UpdateScenario -eq 'publisher'){'CN=Other'}else{'CN=RHWP'}
    return [pscustomobject]@{ Status='Valid'; SignerCertificate=[pscustomobject]@{Subject=$subject} }
}
function global:Get-Process { param([int]$Id,[string]$ErrorAction)
    $global:UpdateWaitTicks++
    if($global:UpdateScenario -eq 'cancelAtExit'){ [IO.File]::WriteAllText($global:UpdateCancelPath,'cancel') }
    if($global:UpdateScenario -eq 'timeout'){ return [pscustomobject]@{Id=$Id} }
    return $null
}
function global:Add-AppxPackage {
    param([string]$Path,[string]$ErrorAction)
    $global:UpdateInstalls++
    if($global:UpdateScenario -eq 'installFailure'){ throw 'simulated deployment transaction failure' }
    $global:UpdatePackage.Version=[version]'1.0.1.0'; $global:UpdatePackage.PackageFullName='updated'
}
function global:Start-Process { param([string]$FilePath,[string]$ArgumentList) $global:UpdateRestarts++ }
$env:WINDIR=$Directory
$result=Join-Path $Directory 'result.json'; $cancel=Join-Path $Directory 'cancel'; $global:UpdateCancelPath=$cancel
if($Scenario -eq 'cancel'){[IO.File]::WriteAllText($cancel,'cancel')}
if($Scenario -eq 'hash'){$Digest='0'*64}
$parameters=@{PackagePath=$Fixture; ExpectedSha256=$Digest; IdentityName='Rhwp.WinUI'; Publisher='CN=RHWP'; Version=[version]'1.0.1.0'; FamilyName='Rhwp.WinUI_family'; PreviousFullName='previous'; WaitProcessId=12345; ResultPath=$result; OperationId='0123456789abcdef0123456789abcdef'; CancelPath=$cancel; WaitTimeoutSeconds=1}
& (Join-Path $Directory 'apply.ps1') @parameters
$code=$LASTEXITCODE
$value=Get-Content -LiteralPath $result -Raw | ConvertFrom-Json
if($Scenario -eq 'success') {
    if($code -ne 0 -or $value.status -ne 'installed' -or $global:UpdateInstalls -ne 1 -or $global:UpdateRestarts -ne 1){throw 'successful update outcome mismatch'}
} else {
    if($code -ne 1 -or !$value.previousRetained -or $global:UpdatePackage.Version -ne [version]'1.0.0.0'){throw 'failed update did not retain previous installation'}
    $status=if($Scenario -in @('cancel','cancelAtExit')){'canceled'}else{'failed'}
    if($value.status -ne $status){throw 'failure status mismatch'}
    if($Scenario -in @('cancel','cancelAtExit','hash','publisher','timeout') -and $global:UpdateInstalls -ne 0){throw 'unverified or canceled update reached deployment'}
    if($Scenario -in @('cancel','cancelAtExit','timeout') -and $global:UpdateRestarts -ne 0){throw 'live/canceled parent was restarted'}
}
Write-Output ('Update helper: '+$Scenario+' passed')
'@
        [IO.File]::WriteAllText($runner,$body,(New-Object Text.UTF8Encoding($true)))
        & (Get-Process -Id $PID).Path -NoLogo -NoProfile -NonInteractive -File $runner -Scenario $scenario -Directory $directory -Fixture $fixture -Digest $hash
        if ($LASTEXITCODE -ne 0) { throw ('Update helper contract failed: ' + $scenario) }
    }
}
finally { Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue }
