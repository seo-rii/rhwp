[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $AppPath,
    [Parameter(Mandatory)][string] $Fixture,
    [Parameter(Mandatory)][string] $Evidence,
    [string] $ExpectedNativeSha256
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'NativeGuiProbe.Helpers.ps1')
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.IO.Compression.FileSystem

Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Text;

public static class RhwpFileExportPicker
{
    [DllImport("user32.dll")]
    public static extern IntPtr GetWindow(IntPtr window, uint command);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "SendMessageW")]
    public static extern IntPtr GetEditText(IntPtr window, uint message, IntPtr capacity, StringBuilder text);
}
'@

function Test-Visible($element) {
    return $element -and -not $element.Current.IsOffscreen -and -not $element.Current.BoundingRectangle.IsEmpty
}

function Click-Control($element, [int] $processId) {
    if (-not (Test-Visible $element) -or -not $element.Current.IsEnabled -or
        $element.Current.ProcessId -ne $processId -or
        -not [RhwpAcceptanceInput]::IsForegroundProcess($processId)) {
        throw 'The expected foreground control is unavailable.'
    }
    $box = $element.Current.BoundingRectangle
    [RhwpAcceptanceInput]::Click([int]($box.Left + $box.Width / 2), [int]($box.Top + $box.Height / 2), $processId)
}

function Find-PageNavigation($window) {
    $condition = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::NameProperty, '다음 쪽')
    return $window.FindAll([System.Windows.Automation.TreeScope]::Descendants, $condition) |
        Where-Object { (Test-Visible $_) -and $_.Current.IsEnabled -and
            $_.Current.ControlType -eq [System.Windows.Automation.ControlType]::MenuItem } | Select-Object -First 1
}

function Get-OwnedForeground([IntPtr] $editorWindow) {
    $handle = [RhwpAcceptanceInput]::GetForegroundWindow()
    if ($handle -eq [IntPtr]::Zero -or $handle -eq $editorWindow) { return }

    # GW_OWNER restricts input to the dialog opened by the exact editor window.
    $owner = [RhwpFileExportPicker]::GetWindow($handle, 4)
    for ($depth = 0; $depth -lt 8 -and $owner -ne [IntPtr]::Zero -and $owner -ne $editorWindow; $depth++) {
        $owner = [RhwpFileExportPicker]::GetWindow($owner, 4)
    }
    if ($owner -eq $editorWindow) {
        return @{ Handle = $handle; Dialog = [System.Windows.Automation.AutomationElement]::FromHandle($handle) }
    }
}

