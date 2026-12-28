[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Repository,
    [Parameter(Mandatory)][string]$NativeDll,
    [Parameter(Mandatory)][string]$Output,
    [string]$WorkspaceProbe,
    [string]$BaselineExe=$env:RHWP_BASELINE_EXE,
    [string]$BaselineArchive=$env:RHWP_BASELINE_ARCHIVE
)
$ErrorActionPreference='Stop'
$PSNativeCommandUseErrorActionPreference=$false
. (Join-Path $PSScriptRoot 'Harness.ps1')
. (Join-Path $PSScriptRoot 'Toolchain.ps1')
Add-Type -AssemblyName System.IO.Compression.FileSystem
Add-Type -AssemblyName System.Net.Http
$repo=(Resolve-Path -LiteralPath $Repository).Path
$dll=(Resolve-Path -LiteralPath $NativeDll).Path
$client=$ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Output)
if ([IO.Directory]::Exists($client) -and @(Get-ChildItem -LiteralPath $client -Force).Count) {
    throw "Choose a fresh client output directory: $client"
}
$evidence=Join-Path $client 'evidence'
$null=[IO.Directory]::CreateDirectory($evidence)
$work=Join-Path ([IO.Path]::GetTempPath()) ('rhwp-workbench-package-'+[guid]::NewGuid().ToString('N'))
$null=[IO.Directory]::CreateDirectory($work)
$helpersDir=Join-Path $PSScriptRoot 'helpers'
$helper=Join-Path $helpersDir 'NativeGuiProbe.Helpers.ps1'
$appProject=Join-Path $repo 'apps/WinUI/Rhwp.WinUI.csproj'
$smokeRoot=Join-Path $repo 'apps/WinUI.Smoke'
$smokeDir=Join-Path $work 'smoke'
$smokeExe=Join-Path $smokeDir 'Rhwp.WinUI.Smoke.exe'
$candidate=Join-Path $client 'Rhwp.WinUI.exe'
$desktopPowerShell=Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
$form=Join-Path $repo 'samples/issue5599_oracle/3191107_leave_request_form.hwpx'
$table=Join-Path $repo 'samples/hwpx/basic-table-01.hwpx'
$textFixture=Join-Path $repo 'samples/hwpx/ref/ref_text.hwpx'
$largeFixture=Join-Path $repo 'samples/issue2006/1790387_prep_final_report.hwpx'
if (-not $WorkspaceProbe) {
    $WorkspaceProbe=Join-Path $PSScriptRoot 'Verify-WorkspaceAndColor.ps1'
    if (-not (Test-Path -LiteralPath $WorkspaceProbe)) { $WorkspaceProbe=Join-Path $smokeRoot 'Verify-WorkspaceAndColor.ps1' }
}
$envKeys=@('PATH','DOTNET_ROOT','DOTNET_ROOT_X64','DOTNET_NOLOGO','DOTNET_CLI_TELEMETRY_OPTOUT','DOTNET_BUNDLE_EXTRACT_BASE_DIR','WEBVIEW2_BROWSER_EXECUTABLE_FOLDER','RHWP_APP_SOURCE')
$before=@{}
foreach ($key in $envKeys) {$before[$key]=[Environment]::GetEnvironmentVariable($key)}
$baseline=$null
$memoryBaseline=$null
$dotnet=$null
$manifest=[ordered]@{status='running';source=(git -C $repo rev-parse HEAD);tree=(git -C $repo rev-parse 'HEAD^{tree}');nativeSha256=(File-Sha $dll);checks=[ordered]@{}}
$env:RHWP_APP_SOURCE=$manifest.source
$env:DOTNET_BUNDLE_EXTRACT_BASE_DIR=Join-Path $work 'bundle'
$env:WEBVIEW2_BROWSER_EXECUTABLE_FOLDER=Join-Path $work 'intentionally-unavailable-browser'
try {
    Invoke-Check 'toolchain' { Select-Toolchain }
    Invoke-Check 'inputs' {
        Read-PE $dll
        if ([IO.Path]::GetFileName($dll) -ne 'rhwp_native_ffi.dll') { throw 'Expected the explicit Cargo native DLL.' }
        if ($manifest.source -notmatch '^[0-9a-f]{40}$' -or $manifest.tree -notmatch '^[0-9a-f]{40}$') {
            throw 'Source commit or source tree is unavailable.'
        }
        $stockManifest=Join-Path (Split-Path -Parent $client) 'manifest.json'
        if (Test-Path -LiteralPath $stockManifest -PathType Leaf) {
            $stock=Get-Content -LiteralPath $stockManifest -Raw -Encoding UTF8 | ConvertFrom-Json
            if ($stock.declaredSourceRevision -ne $manifest.source -or $stock.platform -ne 'Windows' -or
                $stock.architecture -ne 'x86_64' -or $stock.artifact.path -ne 'lib/rhwp_native_ffi.dll' -or
                $stock.artifact.sha256 -ne $manifest.nativeSha256) { throw 'Stock package and WinUI source, platform or DLL differ.' }
            $manifest.hostPackageMatched=$true
        }
        $descriptor=Get-Content -LiteralPath (Join-Path $PSScriptRoot 'helper-receipt.json') -Raw | ConvertFrom-Json
        foreach ($item in $descriptor.helpers) {
            if ((Helper-Sha (Join-Path $helpersDir $item.file)) -ne $item.sha256) { throw "Probe helper checksum mismatch: $($item.file)" }
        }
        $manifest.probeHelperRevision=$descriptor.revision
    }
    Invoke-Check 'publish' {
        $raw=Join-Path $work 'publish'
        $argv=@('publish',$appProject,'-c','Release','-r','win-x64','--self-contained','true',
            '-p:Platform=x64','-p:WindowsAppSDKSelfContained=true','-p:EnableMsixTooling=true',
            '-p:IncludeAllContentForSelfExtract=true','-p:PublishSingleFile=true',("-p:RhwpNativeDll="+$dll),'-o',$raw)
        Run-Tool 'publish' $dotnet $argv 900
        $exe=Join-Path $raw 'Rhwp.WinUI.exe'
        Read-PE $exe
        Copy-Item -LiteralPath $exe -Destination $candidate
        foreach ($name in @('LICENSE','THIRD_PARTY.md','THIRD_PARTY_LICENSES.md','licenses')) {
            Copy-Item -LiteralPath (Join-Path $repo $name) -Destination $client -Recurse
        }
        $manifest.executableSha256=File-Sha $candidate
        $manifest.executableBytes=(Get-Item -LiteralPath $candidate).Length
        [IO.File]::WriteAllText((Join-Path $client 'Rhwp.WinUI.exe.sha256'),($manifest.executableSha256+'  Rhwp.WinUI.exe'+[Environment]::NewLine),[Text.Encoding]::ASCII)
        Write-JsonFile (Join-Path $client 'build-receipt.json') ([ordered]@{
            sourceRevision=$manifest.source;sourceTree=$manifest.tree;nativeSha256=$manifest.nativeSha256
            target='x86_64-pc-windows-msvc';dotnetSdk=$manifest.dotnetSdk;executable='Rhwp.WinUI.exe'
            executableBytes=$manifest.executableBytes;executableSha256=$manifest.executableSha256;acceptance='evidence/acceptance.json'
        })
    } @('inputs','toolchain')
    Invoke-Check 'unsigned-msix' {
        $script=Join-Path $smokeRoot 'Verify-MsixBuild.ps1'
        $receipt=Join-Path $evidence 'unsigned-msix.json'
        $options=@('-NoLogo','-NoProfile','-ExecutionPolicy','Bypass','-File',$script,
            '-NativeDll',$dll,'-Dotnet',$dotnet,'-Evidence',$receipt,'-VerifiedPackageDirectory',(Join-Path $client 'msix'))
        Run-Tool 'unsigned-msix' $desktopPowerShell $options 600
        Confirm-Receipt 'unsigned-msix' $candidate
        $package=Get-Content -Raw -LiteralPath $receipt -Encoding UTF8 | ConvertFrom-Json
        if (!$package.unsignedRejected -or $package.nativeSha256 -ne $manifest.nativeSha256 -or
            $package.packageSha256 -ne (File-Sha (Join-Path (Join-Path $client 'msix') $package.packageFile))) {
            throw 'The retained MSIX does not match the package acceptance record.'
        }
    } @('inputs','toolchain')
    Invoke-Check 'smoke-build' {
        Run-Tool 'smoke-build' $dotnet @('build',(Join-Path $smokeRoot 'Rhwp.WinUI.Smoke.csproj'),'-c','Release','-r','win-x64','--self-contained','false','-p:UseAppHost=true','-o',$smokeDir) 300
        Copy-Item -LiteralPath $dll -Destination $smokeDir
        Read-PE $smokeExe
        if ((File-Sha (Join-Path $smokeDir 'rhwp_native_ffi.dll')) -ne $manifest.nativeSha256) { throw 'Smoke native DLL differs from the published input.' }
    } @('inputs','toolchain')
    Invoke-Check 'standalone-runtime' { With-ProbeProfile { Check-Standalone $textFixture } } @('publish')
    if ($manifest.checks['standalone-runtime'].status -eq 'failed' -and $manifest.checks['publish'].status -eq 'passed') {
        With-ProbeProfile {
            & (Join-Path $PSScriptRoot 'Collect-StartupFailure.ps1') -AppPath $candidate -DotnetPath $dotnet -Fixture $textFixture -Evidence (Join-Path $evidence 'startup-failure.json')
        }
    }
    foreach ($spec in @(
        @{name='status-progress';args=@('--status-progress-contract-only')},
        @{name='pdf-open';args=@('--pdf-open',(Join-Path $repo 'pdf/hwp_table_test-hwp-2020.pdf'),$form)},
        @{name='editor-and-pdf';args=@((Join-Path $repo 'samples/hwp-multi-001.hwp'),$form,'--live-pdf')},
        @{name='live-property';args=@('--live-property-contract-only')},
        @{name='explorer-preview-registration';args=@('--explorer-preview-registration-contract-only')},
        @{name='typing-paint';args=@('--typing-paint-contract-only')},
        @{name='document-backup';args=@('--document-backup-contract-only')},
        @{name='document-history';args=@('--document-history-contract-only')},
        @{name='document-recovery';args=@('--document-recovery-contract-only')},
        @{name='workspace';args=@('--workspace-contract-only')},
        @{name='startup-capabilities';args=@('--startup-capability-contract-only')},
        @{name='shortcut-settings';args=@('--shortcut-settings-contract-only')},
        @{name='app-update';args=@('--app-update-contract-only')},
        @{name='local-agent';args=@('--local-agent-contract-only')},
        @{name='local-agent-batch';args=@('--local-agent-batch-contract-only')},
        @{name='local-agent-conversation';args=@('--local-agent-conversation-contract-only')},
        @{name='local-agent-review';args=@('--local-agent-review-worker',$form)},
        @{name='local-agent-page';args=@('--local-agent-page-worker',$form)},
        @{name='local-agent-objects';args=@('--local-agent-objects-contract-only',(Join-Path $repo 'samples/chart/세로막대형/묶은세로막대형.hwpx'))},
        @{name='local-agent-formatting';args=@('--local-agent-formatting-contract-only',(Join-Path $repo 'tests/fixtures/page_number_position/hancom-page-number-sections.hwpx'))},
        @{name='local-agent-tables';args=@('--local-agent-table-worker',$form)},
        @{name='local-agent-pictures';args=@('--local-agent-picture-worker',$form)},
        @{name='pinch-zoom';args=@('--pinch-zoom-contract-only')}
    )) {
        Invoke-Check $spec.name { With-ProbeProfile { Run-Tool $spec.name $smokeExe $spec.args 240 } } @('smoke-build')
    }
    Invoke-Check 'windows-update-helper' {
        Run-Tool 'windows-update-helper' $desktopPowerShell @('-NoLogo','-NoProfile','-ExecutionPolicy','Bypass','-File',(Join-Path $smokeRoot 'Verify-AppUpdateContract.ps1')) 120
    } @('inputs')
    Invoke-Check 'gui-live-properties' { Run-Gui 'gui-live-properties' (Join-Path $smokeRoot 'Verify-LiveProperties.ps1') $candidate @('-Helpers',$helper,'-Fixture',$table) } @('publish','inputs')
    Invoke-Check 'gui-agent-chat' { Run-Gui 'gui-agent-chat' (Join-Path $smokeRoot 'Verify-AgentChat.ps1') $candidate @('-SmokePath',$smokeExe,'-Fixture',$form,'-PicturePicker') } @('publish','smoke-build')
    foreach ($scenario in @('Color','Toolbar','Settings','Panels')) {
        $label='gui-workspace-'+$scenario.ToLowerInvariant()
        Invoke-Check $label { Run-Gui $label $WorkspaceProbe $candidate @('-Helpers',$helper,'-Fixture',$textFixture,'-Scenario',$scenario,'-SmokePath',$smokeExe) } @('publish','inputs')
    }
    Invoke-Check 'gui-automatic-page-rows' {
        $rowsFixture=Join-Path $repo 'bindings/Native/tests/fixtures/inline-svg-page-6.hwpx'
        Run-Gui 'gui-automatic-page-rows' (Join-Path $smokeRoot 'Verify-AutoPageRows.ps1') $candidate @('-Helpers',$helper,'-Fixture',$rowsFixture)
    } @('publish','inputs')
    foreach ($format in @('hwp','hwpx')) {
        $label='gui-undo-savepoint-'+$format
        $fixture=if ($format -eq 'hwp') { Join-Path $repo 'samples/re-03-latin-only-hancom.hwp' } else { $textFixture }
        Invoke-Check $label {
            Run-Gui $label (Join-Path $smokeRoot 'Verify-UndoSavepoint.ps1') $candidate @('-Helpers',$helper,'-Fixture',$fixture)
        } @('publish','inputs')
    }
    Invoke-Check 'gui-startup-visibility' {
        Run-Gui 'gui-startup-visibility' (Join-Path $smokeRoot 'Verify-StartupVisibility.ps1') $candidate @('-Helpers',$helper)
    } @('publish','inputs')
    Invoke-Check 'gui-workspace-restart' {
        Run-Gui 'gui-workspace-restart' (Join-Path $smokeRoot 'Verify-WorkspaceRestart.ps1') $candidate @('-Helpers',$helper,'-Fixture',$textFixture)
    } @('publish','inputs')
    $pdfFixture=Join-Path $work 'export-progress-160.hwpx'
    Invoke-Check 'make-pdf-fixture' {
        $python=(Get-Command python.exe -CommandType Application | Select-Object -First 1).Source
        Run-Tool 'make-pdf-fixture' $python @((Join-Path $PSScriptRoot 'make-progress-document.py'),'--root',$repo,'--library',$dll,'--output',$pdfFixture) 150
    } @('inputs')
    Invoke-Check 'large-report-pdf' {
        $python=(Get-Command python.exe -CommandType Application | Select-Object -First 1).Source
        $test=Join-Path $repo 'bindings/Native/tests/native_worker_pdf_contract.py'
        $reportPdf=Join-Path $work 'large-report.pdf'
        Run-Tool 'large-report-pdf' $python @($test,'--library',$dll,'--native-skia','enabled','--large-jpeg-report',$largeFixture,'--document-proof',$reportPdf) 900
        Run-Tool 'large-report-pdf-reader' $desktopPowerShell @('-NoLogo','-NoProfile','-ExecutionPolicy','Bypass','-Sta','-File',(Join-Path $PSScriptRoot 'Read-ReportPdf.ps1'),'-Path',$reportPdf,'-ExpectedPages','140') 60
    } @('inputs')
    Invoke-Check 'native-cell-paragraph-styles' {
        $python=(Get-Command python.exe -CommandType Application | Select-Object -First 1).Source
        $test=Join-Path $repo 'bindings/Native/tests/native_cell_paragraph_commands_contract.py'
        Run-Tool 'native-cell-paragraph-styles' $python @($test,'--library',$dll) 150
    } @('inputs')
    foreach ($nativeCheck in @(
        @{name='nested-table-grid'; script='native_table_cell_selection_contract.py'},
        @{name='nested-cell-retained-borders'; script='native_nested_border_contract.py'},
        @{name='nested-picture-insertion'; script='native_picture_contract.py'},
        @{name='native-ime-editing'; script='native_ime_edit_contract.py'},
        @{name='native-rich-clipboard'; script='native_rich_clipboard_contract.py'}
    )) {
        Invoke-Check $nativeCheck.name {
            $python=(Get-Command python.exe -CommandType Application | Select-Object -First 1).Source
            $test=Join-Path $repo ('bindings/Native/tests/'+$nativeCheck.script)
            Run-Tool $nativeCheck.name $python @('-X','utf8',$test,'--library',$dll) 300
        } @('inputs')
    }
    Invoke-Check 'large-report-input-to-tile' {
        $python=(Get-Command python.exe -CommandType Application | Select-Object -First 1).Source
        $test=Join-Path $repo 'bindings/Native/tests/native_input_ink_contract.py'
        Run-Tool 'large-report-input-to-tile' $python @('-X','utf8',$test,'--library',$dll,'--fixture',$largeFixture,'--rounds','2','--output',(Join-Path $evidence 'large-report-input-to-tile.json')) 600
    } @('inputs')
    Invoke-Check 'gui-large-report-memory' {
        $probe=Join-Path $PSScriptRoot 'Verify-ReportMemory.ps1'
        $options=@('-Fixture',$largeFixture,'-Anchor',$textFixture,'-ProbeTools',$helpersDir,'-SmokeRoot',$smokeRoot)
        Find-Baseline -ReportMemory
        if ($memoryBaseline) { Run-Gui 'gui-large-report-memory-baseline' $probe $memoryBaseline $options 240 }
        Run-Gui 'gui-large-report-memory' $probe $candidate $options 240
        $now=Get-Content -Raw -LiteralPath (Join-Path $evidence 'gui-large-report-memory.json') -Encoding UTF8 | ConvertFrom-Json
        if ($now.nativeSha256 -ne $manifest.nativeSha256) { throw 'Memory measurement did not load the candidate native DLL.' }
        $record=[ordered]@{status='candidateOnly'; candidate='gui-large-report-memory.json'}
        if ($memoryBaseline) {
            $prior=Get-Content -Raw -LiteralPath (Join-Path $evidence 'gui-large-report-memory-baseline.json') -Encoding UTF8 | ConvertFrom-Json
            if ($prior.nativeSha256 -ne 'abd9e95fc72dbc2b1702593feaa51354b3b541372693161aa4811bc5bebaad94') { throw 'Memory measurement did not load the pinned prior native DLL.' }
            if ($prior.fixtureSha256 -ne $now.fixtureSha256 -or $prior.cycles.Count -ne $now.cycles.Count) { throw 'Different report or cycle count in memory comparison.' }
            $record.status='measured'
            $record.baseline='gui-large-report-memory-baseline.json'
            $record.baselineRetainedBytes=$prior.retainedBytes
            $record.candidateRetainedBytes=$now.retainedBytes
        } else { $record.reason=$manifest.reportMemoryBaseline.reason }
        Write-JsonFile (Join-Path $evidence 'large-report-memory-comparison.json') $record
    } @('inputs','publish')
    Invoke-Check 'gui-pdf-progress' { Run-Gui 'gui-pdf-progress' (Join-Path $smokeRoot 'Verify-StatusProgress.ps1') $candidate @('-Scenario','Pdf','-Helpers',$helper,'-Fixture',$pdfFixture,'-RequirePdfProgress') } @('publish','inputs','make-pdf-fixture')
    Invoke-Check 'gui-table-edge-drag' { Run-Gui 'gui-table-edge-drag' (Join-Path $smokeRoot 'Verify-TableEdgeDrag.ps1') $candidate @('-Fixture',$table,'-Helpers',$helper) } @('publish','inputs')
    Invoke-Check 'gui-status-progress' { Run-Gui 'gui-status-progress' (Join-Path $smokeRoot 'Verify-StatusProgress.ps1') $candidate @('-Fixture',$largeFixture,'-Helpers',$helper) } @('publish','inputs')
    Invoke-Check 'gui-tab-paint' { Run-Gui 'gui-tab-paint' (Join-Path $smokeRoot 'Verify-TabPaint.ps1') $candidate @('-ProbeTools',$helpersDir) } @('publish','inputs')
    Invoke-Check 'gui-tab-transfer' { Run-Gui 'gui-tab-transfer' (Join-Path $smokeRoot 'Verify-TabPaint.ps1') $candidate @('-Scenario','Transfer','-ProbeTools',$helpersDir) } @('publish','inputs')
    Invoke-Check 'gui-key-paint' { Run-Gui 'gui-key-paint' (Join-Path $smokeRoot 'Verify-KeyPaint.ps1') $candidate @('-ProbeTools',$helpersDir,'-Trials','3') } @('publish','inputs')
    Invoke-Check 'baseline-lookup' { Find-Baseline }
    if ($baseline) {
        Invoke-Check 'gui-key-paint-baseline' {
            $currentSource=$env:RHWP_APP_SOURCE
            try {
                $env:RHWP_APP_SOURCE=$manifest.baseline.source
                Run-Gui 'gui-key-paint-baseline' (Join-Path $smokeRoot 'Verify-KeyPaint.ps1') $baseline @('-ProbeTools',$helpersDir,'-Trials','3')
            } finally { $env:RHWP_APP_SOURCE=$currentSource }
        } @('inputs','baseline-lookup')
        Invoke-Check 'key-paint-comparison' {
            $prior=Get-Content -Raw -LiteralPath (Join-Path $evidence 'gui-key-paint-baseline.json') -Encoding UTF8 | ConvertFrom-Json
            $now=Get-Content -Raw -LiteralPath (Join-Path $evidence 'gui-key-paint.json') -Encoding UTF8 | ConvertFrom-Json
            Write-JsonFile (Join-Path $evidence 'key-paint-comparison.json') ([ordered]@{
                status='measured'; baselineSha256=$manifest.baseline.executableSha256;candidateSha256=$manifest.executableSha256
                baselineMs=$prior.medianFirstInkMs;candidateMs=$now.medianFirstInkMs;deltaMs=[Math]::Round(($now.medianFirstInkMs-$prior.medianFirstInkMs),2)
                metric='key to first confirmed visible ink for a physical digit in a new document';trialsPerBinary=3
            })
        } @('gui-key-paint','gui-key-paint-baseline')
    } elseif ($manifest.baseline.status -eq 'unavailable') {
        Write-JsonFile (Join-Path $evidence 'key-paint-comparison.json') ([ordered]@{
            status='notRun'; reason=$manifest.baseline.reason; candidate='gui-key-paint.json'
        })
    }
    Invoke-Check 'gui-explorer-preview' {
        $hwp=Join-Path $repo 'samples/hwp-multi-001.hwp'
        # A hosted runner can use an unfiltered administrator token. Exercise the per-user
        # Shell registration from a standard interactive client in the same Windows job.
        $standard=Join-Path $PSScriptRoot 'explorer-preview/Invoke-StandardExplorerPreview.ps1'
        $probe=Join-Path $smokeRoot 'Verify-ExplorerPreview.ps1'
        $previewArgs=@('-ProbeScript',$probe,'-Helpers',$helper,'-HwpFixture',$hwp,'-HwpxFixture',$form,'-NativeDll',$dll,'-DisposableProfile')
        if ($env:GITHUB_ACTIONS -ceq 'true' -and $env:RUNNER_ENVIRONMENT -ceq 'github-hosted') { $previewArgs+='-AllowDisposableAccount' }
        Run-Gui 'gui-explorer-preview' $standard $candidate $previewArgs 540
    } @('publish','inputs')
    $failed=@($manifest.checks.Values | Where-Object {$_.status -ne 'passed'})
    $manifest.status=if ($failed.Count) {'failed'} else {'passed'}
} catch {
    $manifest.status='failed';$manifest.error=$_.Exception.Message
} finally {
    try { Trim-EvidenceLogs } catch { $manifest.logCleanup=$_.Exception.Message }
    Save-Manifest
    foreach ($key in $envKeys) { [Environment]::SetEnvironmentVariable($key,$before[$key]) }
    # Generated tools and extracted runtimes are not release payloads.
    if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue }
}
if ($manifest.status -ne 'passed') { Write-Warning "Inspect $evidence\acceptance.json"; exit 1 }
Write-Host "Verified $candidate. Individual acceptance records are in $evidence."
exit 0
