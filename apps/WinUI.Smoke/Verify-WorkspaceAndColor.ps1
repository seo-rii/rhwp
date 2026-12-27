[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $AppPath,
    [Parameter(Mandatory)][string] $Fixture,
    [Parameter(Mandatory)][string] $Helpers,
    [Parameter(Mandatory)][string] $Evidence,
    [ValidateSet('All','Color','Toolbar','Settings','Panels')][string] $Scenario = 'All',
    [string] $SmokePath
)
$ErrorActionPreference = 'Stop'
. $Helpers
. (Join-Path $PSScriptRoot 'PhysicalProbeForeground.ps1')
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
$exe = (Resolve-Path $AppPath).Path
$app = $null
$temp = Join-Path ([IO.Path]::GetTempPath()) ('rhwp-workspace-' + [Guid]::NewGuid().ToString('N') + '.hwpx')
$settings = Join-Path $env:LOCALAPPDATA 'rhwp/WinUI/settings.json'
$previous = if (Test-Path -LiteralPath $settings) { [IO.File]::ReadAllBytes($settings) }
$report = [ordered]@{status='failed'; executableSha256=(Get-FileHash $exe).Hash; stage='load fixture'; scenario=$Scenario}
$sample = '안녕 Hello 123'

function Read-ClipboardText {
    try { return Get-Clipboard -Raw -ErrorAction Stop }
    catch {
        for ($cause=$_.Exception; $null -ne $cause; $cause=$cause.InnerException) {
            # CLIPBRD_E_CANT_OPEN can occur while the editor is flushing its clipboard formats.
            if ($cause.HResult -eq -2147221040) { return $null }
        }
        throw
    }
}

function Test-PublishedDocumentFragment([string]$expected) {
    # Read the real registered Win32 format from this separate process after Flush.
    # Other applications can still consume the plain-text and HTML representations.
    if (!('RhwpClipboardProbe' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class RhwpClipboardProbe {
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] private static extern uint RegisterClipboardFormat(string name);
    [DllImport("user32.dll")] private static extern bool OpenClipboard(IntPtr window);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern IntPtr GetClipboardData(uint format);
    [DllImport("kernel32.dll")] private static extern UIntPtr GlobalSize(IntPtr memory);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalLock(IntPtr memory);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr memory);
    public static byte[] Read() {
        uint format = RegisterClipboardFormat("application/vnd.rhwp.fragment.v1+hwpx");
        if (!OpenClipboard(IntPtr.Zero)) return null;
        try {
            IntPtr handle = GetClipboardData(format);
            if (handle == IntPtr.Zero) return null;
            ulong size = GlobalSize(handle).ToUInt64();
            if (size == 0 || size > 16777216) return null;
            IntPtr data = GlobalLock(handle);
            if (data == IntPtr.Zero) return null;
            try {
                var bytes = new byte[(int)size];
                Marshal.Copy(data, bytes, 0, bytes.Length);
                return bytes;
            } finally { GlobalUnlock(handle); }
        } finally { CloseClipboard(); }
    }
}
'@
    }
    $bytes=[RhwpClipboardProbe]::Read()
    if (!$bytes) { return $false }
    $stream=[IO.MemoryStream]::new($bytes,$false)
    $zip=$null
    $reader=$null
    try {
        $zip=[IO.Compression.ZipArchive]::new($stream,[IO.Compression.ZipArchiveMode]::Read,$true)
        $reader=[IO.StreamReader]::new($zip.GetEntry('Contents/section0.xml').Open())
        $section=[xml]$reader.ReadToEnd()
        return (@($section.SelectNodes("//*[local-name()='t']") | ForEach-Object InnerText) -join '') -ceq $expected
    } finally {
        if ($reader) { $reader.Dispose() }
        if ($zip) { $zip.Dispose() }
        $stream.Dispose()
    }
}