function Get-NativeSavePicker([IntPtr] $editorWindow) {
    $owned = Get-OwnedForeground $editorWindow
    if (-not $owned) { return }
    $dialog = $owned.Dialog
    if ($dialog.Current.ClassName -ne '#32770' -or -not (Test-Visible $dialog)) { return }

    $condition = [System.Windows.Automation.OrCondition]::new(
        [System.Windows.Automation.PropertyCondition]::new(
            [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
            [System.Windows.Automation.ControlType]::Edit),
        [System.Windows.Automation.PropertyCondition]::new(
            [System.Windows.Automation.AutomationElement]::ClassNameProperty, 'Edit'))
    $filename = $dialog.FindAll([System.Windows.Automation.TreeScope]::Descendants, $condition) |
        Where-Object { (Test-Visible $_) -and $_.Current.IsEnabled -and
            ($_.Current.AutomationId -in @('1001', '1148') -or
                $_.Current.Name.Trim().TrimEnd(':').Replace('&', '').Trim() -in @('File name', '파일 이름')) } |
        Select-Object -First 1
    $save = Find-RhwpId $dialog '1'
    if (-not (Test-Visible $save) -or $save.Current.Name.Replace('&', '') -notin @('Save', '저장')) {
        $button = [System.Windows.Automation.PropertyCondition]::new(
            [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
            [System.Windows.Automation.ControlType]::Button)
        $save = $dialog.FindAll([System.Windows.Automation.TreeScope]::Descendants, $button) |
            Where-Object { (Test-Visible $_) -and $_.Current.Name.Replace('&', '') -in @('Save', '저장') } |
            Select-Object -First 1
    }
    if ($filename -and $save -and $save.Current.IsEnabled) {
        return @{ Handle = $owned.Handle; Dialog = $dialog; FileName = $filename }
    }
}

function Submit-PickerFileName($currentPicker, [string] $path) {
    $field = $currentPicker.FileName
    $handle = [IntPtr]$field.Current.NativeWindowHandle
    $pickerProcess = $currentPicker.Dialog.Current.ProcessId
    Click-Control $field $pickerProcess
    $priorClipboard = [System.Windows.Forms.Clipboard]::GetDataObject()
    try {
        [System.Windows.Forms.Clipboard]::SetText($path)
        $deadline = [DateTime]::UtcNow.AddSeconds(8)
        $pasted = $false
        do {
            $focused = [System.Windows.Automation.AutomationElement]::FocusedElement
            $nativeFocus = [RhwpAcceptanceInput]::NativeFocus()
            if ([RhwpAcceptanceInput]::GetForegroundWindow() -ne $currentPicker.Handle) {
                throw 'The save picker lost foreground focus.'
            }
            if ($field.Equals($focused) -or ($handle -ne [IntPtr]::Zero -and $handle -eq $nativeFocus)) {
                if (-not $pasted) {
                    # Native key input updates the shell filename model as well as the Edit text.
                    [RhwpAcceptanceInput]::Press([UInt16[]]@(0x11, 0x41))
                    [RhwpAcceptanceInput]::Press([UInt16[]]@(0x11, 0x56))
                    $pasted = $true
                }
                if ($handle -ne [IntPtr]::Zero) {
                    $text = [Text.StringBuilder]::new($path.Length + 32)
                    $null = [RhwpFileExportPicker]::GetEditText($handle, 0x000D, [IntPtr]$text.Capacity, $text)
                    $readBack = $text.ToString()
                }
                else {
                    $readBack = $field.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.Value
                }
                if ($readBack -ceq $path) {
                    [RhwpAcceptanceInput]::Press([UInt16[]]@(0x0D))
                    return $readBack
                }
            }
            Start-Sleep -Milliseconds 100
        } while ([DateTime]::UtcNow -lt $deadline)
        throw 'The save picker filename field did not receive the typed destination.'
    }
    finally {
        if ($priorClipboard) { [System.Windows.Forms.Clipboard]::SetDataObject($priorClipboard, $true) }
        else { [System.Windows.Forms.Clipboard]::Clear() }
    }
}

function Find-NamedControl($window, [string] $name, $controlType) {
    $type = [System.Windows.Automation.AutomationElement]
    $condition = [System.Windows.Automation.AndCondition]::new(
        [System.Windows.Automation.PropertyCondition]::new($type::NameProperty, $name),
        [System.Windows.Automation.PropertyCondition]::new($type::ControlTypeProperty, $controlType))
    $window.FindAll([System.Windows.Automation.TreeScope]::Descendants, $condition) |
        Where-Object { (Test-Visible $_) -and $_.Current.IsEnabled } | Select-Object -First 1
}

function Open-FileMenu($window, [string] $command) {
    Click-Control (Find-RhwpId $window 'FileMenu') $app.Id
    $window = Wait-RhwpState $app "the File menu exposes $command" {
        param($w)
        $item = Find-RhwpId $w $command
        (Test-Visible $item) -and $item.Current.IsEnabled
    } 10
    # The popup publishes its peers before its entrance transition finishes.
    Start-Sleep -Milliseconds 350
    return $window
}

function Find-BodyParagraph($window, [string] $text) {
    $canvas = Find-RhwpId $window 'DocumentCanvas'
    if ($canvas) {
        Find-RhwpClass $canvas 'DocumentParagraph' | Where-Object {
            $_.Current.Name -ceq $text -and (Test-Visible $_)
        } | Select-Object -First 1
    }
}

function Export-ThroughFileMenu($window, [string] $command, [string] $path) {
    $window = Open-FileMenu $window $command
    $item = Find-RhwpId $window $command
    $itemName = $item.Current.Name
    Assert-RhwpForeground $app
    $item.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()

    $deadline = [DateTime]::UtcNow.AddSeconds(20)
    $picker = $null
    do {
        try { $picker = Get-NativeSavePicker $editorWindow }
        catch [System.Windows.Automation.ElementNotAvailableException] {}
        if (-not $picker) { Start-Sleep -Milliseconds 150 }
    } while (-not $picker -and [DateTime]::UtcNow -lt $deadline)
    if (-not $picker) {
        $status = Find-RhwpId $window 'DocumentStatus'
        $foreground = [RhwpAcceptanceInput]::GetForegroundWindow()
        $foregroundElement = [System.Windows.Automation.AutomationElement]::FromHandle($foreground)
        $result.pickerDiagnostic = [ordered]@{
            status = $status.Current.Name
            foreground = $foreground.ToInt64()
            foregroundClass = $foregroundElement.Current.ClassName
            foregroundName = $foregroundElement.Current.Name
        }
        throw "The editor did not open the native save picker for $command. Status [$($status.Current.Name)]."
    }

    $dialogName = $picker.Dialog.Current.Name
    $enteredPath = Submit-PickerFileName $picker $path
    $expectedStatus = '문서를 내보냈습니다. ' + [IO.Path]::GetFileName($path)
    $null = Wait-RhwpState $app "$command to publish the requested filename" {
        param($w)
        $status = Find-RhwpId $w 'DocumentStatus'
        if (-not $status) { return $false }
        $message = $status.Current.Name
        if ($message.StartsWith('문서를 내보냈습니다.') -and $message -cne $expectedStatus) {
            throw "The picker confirmed a different filename. Editor status [$message]."
        }
        if ($message.StartsWith('문서를 내보낼 수 없습니다.')) { throw $message }
        $message -ceq $expectedStatus -and (Test-Path -LiteralPath $path -PathType Leaf)
    } 35
    [ordered]@{
        menuLabel = $itemName
        picker = $dialogName
        pickerFileName = $enteredPath
        file = [IO.Path]::GetFileName($path)
        bytes = (Get-Item -LiteralPath $path).Length
        sha256 = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
    }
}

function Test-PublishedMarkup([string] $path, [bool] $expectsWord) {
    $markup = [IO.File]::ReadAllText($path, [Text.UTF8Encoding]::new($false, $true))
    $body = [regex]::Match($markup, '(?is)<body\b[^>]*>(.*?)</body>')
    if ($markup -notmatch '(?is)^\s*(?:<!DOCTYPE html>\s*)?<html\b' -or
        $markup -notmatch '(?is)</html>\s*$' -or -not $body.Success) {
        throw 'Export did not produce a complete UTF-8 HTML document.'
    }
    $isWord = $markup.Contains('urn:schemas-microsoft-com:office:word')
    if ($isWord -ne $expectsWord) { throw 'Export used the wrong HTML wrapper for the requested format.' }
    if (-not $expectsWord -and $markup -notmatch '(?i)<!DOCTYPE html>') {
        throw 'The standalone HTML document does not declare its document type.'
    }
    $bodyText = [Net.WebUtility]::HtmlDecode(($body.Groups[1].Value -replace '<[^>]*>', ''))
    if (-not $bodyText.Contains('first page') -or -not $bodyText.Contains("731$marker")) {
        throw 'Export did not include the first page and the unsaved second-page edit.'
    }
}

function Read-PackageXml($package, [string] $name) {
    $part = $package.GetEntry($name)
    if (-not $part) { throw "The Word package is missing $name." }
    $stream = $part.Open()
    try {
        $xml = [Xml.XmlDocument]::new()
        $xml.XmlResolver = $null
        $xml.Load($stream)
        return ,$xml
    }
    finally { $stream.Dispose() }
}

function Test-WordPackage([string] $path, [string] $secondPageText) {
    $package = [IO.Compression.ZipFile]::OpenRead($path)
    try {
        $types = Read-PackageXml $package '[Content_Types].xml'
        $rels = Read-PackageXml $package '_rels/.rels'
        $main = Read-PackageXml $package 'word/document.xml'
        $ns = [Xml.XmlNamespaceManager]::new($main.NameTable)
        $ns.AddNamespace('ct', 'http://schemas.openxmlformats.org/package/2006/content-types')
        $ns.AddNamespace('pr', 'http://schemas.openxmlformats.org/package/2006/relationships')
        $ns.AddNamespace('w', 'http://schemas.openxmlformats.org/wordprocessingml/2006/main')
        $type = $types.SelectSingleNode('/ct:Types/ct:Override[@PartName="/word/document.xml"]', $ns)
        $office = 'http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument'
        $root = $rels.SelectSingleNode("/pr:Relationships/pr:Relationship[@Type='$office']", $ns)
        if (-not $type -or $type.GetAttribute('ContentType') -cne 'application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml' -or
            -not $root -or $root.GetAttribute('TargetMode') -eq 'External' -or
            $root.GetAttribute('Target').TrimStart('/') -cne 'word/document.xml') {
            throw 'The Office package does not declare its main WordprocessingML document.'
        }

        $body = $main.SelectSingleNode('/w:document/w:body', $ns)
        if (-not $body -or $body.SelectSingleNode('.//w:altChunk', $ns) -or
            @($package.Entries | Where-Object { $_.FullName -match '\.html?$' }).Count -gt 0) {
            throw 'The Word package did not provide a native WordprocessingML body.'
        }
        $paragraphs = @($body.SelectNodes('.//w:p', $ns) | ForEach-Object {
            ($_.SelectNodes('.//w:t', $ns) | ForEach-Object { $_.InnerText }) -join ''
        })
        $first = [Array]::IndexOf($paragraphs, 'first page')
        $second = [Array]::IndexOf($paragraphs, $secondPageText)
        if ($first -lt 0 -or $second -le $first) {
            throw 'The Word paragraphs do not contain the first page followed by the live second-page edit.'
        }
        $secondParagraph = $body.SelectNodes('.//w:p', $ns).Item($second)
        if (-not $secondParagraph.SelectSingleNode('./w:pPr/w:pageBreakBefore', $ns)) {
            throw 'The explicit page break before the edited second page was lost.'
        }
        return [ordered]@{ mainPart = 'word/document.xml'; paragraphs = $paragraphs.Count; unsavedParagraph = $secondPageText; pageBreak = $true }
    }
    finally { $package.Dispose() }
}

function Open-RecentDocuments($window, [string] $expectedId) {
    $window = Open-FileMenu $window 'RecentDocumentsMenu'
    $recent = Find-RhwpId $window 'RecentDocumentsMenu'
    $expand = $null
    if ($recent.TryGetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern, [ref]$expand)) {
        $expand.Expand()
    }
    else { Click-Control $recent $app.Id }
    Wait-RhwpState $app "the recent documents submenu to show $expectedId" {
        param($w) Test-Visible (Find-RhwpId $w $expectedId)
    } 12
}

function Wait-BlankDocument($process) {
    $window = Wait-RhwpState $process 'the default new document and File menu' {
        param($w)
        $process.MainWindowTitle.Contains('새 문서') -and (Test-Visible (Find-RhwpId $w 'FileMenu')) -and
            (Find-RhwpId $w 'PagePosition').Current.Name -match '^1\s*/\s*1쪽$'
    } 35
    Set-RhwpForeground $process
    return $window
}

function Close-CleanDocument($process) {
    if (-not $process.CloseMainWindow() -or -not $process.WaitForExit(15000) -or $process.ExitCode -ne 0) {
        throw 'The editor did not exit normally after the recent documents check.'
    }
}

$exe = (Resolve-Path -LiteralPath $AppPath).Path
$document = (Resolve-Path -LiteralPath $Fixture).Path
$evidencePath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Evidence)
$directory = [IO.Path]::GetDirectoryName($evidencePath)
$null = [IO.Directory]::CreateDirectory($directory)
$base = [IO.Path]::GetFileNameWithoutExtension($evidencePath)
$wordPath = Join-Path $directory ($base + '.doc')
$docxPath = Join-Path $directory ($base + '.docx')
$htmlPath = Join-Path $directory ($base + '.html')
foreach ($targetPath in @($wordPath, $docxPath, $htmlPath)) {
    if ($targetPath -ieq $evidencePath -or (Test-Path -LiteralPath $targetPath)) {
        throw 'Use a new evidence path with separate Word and HTML destinations.'
    }
}

