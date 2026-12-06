[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$AppPath,
    [Parameter(Mandatory)][string]$Fixture,
    [Parameter(Mandatory)][string]$Helpers,
    [Parameter(Mandatory)][string]$Evidence
)
$ErrorActionPreference = 'Stop'
. $Helpers
Add-Type -AssemblyName System.IO.Compression.FileSystem
$ae = [System.Windows.Automation.AutomationElement]
$scope = [System.Windows.Automation.TreeScope]::Descendants
$exe = (Resolve-Path -LiteralPath $AppPath).Path
$source = (Resolve-Path -LiteralPath $Fixture).Path
$sourceHash = (Get-FileHash -LiteralPath $source).Hash
$clock = [Diagnostics.Stopwatch]::StartNew()
$report = [ordered]@{ status = 'failed'; stage = 'inputs'; executableSha256 = (Get-FileHash -LiteralPath $exe).Hash; fixtureSha256 = $sourceHash }
$app = $null
$folder = $null

function Find-ProbeControl($window, $condition) {
    # Menu flyouts may be separate HWNDs belonging to the editor process.
    $owner = [System.Windows.Automation.PropertyCondition]::new($ae::ProcessIdProperty,[int]$app.Id)
    $roots = @($window) + @($ae::RootElement.FindAll([System.Windows.Automation.TreeScope]::Children,$owner))
    foreach ($root in $roots) {
        foreach ($item in $root.FindAll($scope,$condition)) {
            try {
                $cur = $item.Current
                if ($cur.ProcessId -eq $app.Id -and $cur.IsEnabled -and !$cur.IsOffscreen -and
                    !$cur.BoundingRectangle.IsEmpty) { return $item }
            } catch [System.Windows.Automation.ElementNotAvailableException] { }
        }
    }
}

function Probe-Id($window,[string]$id) {
    Find-ProbeControl $window ([System.Windows.Automation.PropertyCondition]::new($ae::AutomationIdProperty,$id))
}

function Probe-Name($window,[string]$name,$type) {
    $condition = [System.Windows.Automation.AndCondition]::new(
        [System.Windows.Automation.PropertyCondition]::new($ae::NameProperty,$name),
        [System.Windows.Automation.PropertyCondition]::new($ae::ControlTypeProperty,$type))
    Find-ProbeControl $window $condition
}

function Open-ProbeMenu([string]$id) {
    $window = Wait-RhwpState $app "enabled control $id" { param($w) Probe-Id $w $id }
    $item = Probe-Id $window $id
    $pattern = $null
    if ($item.TryGetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern,[ref]$pattern) -and
        $pattern.Current.ExpandCollapseState -ne [System.Windows.Automation.ExpandCollapseState]::LeafNode) {
        if ($pattern.Current.ExpandCollapseState -ne [System.Windows.Automation.ExpandCollapseState]::Expanded) { $pattern.Expand() }
    } elseif ($item.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern,[ref]$pattern)) {
        $pattern.Invoke()
    } else {
        $item.SetFocus()
        Send-RhwpKeys $app @(0x0D)
    }
}

function Confirm-Insertion {
    $buttonType = [System.Windows.Automation.ControlType]::Button
    $window = Wait-RhwpState $app 'enabled Insert dialog button' { param($w) Probe-Name $w '삽입' $buttonType }
    (Probe-Name $window '삽입' $buttonType).GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}

function Find-BodyParagraph($window) {
    $canvas = Find-RhwpId $window 'DocumentCanvas'
    if (!$canvas) { return }
    foreach ($paragraph in (Find-RhwpClass $canvas 'DocumentParagraph')) {
        $cur = $paragraph.Current
        if (!$cur.IsOffscreen -and ([string]$cur.Name).Contains('안녕 Hello 123') -and
            !$cur.BoundingRectangle.IsEmpty -and $cur.BoundingRectangle.Width -gt 4 -and
            $cur.BoundingRectangle.Height -gt 4) { return $paragraph }
    }
}

function Read-HwpxFeatures([string]$path,[string]$noteText) {
    $archive = [IO.Compression.ZipFile]::OpenRead($path)
    try {
        $pageFields = $endnotes = $matchingEndnotes = 0
        foreach ($entry in $archive.Entries) {
            if ($entry.FullName -notmatch '^Contents/section[0-9]+\.xml$') { continue }
            $stream = $entry.Open()
            try {
                $xml = [Xml.XmlDocument]::new()
                $xml.XmlResolver = $null
                $xml.Load($stream)
                $ns = [Xml.XmlNamespaceManager]::new($xml.NameTable)
                $ns.AddNamespace('hp','http://www.hancom.co.kr/hwpml/2011/paragraph')
                $pageFields += $xml.SelectNodes('//hp:header//hp:autoNum[@numType="PAGE"]',$ns).Count
                foreach ($note in $xml.SelectNodes('//hp:endNote',$ns)) {
                    $endnotes++
                    $text = [string]::Join('',[string[]]@($note.SelectNodes('.//hp:t',$ns) | ForEach-Object { $_.InnerText }))
                    if ($text.Contains($noteText)) { $matchingEndnotes++ }
                }
            } finally { $stream.Dispose() }
        }
        return [ordered]@{pageFields = $pageFields; endnotes = $endnotes; matchingEndnotes = $matchingEndnotes}
    } finally { $archive.Dispose() }
}