function Control($root, [string]$id) {
    $ae=[System.Windows.Automation.AutomationElement]
    $condition=[System.Windows.Automation.AndCondition]::new(
        [System.Windows.Automation.PropertyCondition]::new($ae::AutomationIdProperty,$id),
        [System.Windows.Automation.PropertyCondition]::new($ae::IsOffscreenProperty,$false))
    foreach ($element in $root.FindAll([System.Windows.Automation.TreeScope]::Descendants,$condition)) {
        $bounds=$element.Current.BoundingRectangle
        if (-not $bounds.IsEmpty -and $bounds.Width -gt 0 -and $bounds.Height -gt 0) { return $element }
    }
}
function Click($v) {
    if (!$v -or !$v.Current.IsEnabled) { throw 'Unavailable control.' }
    Assert-RhwpForeground $app
    $r=$v.Current.BoundingRectangle
    [RhwpAcceptanceInput]::Click([int]($r.Left+$r.Width/2), [int]($r.Top+$r.Height/2), $app.Id)
}
function Invoke-Control($w, [string]$id) {
    $v=Control $w $id
    if (!$v) { throw "Missing $id" }
    $pattern=$null
    if ($v.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern,[ref]$pattern)) { $pattern.Invoke() }
    else { Click $v }
}
function Wait-Control([string]$id) {
    Wait-RhwpState $app $id { param($w) Control $w $id } 20
}
function Select-Menu([string]$menu, [string]$item) {
    $w=Wait-Control $menu
    Click (Control $w $menu)
    $w=Wait-Control $item
    Invoke-Control $w $item
}
function Select-SettingsPage($dialog, [string]$id, [string]$caption, [string]$expected) {
    $tab=Find-RhwpId $dialog $id
    $selection=$null
    if ($tab -and $tab.TryGetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern,[ref]$selection)) {
        $selection.Select()
    } else {
        $name=[System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::NameProperty,$caption)
        $header=$dialog.FindAll([System.Windows.Automation.TreeScope]::Descendants,$name) |
            Where-Object { !$_.Current.IsOffscreen -and !$_.Current.BoundingRectangle.IsEmpty } | Select-Object -First 1
        Click $header
    }
    $null=Wait-RhwpState $app $expected { Control $dialog $expected }
}
function Read-Runs {
    $stream=[IO.File]::Open($temp,[IO.FileMode]::Open,[IO.FileAccess]::Read,([IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete))
    $zip=$null
    try {
        $zip=[IO.Compression.ZipArchive]::new($stream,[IO.Compression.ZipArchiveMode]::Read,$true)
        $xml=@()
        foreach ($p in @('Contents/header.xml','Contents/section0.xml')) {
            $s=[IO.StreamReader]::new($zip.GetEntry($p).Open())
            try { $xml+=,([xml]$s.ReadToEnd()) } finally { $s.Dispose() }
        }
        $faces=@{}
        foreach ($group in $xml[0].SelectNodes("//*[local-name()='fontface']")) {
            if ($group.GetAttribute('lang') -ine 'LATIN') { continue }
            foreach ($f in $group.SelectNodes("./*[local-name()='font']")) { $faces[$f.GetAttribute('id')]=$f.GetAttribute('face') }
        }
        $families=@{}
        $colors=@{}
        $italics=@{}
        foreach ($pr in $xml[0].SelectNodes("//*[local-name()='charPr']")) {
            $id=$pr.GetAttribute('id')
            $colors[$id]=$pr.GetAttribute('textColor')
            $italics[$id]=$null -ne $pr.SelectSingleNode("./*[local-name()='italic']")
            $ref=$pr.SelectSingleNode("./*[local-name()='fontRef']")
            if ($ref) { $families[$id]=$faces[$ref.GetAttribute('latin')] }
        }
        foreach ($run in $xml[1].SelectNodes("//*[local-name()='run'][*[local-name()='t']]")) {
            $id=$run.GetAttribute('charPrIDRef')
            [pscustomobject]@{text=(@($run.SelectNodes("./*[local-name()='t']") | ForEach-Object InnerText) -join '')
                color=$colors[$id];family=$families[$id];italic=$italics[$id]}
        }
    } finally {
        try { if ($zip) { $zip.Dispose() } } finally { $stream.Dispose() }
    }
}
function Save-And-Read([string]$text,[string]$color) {
    Send-RhwpKeys $app @(0x11,0x53)
    $null=Wait-RhwpState $app 'save committed' { -not $app.MainWindowTitle.Contains(' * ') } 20
    $null=Wait-RhwpState $app "saved $text with color $color" {
        try { @((Read-Runs) | Where-Object { $_.text -ceq $text -and $_.color -ieq $color }).Count -eq 1 }
        catch [IO.IOException] { $false }
    } 20
}

function Get-CharacterFormatting($runs) {
    # Saving can split or combine runs without changing their characters or formatting.
    foreach ($run in $runs) {
        foreach ($character in $run.text.ToCharArray()) {
            [pscustomobject]@{text=[string]$character;color=$run.color;family=$run.family;italic=$run.italic}
        }
    }
}

function Confirm-SavedItalic([bool]$enabled, $original, $proof) {
    $phase=if ($enabled) { 'applied' } else { 'restored' }
    $status=if ($enabled) { '기울임꼴 적용됨' } else { '' }
    $check=[ordered]@{expectedItalic=$enabled;expectedItemStatus=$status}
    $proof[$phase]=$check
    try {
        $null=Wait-RhwpState $app "italic button status $phase" {param($window)
            $button=Control $window 'ApplyItalic'
            if (!$button) { return $false }
            $check.itemStatus=$button.Current.ItemStatus
            return $check.itemStatus -ceq $status
        } 8
    } catch { $check.itemStatusError=$_.Exception.Message }

    $expected=@($original | Select-Object text,color,family,italic)
    $expected[-1].italic=$enabled
    Send-RhwpKeys $app @(0x11,0x53)
    $null=Wait-RhwpState $app "saved HWPX with only the final digit's italic $phase" {
        if ($app.MainWindowTitle.Contains(' * ')) { return $false }
        try { $check.reopenedRuns=@(Read-Runs) } catch [IO.IOException] { return $false }
        $actual=@(Get-CharacterFormatting $check.reopenedRuns)
        $check.matches=$actual.Count -eq $expected.Count -and
            @(Compare-Object $expected $actual -Property text,color,family,italic -CaseSensitive -SyncWindow 0).Count -eq 0
        return $check.matches
    } 20
    if ($check.itemStatusError) { throw $check.itemStatusError }
}
try {
    Copy-Item -LiteralPath $Fixture -Destination $temp
    $null=[IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($settings))
    [IO.File]::WriteAllText($settings,'{"Theme":1,"DefaultAgent":0}')
    $app=Start-RhwpProbe $exe $temp
    $w=Wait-RhwpState $app 'formatted source text' { param($x) @(Read-RhwpParagraphs $x) -ccontains $sample }
    $state=$w.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern)
    if ($state.Current.CanMaximize) { $state.SetWindowVisualState([System.Windows.Automation.WindowVisualState]::Maximized) }
    Set-RhwpForeground $app
    if ($Scenario -in @('All','Color')) {
        . (Join-Path $PSScriptRoot 'TableEdgePointer.ps1')
        $report.stage='selected range'
        $w=Wait-Control 'DocumentCanvas'
        $paragraph=Find-RhwpClass (Control $w 'DocumentCanvas') 'DocumentParagraph' | Where-Object { $_.Current.Name -ceq $sample } | Select-Object -First 1
        Click $paragraph
        $null=Wait-RhwpState $app 'keyboard input' { Test-RhwpFocus $app 'DirectEditorInput' }
        Send-RhwpKeys $app @(0x23)
        1..4 | ForEach-Object { Send-RhwpKeys $app @(0x25) }
        1..5 | ForEach-Object { Send-RhwpKeys $app @(0x10,0x25) }
        # Right-click the selected "Hello" and copy through the real menu,
        # then open it from the keyboard with the pointer outside the canvas.
        $bounds=$paragraph.Current.BoundingRectangle
        $pointer=[ordered]@{x=[int]($bounds.Left+$bounds.Width/2);y=[int]($bounds.Top+$bounds.Height/2)}
        if (!(Test-SystemCursor $pointer 32513 $report 'bodyCursor')) { throw 'The editable paragraph did not show an I-beam.' }
        foreach ($trigger in @('mouse','keyboard')) {
            Set-Clipboard -Value ('rhwp-context-'+[guid]::NewGuid().ToString('N'))
            if ($trigger -eq 'mouse') { [RhwpAcceptanceInput]::RightClick($pointer.x,$pointer.y,$app.Id) }
            else {
                $outside=(Control $w 'FormattingTextColor').Current.BoundingRectangle
                [TableEdgePointer]::Move([int]($outside.Left+$outside.Width/2),[int]($outside.Top+$outside.Height/2))
                Send-RhwpKeys $app @(0x10,0x79)
            }
            $w=Wait-Control 'ContextCopy'
            Invoke-Control $w 'ContextCopy'
            $copied=@{text=$null}
            $null=Wait-RhwpState $app 'original selection reached the Windows clipboard' { param($x)
                $copied.text=Read-ClipboardText
                $copied.text -ceq 'Hello'
            }
            $null=Wait-RhwpState $app 'selected HWPX fragment reached a separate Windows process' { param($x) Test-PublishedDocumentFragment 'Hello' }
            $report[($trigger+'ContextCopy')]=$copied.text
            $report[($trigger+'PortableFragment')]='Hello'
        }
        $w=Wait-Control 'FormattingTextColor'
        Invoke-Control $w 'FormattingTextColor'
        $w=Wait-Control 'TextColorSwatchC00000'
        Invoke-Control $w 'TextColorSwatchC00000'
        $null=Wait-RhwpState $app 'immediate range color' { param($x) $app.MainWindowTitle.Contains(' * ') -and !(Control $x 'TextColorSwatchC00000') }
        Save-And-Read 'Hello' '#C00000'
        $report.selected=(Read-Runs)
        $report.stage='bounded font flyout'
        Invoke-Control (Wait-Control 'FormattingFont') 'FormattingFont'
        $w=Wait-Control 'FontFamilySearch'
        $search=Control $w 'FontFamilySearch'
        $families=Control $w 'SystemFontFamilies'
        $rootBounds=$w.Current.BoundingRectangle
        $width=$search.Current.BoundingRectangle.Width
        $height=$families.Current.BoundingRectangle.Height
        if ($width -ge $rootBounds.Width*0.8 -or $height -ge $rootBounds.Height*0.7) { throw "The native font picker is not compact ($width x $height)." }
        $initial=@(Read-Runs | Where-Object { $_.text.Contains('Hello') })[0].family
        $chosen=if ($initial -ieq 'Arial') { 'Consolas' } else { 'Arial' }
        $search.SetFocus()
        $search.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue($chosen)
        Send-RhwpKeys $app @(0x0D)
        $null=Wait-RhwpState $app 'font applied and flyout closed' {param($x) !(Control $x 'FontFamilySearch') -and $app.MainWindowTitle.Contains(' * ')}
        Save-And-Read 'Hello' '#C00000'
        if (-not @(Read-Runs | Where-Object { $_.text.Contains('Hello') -and $_.family -ieq $chosen }).Count) { throw 'Selected font did not persist on the Latin text.' }
        $report.fontPopup=[ordered]@{width=$width;listHeight=$height;family=$chosen}
        $report.stage='caret custom color'
        Send-RhwpKeys $app @(0x23)
        $w=Wait-Control 'FormattingTextColor'
        Invoke-Control $w 'FormattingTextColor'
        $w=Wait-Control 'CustomCharacterColor'
        $expander=Control $w 'CustomCharacterColor'
        $expander.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
        $w=Wait-Control 'HexTextBox'
        $hex=Control $w 'HexTextBox'
        $hex.SetFocus()
        $hex.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue('#184A8D')
        Send-RhwpKeys $app @(0x0D)
        $null=Wait-RhwpState $app 'caret returned to document' { Test-RhwpFocus $app 'DirectEditorInput' }
        Send-RhwpDigits $app '7'
        $null=Wait-RhwpState $app 'typed after setting its color' {param($x) @(Read-RhwpParagraphs $x) -ccontains ($sample+'7')}
        Save-And-Read '7' '#184A8D'
        Send-RhwpKeys $app @(0x23)
        Send-RhwpKeys $app @(0x10,0x25)
        $w=Wait-Control 'DocumentCanvas'
        $fresh=Find-RhwpClass (Control $w 'DocumentCanvas') 'DocumentParagraph' | Where-Object {
            $_.Current.Name -ceq ($sample+'7') } | Select-Object -First 1
        $r=$fresh.Current.BoundingRectangle
        [RhwpAcceptanceInput]::RightClick([int]($r.Left+1),[int]($r.Top+$r.Height/2),$app.Id)
        $w=Wait-Control 'ContextCopy'
        if ((Control $w 'ContextCopy').Current.IsEnabled) { throw 'Right-clicking outside the selected digit did not move the caret.' }
        $report.outsideRightClickCollapsed=$true
        Send-RhwpKeys $app @(0x1b)
        $null=Wait-RhwpState $app 'outside context menu closed' {param($x) !(Control $x 'ContextCopy')}
        Send-RhwpKeys $app @(0x23)
        # The new paragraph contains no glyph. Its transparent input host is anchored to the real caret.
        Send-RhwpKeys $app @(0x0D)
        $w=Wait-RhwpState $app 'new blank paragraph' { param($x) $x.Current.Name.Contains('*') -and (Test-RhwpFocus $app 'DirectEditorInput') }
        $blank=(Find-RhwpId $w 'DirectEditorInput').Current.BoundingRectangle
        if ($blank.IsEmpty -or !(Test-SystemCursor @{x=[int]($blank.Left+3);y=[int]($blank.Top+$blank.Height/2)} 32513 $report 'blankLineCursor')) {
            throw 'The blank editable line did not show the system I-beam.'
        }
        Send-RhwpKeys $app @(0x11,0x5a)
        $null=Wait-RhwpState $app 'blank paragraph undone' {param($x) @(Read-RhwpParagraphs $x) -ccontains ($sample+'7')}

        $report.caret=(Read-Runs)
        if ($SmokePath) {
            . (Join-Path $PSScriptRoot 'ImageTileSeams.ps1')
            . (Join-Path $PSScriptRoot 'ChromeMotionProbe.ps1')
            $errors=@()
            $report.formattingToolbar=[ordered]@{}
            $report.stage='formatting button pointer states'
            try {
                $w=Wait-Control 'DocumentCanvas'
                $line=Find-RhwpClass (Control $w 'DocumentCanvas') 'DocumentParagraph' | Where-Object {
                    $_.Current.Name -ceq ($sample+'7') } | Select-Object -First 1
                Click $line
                $null=Wait-RhwpState $app 'keyboard input for the italic selection' {Test-RhwpFocus $app 'DirectEditorInput'}
                Send-RhwpKeys $app @(0x23)
                Send-RhwpKeys $app @(0x10,0x25)
                Set-Clipboard -Value ('rhwp-italic-'+[guid]::NewGuid().ToString('N'))
                Send-RhwpKeys $app @(0x11,0x43)
                $before=[ordered]@{}
                $report.formattingToolbar.before=$before
                $null=Wait-RhwpState $app 'selected final digit reached the clipboard' {
                    $before.copied=Read-ClipboardText
                    return $before.copied -ceq '7'
                } 15
                $before.reopenedRuns=@(Read-Runs)
                $originalItalicCharacters=@(Get-CharacterFormatting $before.reopenedRuns)
                if (($originalItalicCharacters.text -join '') -cne ($sample+'7') -or
                    $originalItalicCharacters[-1].italic -isnot [bool] -or $originalItalicCharacters[-1].italic) {
                    throw 'The saved fixture did not end in the expected non-italic digit.'
                }
                $verifyEdit={param([bool]$enabled) Confirm-SavedItalic $enabled $originalItalicCharacters $report.formattingToolbar}
                Test-RhwpFormattingButtonPaint $app ([IO.Path]::ChangeExtension($Evidence,$null)) $report.formattingToolbar $verifyEdit
            } catch {
                $report.formattingToolbar.error=$_.Exception.Message
                $errors+="Formatting toolbar: $($_.Exception.Message)"
            }
            $report.stage='picture tiles and editor chrome motion'
            try { $report.imageTileSeams=Test-ImageTileSeams $app $exe $SmokePath $Evidence }
            catch { $errors+="Picture and chrome: $($_.Exception.Message)" }
            if ($errors.Count) { throw ($errors -join [Environment]::NewLine) }
        }
    }
    if ($Scenario -in @('All','Toolbar')) {
        $report.stage='fold command, keyboard and persistence'
        $w=Wait-Control 'ToggleEditorToolbar'
        Invoke-Control $w 'ToggleEditorToolbar'
        $w=Wait-RhwpState $app 'both toolbar rows folded' {param($x) !(Control $x 'DocumentCommands') -and !(Control $x 'FormattingToolbar') -and (Control $x 'FileMenu')}
        Send-RhwpKeys $app @(0x11,0x70)
        $w=Wait-Control 'DocumentCommands'
        $w=Wait-Control 'ViewMenu'
        Click (Control $w 'ViewMenu')
        $w=Wait-Control 'CustomizeQuickActions'
        $item=Control $w 'CustomizeQuickActions'
        $report.viewMenuWidthRatio=$item.Current.BoundingRectangle.Width/(Control $w 'ViewMenu').Current.BoundingRectangle.Height
        if ($report.viewMenuWidthRatio -gt 10) { throw 'View menu is wider than ten menu-header heights.' }
        Invoke-Control $w 'CustomizeQuickActions'
        $null=Wait-RhwpState $app 'native customization owned by editor' {
            $h=[RhwpAcceptanceInput]::GetForegroundWindow()
            if ([RhwpAcceptanceInput]::IsForegroundProcess($app.Id)) {
                $window=[System.Windows.Automation.AutomationElement]::FromHandle($h)
                Control $window 'PinSaveButton'
            }
        } 15
        $dialog=[System.Windows.Automation.AutomationElement]::FromHandle([RhwpAcceptanceInput]::GetForegroundWindow())
        $pin=Control $dialog 'PinSaveButton'
        $pin.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Toggle()
        $null=Wait-RhwpState $app 'quick actions saved without confirmation' {
            $data=[IO.File]::ReadAllText($settings) | ConvertFrom-Json
            $null -ne $data.QuickActions -and $data.QuickActions -notcontains 'SaveButton'
        } 12
        Invoke-Control $dialog 'PropertyClose'
        $null=Wait-RhwpState $app 'unpin reflected on toolbar' {param($x) !(Control $x 'SaveDocument')}
        $report.quickActions=([IO.File]::ReadAllText($settings) | ConvertFrom-Json).QuickActions

    }
    if ($Scenario -in @('All','Settings')) {
        $report.stage='live application settings'
        Set-RhwpForeground $app
        Select-Menu 'FileMenu' 'EditorSettings'
        $null=Wait-RhwpState $app 'owned settings window' {
            if ([RhwpAcceptanceInput]::IsForegroundProcess($app.Id)) {
                $root=[System.Windows.Automation.AutomationElement]::FromHandle([RhwpAcceptanceInput]::GetForegroundWindow())
                Control $root 'OpenDocumentsInTabs'
            }
        } 15
        $dialog=[System.Windows.Automation.AutomationElement]::FromHandle([RhwpAcceptanceInput]::GetForegroundWindow())
        if (Control $dialog 'PropertyApply') {throw 'Settings still require confirmation.'}
        (Control $dialog 'OpenDocumentsInTabs').GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Toggle()
        $null=Wait-RhwpState $app 'preference persisted before closing settings' {
            $data=[IO.File]::ReadAllText($settings)|ConvertFrom-Json
            $false -eq $data.OpenDocumentsInTabs -and (Control $dialog 'PropertyClose')
        } 12
        $report.settingsImmediate=$true
        Select-SettingsPage $dialog 'SettingsShortcutsTab' '단축키' 'ShortcutSearch'
        (Control $dialog 'ShortcutSearch').GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue('문서 닫기')
        $null=Wait-RhwpState $app 'editable close-document shortcut' { Control $dialog 'ShortcutBinding_file.close' }
        $binding=Control $dialog 'ShortcutBinding_file.close'
        if ($binding.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.Value -cne 'Ctrl+W') {
            throw 'Close document did not expose its default keyboard binding.'
        }
        $binding.SetFocus()
        $binding.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue('Ctrl+Alt+W')
        Send-RhwpKeys $app @(0x0D)
        $null=Wait-RhwpState $app 'close shortcut persisted' {
            $data=[IO.File]::ReadAllText($settings)|ConvertFrom-Json
            $data.ShortcutOverrides.'file.close' -ceq 'Ctrl+Alt+W'
        }
        Invoke-Control $dialog 'ShortcutReset_file.close'
        $null=Wait-RhwpState $app 'default close shortcut restored' {
            $data=[IO.File]::ReadAllText($settings)|ConvertFrom-Json
            !$data.ShortcutOverrides.'file.close'
        }
        $report.shortcutDefault='Ctrl+W'
        $report.shortcutRebindAndReset=$true
        Select-SettingsPage $dialog 'SettingsUpdatesTab' '업데이트' 'CheckForUpdates'
        if (!(Control $dialog 'CheckForUpdates').Current.IsEnabled -or
            (Control $dialog 'DownloadUpdate').Current.IsEnabled -or (Control $dialog 'RestartForUpdate').Current.IsEnabled) {
            throw 'The standalone EXE should check releases and reserve installation for a signed MSIX.'
        }
        $report.portableUpdateControls=$true
        Invoke-Control $dialog 'PropertyClose'
    }
    if ($Scenario -in @('All','Panels')) {
        $report.stage='panel width'
        Set-RhwpForeground $app
        Select-Menu 'LocalAgentMenu' 'OpenLocalAgentChat'
        $w=Wait-Control 'SidePanelResize'
        $grip=Control $w 'SidePanelResize'
        $before=(Control $w 'LocalAgentChat').Current.BoundingRectangle.Width
        $grip.SetFocus()
        Send-RhwpKeys $app @(0x25)
        $w=Wait-RhwpState $app 'chat grew on left-arrow resize' {param($x) (Control $x 'LocalAgentChat').Current.BoundingRectangle.Width -gt ($before+5)}
        $after=(Control $w 'LocalAgentChat').Current.BoundingRectangle.Width
        Invoke-Control $w 'CloseLocalAgentChat'
        Select-Menu 'LocalAgentMenu' 'OpenLocalAgentChat'
        $w=Wait-Control 'LocalAgentChat'
        if ([Math]::Abs((Control $w 'LocalAgentChat').Current.BoundingRectangle.Width-$after) -gt 2) { throw 'Panel width was lost on reopen.' }
        $report.panelWidths=@($before,$after)
    }
    $report.status='passed'
}
catch {
    $report.error=$_.Exception.ToString()
    if ($Scenario -in @('All','Color') -and [IO.File]::Exists($temp)) {
        try { $report.savedRuns=@(Read-Runs) } catch { $report.savedReadError=$_.Exception.Message }
    }
    throw
}
finally {
    try { if ($app) { $report.closed=Stop-RhwpProbe $app } }
    finally {
        if ($previous) { [IO.File]::WriteAllBytes($settings,[byte[]]$previous) } else { [IO.File]::Delete($settings) }
        Remove-Item -LiteralPath $temp -ErrorAction SilentlyContinue
        Write-RhwpEvidence $Evidence $report
    }
}