$recentFile = Join-Path $env:LOCALAPPDATA 'rhwp\WinUI\recent-documents.json'
$recentBackup = $null
$recentIsolated = $false
$app = $null
$result = [ordered]@{
    status = 'failed'
    stage = 'open the two-page fixture'
    sourceRevision = $env:RHWP_APP_SOURCE
    executableSha256 = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash.ToLowerInvariant()
    fixtureSha256 = (Get-FileHash -LiteralPath $document -Algorithm SHA256).Hash.ToLowerInvariant()
    cleanExit = $false
}

try {
    if ([IO.File]::Exists($recentFile)) {
        $recentBackup = $recentFile + '.' + [Guid]::NewGuid().ToString('N') + '.probe'
        [IO.File]::Move($recentFile, $recentBackup)
    }
    $recentIsolated = $true
    $app = Start-RhwpProbe $exe $document
    $window = Wait-RhwpState $app 'the controlled two-page document and first paragraph' {
        param($w)
        $status = Find-RhwpId $w 'DocumentStatus'
        $position = Find-RhwpId $w 'PagePosition'
        $app.MainWindowTitle.Contains([IO.Path]::GetFileName($document)) -and $status -and
            [string]::IsNullOrEmpty($status.Current.Name) -and $position -and
            $position.Current.Name -match '^1\s*/\s*2쪽$' -and (Find-BodyParagraph $w 'first page')
    } 35
    $editorWindow = $app.MainWindowHandle
    $cleanTitle = $app.MainWindowTitle
    $native = $app.Modules | Where-Object { $_.ModuleName -ieq 'rhwp_native_ffi.dll' } | Select-Object -First 1
    if (-not $native) { throw 'The editor did not load the Native DLL.' }
    $result.nativeSha256 = (Get-FileHash -LiteralPath $native.FileName -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($ExpectedNativeSha256 -and $result.nativeSha256 -ine $ExpectedNativeSha256) {
        throw 'The running app used a different Native DLL.'
    }
    $state = $null
    if ($window.TryGetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern, [ref]$state) -and
        $state.Current.CanMaximize) {
        $state.SetWindowVisualState([System.Windows.Automation.WindowVisualState]::Maximized)
    }
    Set-RhwpForeground $app

    $result.stage = 'check File commands and invoke Page Setup'
    $window = Open-FileMenu $window 'FilePageSetup'
    $result.fileCommands = [ordered]@{}
    foreach ($id in @('NewDocumentMenu', 'RecentDocumentsMenu', 'ExportDocumentPdf', 'ExportDocxDocument', 'ExportWordDocument', 'ExportHtmlDocument',
        'FilePageSetup', 'PrintPreviewMenu', 'PrintDocumentMenu')) {
        $command = Find-RhwpId $window $id
        if (-not $command -or -not $command.Current.IsEnabled) {
            throw "The File menu did not expose the enabled $id command."
        }
        $result.fileCommands[$id] = $command.Current.Name
    }
    $menuType = [System.Windows.Automation.ControlType]::MenuItem
    $formatGroup = Find-NamedControl $window '한글 형식으로 저장' $menuType
    if (-not $formatGroup) { throw 'The File menu did not expose the native HWP/HWPX save group.' }
    $expand = $null
    if ($formatGroup.TryGetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern, [ref]$expand)) {
        $expand.Expand()
    }
    else { Click-Control $formatGroup $app.Id }
    $window = Wait-RhwpState $app 'the HWP and HWPX save commands in the File submenu' {
        param($w)
        (Test-Visible (Find-RhwpId $w 'SaveAsHwp')) -and (Test-Visible (Find-RhwpId $w 'SaveAsHwpx'))
    } 10
    foreach ($id in @('SaveAsHwp', 'SaveAsHwpx')) {
        $command = Find-RhwpId $window $id
        if (-not $command.Current.IsEnabled) { throw "The $id command is disabled for an open document." }
        $result.fileCommands[$id] = $command.Current.Name
    }
    Send-RhwpKeys $app @(0x1B)
    $window = Wait-RhwpState $app 'the HWP/HWPX submenu to close' {
        param($w) -not (Test-Visible (Find-RhwpId $w 'SaveAsHwp'))
    } 10
    if (-not (Test-Visible (Find-RhwpId $window 'FilePageSetup'))) {
        $window = Open-FileMenu $window 'FilePageSetup'
    }
    (Find-RhwpId $window 'FilePageSetup').GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    $null = Wait-RhwpState $app 'the File command opens the owned native paper settings window' {
        $owned = Get-OwnedForeground $editorWindow
        $owned -and $owned.Dialog.Current.ProcessId -eq $app.Id -and
            (Test-Visible (Find-RhwpId $owned.Dialog 'PaperOrientation')) -and
            (Test-Visible (Find-RhwpId $owned.Dialog 'PropertyClose'))
    } 12
    $paperWindow = (Get-OwnedForeground $editorWindow).Dialog
    Click-Control (Find-RhwpId $paperWindow 'PropertyClose') $app.Id
    $window = Wait-RhwpState $app 'File Page Setup cancels without a document edit' {
        (Get-OwnedForeground $editorWindow) -eq $null -and $app.MainWindowTitle -ceq $cleanTitle
    } 10
    Set-RhwpForeground $app
    $result.pageSetupOpenedAndCancelled = $true

    $result.stage = 'type an unsaved marker on page two'
    Click-Control (Find-RhwpId $window 'ViewMenu') $app.Id
    $window = Wait-RhwpState $app 'next page in the View menu' { param($w) Find-PageNavigation $w } 10
    (Find-PageNavigation $window).GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    $window = Wait-RhwpState $app 'page two and the editable marker paragraph' {
        param($w)
        (Find-RhwpId $w 'PagePosition').Current.Name -ceq '2 / 2쪽' -and (Find-BodyParagraph $w '731')
    } 15
    Click-Control (Find-BodyParagraph $window '731') $app.Id
    $null = Wait-RhwpState $app 'the clicked second-page paragraph has editor focus' {
        Test-RhwpFocus $app 'DirectEditorInput'
    } 10
    Send-RhwpKeys $app @(0x23)
    $marker = (Get-Random -Minimum 1000000 -Maximum 9999999).ToString([Globalization.CultureInfo]::InvariantCulture)
    Send-RhwpDigits $app $marker
    $window = Wait-RhwpState $app 'the live second-page marker is dirty' {
        param($w)
        $app.MainWindowTitle.Contains(' * ') -and ((Read-RhwpParagraphs $w) -ccontains "731$marker")
    } 15
    $dirtyTitle = $app.MainWindowTitle
    $result.unsavedMarker = "731$marker"

    $result.stage = 'publish the editable WordprocessingML document'
    $result.docx = Export-ThroughFileMenu $window 'ExportDocxDocument' $docxPath
    $result.docx.structure = Test-WordPackage $docxPath $result.unsavedMarker
    if ($app.MainWindowTitle -cne $dirtyTitle) { throw 'DOCX export changed the dirty document title.' }

    $result.stage = 'publish the Word-compatible copy'
    $result.word = Export-ThroughFileMenu $window 'ExportWordDocument' $wordPath
    Test-PublishedMarkup $wordPath $true
    if ($app.MainWindowTitle -cne $dirtyTitle) { throw 'Word export changed the dirty document title.' }

    $result.stage = 'publish the standalone HTML copy'
    $window = Wait-RhwpState $app 'the original edited document is active again' {
        param($w) $app.MainWindowTitle -ceq $dirtyTitle -and (Test-Visible (Find-RhwpId $w 'FileMenu'))
    } 10
    $result.html = Export-ThroughFileMenu $window 'ExportHtmlDocument' $htmlPath
    Test-PublishedMarkup $htmlPath $false
    if ($app.MainWindowTitle -cne $dirtyTitle -or
        (Get-FileHash -LiteralPath $document -Algorithm SHA256).Hash -ine $result.fixtureSha256) {
        throw 'Markup export changed the dirty title or wrote to the source HWPX.'
    }
    $result.originalKeptDirty = $true
    $result.sourceUnchanged = $true

    $result.stage = 'discard the live edit and exit'
    $buttonType = [System.Windows.Automation.ControlType]::Button
    if (-not $app.CloseMainWindow()) { throw 'Could not close the edited window.' }
    $window = Wait-RhwpState $app 'the original unsaved document still offers Discard' {
        param($w) Find-NamedControl $w '저장 안함' $buttonType
    } 10
    Click-Control (Find-NamedControl $window '저장 안함' $buttonType) $app.Id
    if (-not $app.WaitForExit(15000) -or $app.ExitCode -ne 0) {
        throw 'The editor did not exit normally after discarding the unsaved edit.'
    }
    if ((Get-FileHash -LiteralPath $document -Algorithm SHA256).Hash -ine $result.fixtureSha256) {
        throw 'The discarded edit changed the source fixture.'
    }
    $app.Dispose()
    $app = $null

    $result.stage = 'reopen the saved fixture from Recent Documents after a restart'
    $app = Start-RhwpProbe $exe
    $window = Wait-BlankDocument $app
    $window = Open-RecentDocuments $window 'RecentDocument1'
    $firstRecent = Find-RhwpId $window 'RecentDocument1'
    $recentName = $firstRecent.Current.Name
    if (-not $recentName.Contains([IO.Path]::GetFileName($document)) -or
        (Test-Visible (Find-RhwpId $window 'RecentDocument2'))) {
        throw 'The recent menu must list the opened source once and exclude all three exported copies.'
    }
    $firstRecent.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    $window = Wait-RhwpState $app 'the reopened recent fixture to display its original first page' {
        param($w)
        $app.MainWindowTitle.Contains([IO.Path]::GetFileName($document)) -and
            -not $app.MainWindowTitle.Contains(' * ') -and
            (Find-RhwpId $w 'PagePosition').Current.Name -match '^1\s*/\s*2쪽$' -and (Find-BodyParagraph $w 'first page')
    } 35
    $result.recentDocuments = [ordered]@{ reopened = $recentName; exportsExcluded = $true }
    $result.stage = 'clear Recent Documents and verify the empty menu after another restart'
    $window = Open-RecentDocuments $window 'ClearRecentDocuments'
    (Find-RhwpId $window 'ClearRecentDocuments').GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    $window = Wait-RhwpState $app 'the clear-list confirmation button' {
        param($w) Find-NamedControl $w '지우기' $buttonType
    } 12
    Click-Control (Find-NamedControl $window '지우기' $buttonType) $app.Id
    $null = Wait-RhwpState $app 'the recent list to be cleared on disk' {
        if (-not [IO.File]::Exists($recentFile)) { return $true }
        try {
            $stored = [IO.File]::ReadAllText($recentFile) | ConvertFrom-Json
            return @($stored | Where-Object { $_ }).Count -eq 0
        }
        catch [IO.IOException] { return $false }
    } 12
    Close-CleanDocument $app
    $app.Dispose()
    $app = $null
    $app = Start-RhwpProbe $exe
    $window = Wait-BlankDocument $app
    $window = Open-FileMenu $window 'NewDocumentMenu'
    $emptyRecent = Find-RhwpId $window 'RecentDocumentsMenu'
    if (-not (Test-Visible $emptyRecent) -or $emptyRecent.Current.IsEnabled -or
        (Test-Visible (Find-RhwpId $window 'RecentDocument1'))) {
        throw 'The recent list was not empty after clearing it and restarting.'
    }
    $result.recentDocuments.emptyAfterRestart = $true
    Send-RhwpKeys $app @(0x1B)
    Close-CleanDocument $app
    $result.cleanExit = $true
    $result.status = 'passed'
}
catch {
    $result.error = $_.Exception.Message
    throw
}
finally {
    try {
        if ($app) {
            if ($result.cleanExit) { $app.Dispose() }
            else { $result.cleanupClosed = Stop-RhwpProbe $app }
        }
    }
    finally {
        try {
            if ($recentIsolated) {
                [IO.File]::Delete($recentFile)
                if ($recentBackup) { [IO.File]::Move($recentBackup, $recentFile) }
            }
        }
        finally { Write-RhwpEvidence $evidencePath $result }
    }
}
