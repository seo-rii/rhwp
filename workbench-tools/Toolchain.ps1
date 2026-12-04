function Select-Toolchain {
    $dotnetCmd=Get-Command dotnet.exe -ErrorAction SilentlyContinue | Select-Object -First 1
    $version=$null
    if ($dotnetCmd) {
        $installed=@(& $dotnetCmd.Source --list-sdks | ForEach-Object {
            if ($_ -match '^(10\.0\.\d+)\s') { [version]$Matches[1] }
        } | Sort-Object -Descending)
        if ($installed.Count) {
            $version=$installed[0].ToString()
            $script:dotnet=$dotnetCmd.Source
        }
    }
    if (-not $version) {
        $version='10.0.404'
        $url='https://builds.dotnet.microsoft.com/dotnet/Sdk/10.0.404/dotnet-sdk-10.0.404-win-x64.zip'
        $expected='330ddd2665b43cd2e428216a0d8ea1ac7bb19b5434fdc530e62010dc3b52823a620bf95489d628e1ed6f5122401793ee4887cca4a019122361a1231497f632ee'
        $zip=Join-Path $work 'dotnet-sdk.zip'
        Invoke-WebRequest -UseBasicParsing -Uri $url -OutFile $zip
        if ((Get-FileHash -LiteralPath $zip -Algorithm SHA512).Hash -ne $expected) { throw 'Official SDK checksum mismatch.' }
        $sdkDir=Join-Path $work 'sdk'
        [IO.Compression.ZipFile]::ExtractToDirectory($zip,$sdkDir)
        $script:dotnet=Join-Path $sdkDir 'dotnet.exe'
    }
    Write-JsonFile (Join-Path $work 'global.json') @{sdk=@{version=$version;rollForward='disable'}}
    $env:DOTNET_ROOT=Split-Path -LiteralPath $script:dotnet
    $env:DOTNET_ROOT_X64=$env:DOTNET_ROOT
    $env:PATH="$env:DOTNET_ROOT;$env:PATH"
    $env:DOTNET_NOLOGO='1'
    $env:DOTNET_CLI_TELEMETRY_OPTOUT='1'
    Run-Tool 'dotnet-info' $script:dotnet @('--info') 30
    $script:manifest.dotnetSdk=$version
}
function Find-Baseline([switch]$ReportMemory) {
    if ($ReportMemory) {
        $source='823efd13f0b17ebb2962f12622baa02625339dc9'
        $artifactId='15339789573'
        $expectedExe='d7226431243da39d60e87a9b683e109cad42de6b285cb24182bb0bd9e41d54c5'
        $expectedZip='4584f6476645103982d0fcdae0fb3b3c2f87bb4718f45097b637caa649c2c8c1'
        $suppliedExe=$env:RHWP_MEMORY_BASELINE_EXE
        $zip=$env:RHWP_MEMORY_BASELINE_ARCHIVE
    } else {
        $source='e8d7996f408f7914da0b0912d5653daed79943d6'
        $artifactId='15327045983'
        $expectedExe='405691dae32aca7a05eb10f8c53c5c741908c1218a5a41862f44832ef9848d58'
        $expectedZip='fbc91ceac3d2d189c347d5c08a902d8ebdd73531443aecd0793e043baa800990'
        $suppliedExe=$BaselineExe
        $zip=$BaselineArchive
    }
    $receipt=[ordered]@{source=$source; artifactId=$artifactId; executableSha256=$expectedExe; archiveSha256=$expectedZip; status='unavailable'}
    if ($ReportMemory) { $script:manifest.reportMemoryBaseline=$receipt }
    else { $script:manifest.baseline=$receipt }
    if ($suppliedExe) {
        $path=(Resolve-Path -LiteralPath $suppliedExe).Path
    } else {
        if (-not $zip) {
            $zip=Join-Path $work ("prior-$artifactId.zip")
            # Keep any GitHub credential on api.github.com. The artifact CDN needs only the signed redirect.
            $handler=[Net.Http.HttpClientHandler]::new()
            $handler.AllowAutoRedirect=$false
            $api=[Net.Http.HttpClient]::new($handler)
            $request=[Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::Get,"https://api.github.com/repos/seo-rii/rhwp/actions/artifacts/$artifactId/zip")
            $request.Headers.UserAgent.ParseAdd('rhwp-windows-acceptance/1')
            $request.Headers.Accept.ParseAdd('application/vnd.github+json')
            $token=if ($env:GH_TOKEN) { $env:GH_TOKEN } else { $env:GITHUB_TOKEN }
            if ($token) { $request.Headers.Authorization=[Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer',$token) }
            $response=$null
            try {
                $response=$api.SendAsync($request,[Net.Http.HttpCompletionOption]::ResponseHeadersRead).GetAwaiter().GetResult()
                $status=[int]$response.StatusCode
                if ($status -ge 300 -and $status -lt 400 -and $response.Headers.Location) {
                    $location=$response.Headers.Location
                } elseif ($ReportMemory -and $status -in @(401,403,404)) {
                    # Public, run-specific redirect. This separate client carries no credentials.
                    # Verify the official archive digest before extracting, then verify the EXE.
                    $location=[uri]'https://nightly.link/seo-rii/rhwp/actions/runs/46333625323/rhwp-native-host-windows-x86_64.zip'
                } else {
                    $receipt.reason="Verified prior artifact is not accessible with this runner's read permissions (HTTP $status)."
                    return
                }
                if ($location.Scheme -ne 'https') { throw 'Unexpected prior-artifact redirect scheme.' }
                $download=[Net.Http.HttpClient]::new()
                $download.Timeout=[TimeSpan]::FromMinutes(4)
                try {
                    $archiveResponse=$download.GetAsync($location,[Net.Http.HttpCompletionOption]::ResponseHeadersRead).GetAwaiter().GetResult()
                    try {
                        if (-not $archiveResponse.IsSuccessStatusCode) {
                            $receipt.reason="Prior-artifact storage returned HTTP $([int]$archiveResponse.StatusCode)."
                            return
                        }
                        if ($ReportMemory -and $archiveResponse.Content.Headers.ContentLength -ne 127670648) {
                            throw 'The memory baseline archive length differs from the verified package.'
                        }
                        $stream=[IO.File]::Create($zip)
                        try { $archiveResponse.Content.CopyToAsync($stream).GetAwaiter().GetResult() }
                        finally { $stream.Dispose() }
                    } finally { $archiveResponse.Dispose() }
                } finally { $download.Dispose() }
            } catch [Net.Http.HttpRequestException] {
                $receipt.reason='Runner could not retrieve the verified prior GitHub artifact.'
                return
            } finally {
                if ($response) { $response.Dispose() }
                $request.Dispose();$api.Dispose()
            }
        }
        if ((File-Sha $zip) -ne $expectedZip) { throw 'Prior build ZIP failed its pinned SHA-256.' }
        $archive=[IO.Compression.ZipFile]::OpenRead($zip)
        try {
            $entry=$archive.GetEntry('client/Rhwp.WinUI.exe')
            if (-not $entry -or $entry.Length -ne 247678411) { throw 'The verified prior package has no expected editor entry.' }
            $folder=Join-Path $work ("prior-$artifactId")
            $null=[IO.Directory]::CreateDirectory($folder)
            $path=Join-Path $folder 'Rhwp.WinUI.exe'
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry,$path)
        } finally { $archive.Dispose() }
    }
    if ((File-Sha $path) -ne $expectedExe) { throw 'Prior build executable failed its pinned SHA-256.' }
    if ($ReportMemory) { $script:memoryBaseline=$path } else { $script:baseline=$path }
    $receipt.status='available'
}