function Close-CleanProbe {
    if (!$app.CloseMainWindow() -or !$app.WaitForExit(15000) -or $app.ExitCode -ne 0) {
        throw 'The saved document did not close cleanly.'
    }
    $app.Dispose()
    $script:app = $null
}

function Save-ProbeDocument {
    Send-RhwpKeys $app @(0x11,0x53)
    $null = Wait-RhwpState $app 'saved document without a dirty marker' { $app.MainWindowTitle -ceq $saveTitle }
}

try {
    if (Get-Process -Name 'Rhwp.WinUI' -ErrorAction SilentlyContinue) { throw 'The probe requires its own editor process.' }
    if ([IO.Path]::GetExtension($source) -ine '.hwpx') { throw 'Pass the plain ref_text.hwpx fixture.' }
    $noteText = 'WinUI endnote ' + [Guid]::NewGuid().ToString('N').Substring(0,8)
    $baseline = Read-HwpxFeatures $source $noteText
    if ($baseline.pageFields -ne 0 -or $baseline.endnotes -ne 0) { throw 'The fixture already contains a PAGE header field or endnote.' }
    $folder = New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) ('rhwp-story-' + [Guid]::NewGuid().ToString('N')))
    $name = $folder.Name + '.hwpx'
    $copy = Join-Path $folder.FullName $name
    Copy-Item -LiteralPath $source -Destination $copy
    $saveTitle = $name + ' — RHWP'
    $report.stage = 'open'
    $app = Start-RhwpProbe $exe $copy
    $null = Wait-RhwpState $app 'opened plain HWPX body' {
        param($w) $app.MainWindowTitle -ceq $saveTitle -and [bool](Find-BodyParagraph $w)
    }
    Set-RhwpForeground $app

    $report.stage = 'insert PAGE header field'
    Open-ProbeMenu 'PageMenu'
    Open-ProbeMenu 'HeaderFooterFields'
    Open-ProbeMenu 'InsertHeaderField'
    $null = Wait-RhwpState $app 'visible header field picker' { param($w) Probe-Id $w 'HeaderFooterFieldKind' }
    # PAGE is the first option and selected by default in this dialog.
    Confirm-Insertion
    $null = Wait-RhwpState $app 'committed header edit' {
        param($w) $app.MainWindowTitle -ceq ($name + ' * — RHWP') -and
            !(Probe-Id $w 'HeaderFooterFieldKind')
    }
    Save-ProbeDocument

    $report.stage = 'insert endnote'
    $window = Wait-RhwpState $app 'visible body paragraph' { param($w) Find-BodyParagraph $w }
    $bounds = (Find-BodyParagraph $window).Current.BoundingRectangle
    Assert-RhwpForeground $app
    [RhwpAcceptanceInput]::Click([int]($bounds.Left + $bounds.Width/2),[int]($bounds.Top + $bounds.Height/2),$app.Id)
    $null = Wait-RhwpState $app 'focused body input' { Test-RhwpFocus $app 'DirectEditorInput' }
    Send-RhwpKeys $app @(0x23)
    Open-ProbeMenu 'InsertMenu'
    Open-ProbeMenu 'InsertEndnote'
    $editType = [System.Windows.Automation.ControlType]::Edit
    $window = Wait-RhwpState $app 'visible endnote text box' { param($w) Probe-Name $w '미주 내용' $editType }
    $edit = Probe-Name $window '미주 내용' $editType
    $value = $edit.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
    $value.SetValue($noteText)
    if ($value.Current.Value -cne $noteText) { throw 'The endnote box did not contain the exact entered text.' }
    Confirm-Insertion
    $null = Wait-RhwpState $app 'committed endnote edit' {
        param($w) $app.MainWindowTitle -ceq ($name + ' * — RHWP') -and !(Probe-Name $w '미주 내용' $editType)
    }

    $report.stage = 'save'
    Save-ProbeDocument
    Close-CleanProbe
    $report.savedSha256 = (Get-FileHash -LiteralPath $copy).Hash
    if ($report.savedSha256 -ceq $sourceHash) { throw 'The saved HWPX did not change.' }

    $report.stage = 'reopen'
    $app = Start-RhwpProbe $exe $copy
    $null = Wait-RhwpState $app 'reopened HWPX with its original body text' {
        param($w) $app.MainWindowTitle -ceq $saveTitle -and [bool](Find-BodyParagraph $w)
    }
    Close-CleanProbe
    $report.features = Read-HwpxFeatures $copy $noteText
    if ($report.features.pageFields -ne 1 -or $report.features.endnotes -ne 1 -or
        $report.features.matchingEndnotes -ne 1) { throw 'The reopened file did not contain one PAGE header field and the entered endnote.' }
    if ((Get-FileHash -LiteralPath $copy).Hash -cne $report.savedSha256 -or
        (Get-FileHash -LiteralPath $source).Hash -cne $sourceHash) { throw 'Reopening changed the saved copy or modified the original.' }
    $report.stage = 'complete'
    $report.status = 'passed'
} catch {
    $report.error = $_.Exception.Message
    throw
} finally {
    try {
        if ($app) {
            try { $null = Stop-RhwpProbe $app }
            finally { $app.Dispose() }
        }
    } finally {
        try { if ($folder) { Remove-Item -LiteralPath $folder.FullName -Recurse -Force } }
        finally {
            $report.elapsedMs = $clock.ElapsedMilliseconds
            Write-RhwpEvidence $Evidence $report
        }
    }
}
