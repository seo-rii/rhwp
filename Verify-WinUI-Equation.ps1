[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $AppPath,
    [Parameter(Mandatory)][string] $Fixture,
    [Parameter(Mandatory)][string] $Evidence
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'NativeGuiProbe.Helpers.ps1')
Add-Type -AssemblyName System.IO.Compression.FileSystem
$exe = (Resolve-Path -LiteralPath $AppPath).Path
$fixturePath = (Resolve-Path -LiteralPath $Fixture).Path
$fixtureHash = (Get-FileHash -LiteralPath $fixturePath -Algorithm SHA256).Hash
$copy = Join-Path ([IO.Path]::GetTempPath()) ('rhwp-equation-' + [Guid]::NewGuid().ToString('N') + '.hwpx')
$app = $null
$originalText = '안녕 Hello 123'
$expression = '{a+b} over {c}'
$result = [ordered]@{
    status = 'failed'
    executableSha256 = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash.ToLowerInvariant()
    fixtureSha256 = $fixtureHash.ToLowerInvariant()
}

function Is-Visible($control) {
    return $control -and -not $control.Current.IsOffscreen -and -not $control.Current.BoundingRectangle.IsEmpty
}

function Click-EquationControl($process, $control) {
    if (-not (Is-Visible $control) -or -not $control.Current.IsEnabled) { throw 'The selected Equation UI control is unavailable.' }
    $bounds = $control.Current.BoundingRectangle
    Assert-RhwpForeground $process
    [RhwpAcceptanceInput]::Click([int]($bounds.Left + $bounds.Width / 2), [int]($bounds.Top + $bounds.Height / 2), $process.Id)
}

function Find-EquationButton($window, [string] $name) {
    $condition = [System.Windows.Automation.AndCondition]::new(
        [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::NameProperty, $name),
        [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ControlTypeProperty,
            [System.Windows.Automation.ControlType]::Button))
    $window.FindAll([System.Windows.Automation.TreeScope]::Descendants, $condition) |
        Where-Object { Is-Visible $_ } | Select-Object -First 1
}

function Open-EquationDialog($process, $window) {
    Click-EquationControl $process (Find-RhwpId $window 'InsertMenu')
    $window = Wait-RhwpState $process 'the body-caret Equation command is enabled' {
        param($w)
        $item = Find-RhwpId $w 'InsertEquation'
        (Is-Visible $item) -and $item.Current.IsEnabled
    } 10
    (Find-RhwpId $window 'InsertEquation').GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    Wait-RhwpState $process 'the native equation editor is visible' {
        param($w)
        (Is-Visible (Find-RhwpId $w 'EquationScript')) -and (Find-EquationButton $w '삽입')
    } 10
}

function Read-PersistedEquation($path) {
    $zip = [IO.Compression.ZipFile]::OpenRead($path)
    try {
        $reader = [IO.StreamReader]::new($zip.GetEntry('Contents/section0.xml').Open())
        try { [xml]$section = $reader.ReadToEnd() }
        finally { $reader.Dispose() }
        $equations = @($section.SelectNodes("//*[local-name()='equation']"))
        if ($equations.Count -ne 1) { throw 'The saved HWPX did not contain exactly one equation object.' }
        $object = $equations[0]
        [PSCustomObject]@{
            script = $object.SelectSingleNode("./*[local-name()='script']").InnerText
            fontSizeHwpUnits = [int]$object.GetAttribute('baseUnit')
            bodyText = @($section.SelectNodes("/*/*[local-name()='p']/*[local-name()='run']/*[local-name()='t']") |
                ForEach-Object InnerText)
        }
    }
    finally { $zip.Dispose() }
}

try {
    Copy-Item -LiteralPath $fixturePath -Destination $copy
    $app = Start-RhwpProbe $exe $copy
    $window = Wait-RhwpState $app 'the editable HWPX paragraph and Insert menu' {
        param($w)
        (Is-Visible (Find-RhwpId $w 'InsertMenu')) -and @(Read-RhwpParagraphs $w) -ccontains $originalText
    } 30
    Set-RhwpForeground $app
    $canvas = Find-RhwpId $window 'DocumentCanvas'
    $paragraph = Find-RhwpClass $canvas 'DocumentParagraph' | Where-Object { $_.Current.Name -ceq $originalText } |
        Select-Object -First 1
    Click-EquationControl $app $paragraph
    $window = Wait-RhwpState $app 'the normal Native body caret' { Test-RhwpFocus $app 'DirectEditorInput' }
    Send-RhwpKeys $app @(0x23) # End selects an insertion point after the original paragraph text.
    $window = Open-EquationDialog $app $window
    Click-EquationControl $app (Find-EquationButton $window '취소')
    $window = Wait-RhwpState $app 'cancel leaves the editable file clean' {
        param($w)
        -not (Find-EquationButton $w '취소') -and -not $app.MainWindowTitle.Contains(' * ')
    } 10
    $result.cancelWasClean = $true

    $window = Open-EquationDialog $app $window
    $scriptControl = Find-RhwpId $window 'EquationScript'
    $scriptControl.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue($expression)
    Click-EquationControl $app (Find-EquationButton $window '삽입')
    $window = Wait-RhwpState $app 'inserting the native equation commits and restores editing focus' {
        $app.MainWindowTitle.Contains(' * ') -and (Test-RhwpFocus $app 'DirectEditorInput')
    } 12
    Send-RhwpKeys $app @(0x11, 0x5A) # Ctrl+Z reverts the single equation insertion.
    $window = Wait-RhwpState $app 'one Undo reaches the clean source document' {
        -not $app.MainWindowTitle.Contains(' * ')
    } 12
    Send-RhwpKeys $app @(0x11, 0x10, 0x5A)
    $window = Wait-RhwpState $app 'Redo restores the equation and the body caret' {
        $app.MainWindowTitle.Contains(' * ') -and (Test-RhwpFocus $app 'DirectEditorInput')
    } 12
    Send-RhwpDigits $app '9182'
    $window = Wait-RhwpState $app 'immediate typing after the inserted equation keeps the prior body text' {
        param($w)
        $text = @(Read-RhwpParagraphs $w)
        $text -ccontains $originalText -and $text -ccontains '9182'
    } 12
    $result.undoRedoAndTyping = $true
    Click-EquationControl $app (Find-RhwpId $window 'SaveDocument')
    $null = Wait-RhwpState $app 'the equation and trailing text were saved to the scratch HWPX' {
        -not $app.MainWindowTitle.Contains(' * ') -and (Get-FileHash -LiteralPath $copy -Algorithm SHA256).Hash -ne $fixtureHash
    } 15
    $result.persisted = Read-PersistedEquation $copy
    if ($result.persisted.script -cne $expression -or $result.persisted.fontSizeHwpUnits -ne 1000 -or
        $result.persisted.bodyText -cnotcontains $originalText -or $result.persisted.bodyText -cnotcontains '9182') {
        throw 'The saved equation script, size, and surrounding document content do not match the edited file.'
    }
    $result.status = 'passed'
}
catch {
    $result.error = $_.Exception.Message
    throw
}
finally {
    try { if ($app) { $result.closed = Stop-RhwpProbe $app } }
    finally {
        Remove-Item -LiteralPath $copy -ErrorAction SilentlyContinue
        Write-RhwpEvidence $Evidence $result
    }
}
