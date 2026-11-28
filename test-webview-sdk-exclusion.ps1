[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $Repository,

    [Parameter(Mandatory)]
    [string] $StandardOutput,

    [Parameter(Mandatory)]
    [string] $Evidence
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$repository = (Resolve-Path -LiteralPath $Repository).Path
$standard = Get-Content -Raw -LiteralPath (Join-Path $StandardOutput 'build-receipt.json') | ConvertFrom-Json
if (-not $standard.webView2NamedPackagedFiles) {
    'The standard package contains no WebView2-named SDK files.' >> $env:GITHUB_STEP_SUMMARY
    return
}

$lab = (New-Item -ItemType Directory -Path (Join-Path $env:RUNNER_TEMP 'rhwp-native-sdk-exclusion')).FullName
$evidenceFile = Join-Path $Evidence 'sdk-exclusion-experiment.json'
$result = [ordered] @{
    sourceRevision = $standard.appAuditSourceRevision
    sourceTree = $standard.appAuditSourceTree
    nativeArtifactSourceRevision = $standard.sourceRevision
    nativeSha256 = $standard.nativeSha256
    standardExecutableSha256 = $standard.executableSha256
    standardWebView2NamedFiles = $standard.webView2NamedPackagedFiles
    status = 'in-progress'
}

try {
    $package = $standard.webView2NamedPackages | Where-Object { $_ -match '^Microsoft\.Web\.WebView2/\d' } |
        Select-Object -First 1
    if (-not $package) { throw 'Could not identify the resolved Microsoft.Web.WebView2 version.' }
    $version = $package.Split('/')[1]
    $archive = Join-Path $lab 'source.tar'
    git -C $repository archive --format=tar "--output=$archive" HEAD -- apps/WinUI bindings/csharp
    tar.exe -xf $archive -C $lab

    # The app keeps its compile-time WinUI contracts. Exclude the SDK payload and copy targets
    # only for this publish experiment, using Microsoft's NuGet asset controls.
    $props = Join-Path $lab 'Directory.Build.props'
    @"
<Project>
  <ItemGroup>
    <PackageReference Include="Microsoft.Web.WebView2" Version="$version"
                      ExcludeAssets="runtime;native;build;buildTransitive;buildMultitargeting;contentFiles" />
  </ItemGroup>
  <PropertyGroup>
    <WebView2EnableCsWinRTProjection>false</WebView2EnableCsWinRTProjection>
    <WebView2NeverCopyLoaderDllToOutputDirectory>true</WebView2NeverCopyLoaderDllToOutputDirectory>
  </PropertyGroup>
</Project>
"@ | Set-Content -LiteralPath $props -Encoding utf8

    $nativeRoot = Join-Path $env:RUNNER_TEMP 'rhwp-native-launch/bundle'
    $native = Get-ChildItem -LiteralPath $nativeRoot -Recurse -File -Filter 'rhwp_native_ffi.dll' |
        Select-Object -First 1
    if (-not $native -or (Get-FileHash -Algorithm SHA256 -LiteralPath $native.FullName).Hash -ne $standard.nativeSha256) {
        throw 'The same verified Skia DLL is required for the SDK exclusion comparison.'
    }

    $publish = Join-Path $lab 'publish'
    $project = Join-Path $lab 'apps/WinUI/Rhwp.WinUI.csproj'
    dotnet publish $project -c Release -r win-x64 --self-contained true -p:Platform=x64 `
        -p:WindowsAppSDKSelfContained=true -p:EnableMsixTooling=true -p:IncludeAllContentForSelfExtract=true `
        -p:PublishSingleFile=true "-p:RhwpNativeDll=$($native.FullName)" -o $publish

    $exe = Join-Path $publish 'Rhwp.WinUI.exe'
    $env:DOTNET_BUNDLE_EXTRACT_BASE_DIR = Join-Path $lab 'extract'
    $env:WEBVIEW2_BROWSER_EXECUTABLE_FOLDER = Join-Path $lab 'nonexistent-browser-runtime'
    $verify = Join-Path $repository 'apps/WinUI.Smoke/Verify-Windows.ps1'
    $hwp = Join-Path $repository 'samples/basic/issue2007_nested_cell_pagination_42065.hwp'
    $hwpx = Join-Path $repository 'samples/issue5599_oracle/3191107_leave_request_form.hwpx'
    powershell.exe -NoLogo -NoProfile -File $verify -AppPath $exe -Hwp $hwp -Hwpx $hwpx -TimeoutSeconds 90

    $remaining = @(Get-ChildItem -LiteralPath $publish, $env:DOTNET_BUNDLE_EXTRACT_BASE_DIR -Recurse -File |
        Where-Object Name -match 'webview|chromium|msedge' | ForEach-Object Name | Sort-Object -Unique)
    $result.variantWebView2NamedFiles = $remaining
    if ($remaining) { throw "SDK exclusion left WebView2-named files: $remaining" }
    $result.variantExecutableSha256 = (Get-FileHash -Algorithm SHA256 -LiteralPath $exe).Hash.ToLowerInvariant()
    $result.renderedAndExposedThroughUIA = @([IO.Path]::GetFileName($hwp), [IO.Path]::GetFileName($hwpx))
    $result.status = 'passed'
    'WinUI and native document UI Automation passed with the optional SDK files excluded.' >> $env:GITHUB_STEP_SUMMARY
}
catch {
    $result.status = 'failed'
    $result.failure = $_.Exception.Message
    throw
}
finally {
    $result | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $evidenceFile -Encoding utf8
}
