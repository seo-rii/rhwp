[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $AppPath,
    [Parameter(Mandatory)][string] $Fixture,
    [Parameter(Mandatory)][string] $Evidence,
    [switch] $VerifyProperties,
    [switch] $VerifyDrag,
    [string] $CellFixture,
    [string] $CellText = '1'
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'NativeGuiProbe.Helpers.ps1')
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
Add-Type -Path (Join-Path $PSScriptRoot 'RhwpShellFileDrop.cs') `
    -ReferencedAssemblies @('System.dll', 'System.Windows.Forms.dll', 'System.Drawing.dll')
. (Join-Path $PSScriptRoot 'RhwpExplorerDrop.Helpers.ps1')
Add-Type -ReferencedAssemblies @('System.dll', 'System.Windows.Forms.dll', 'System.Drawing.dll') -TypeDefinition @'
using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

public static class RhwpPictureDropProof
{
    [DllImport("user32.dll")] public static extern IntPtr GetWindow(IntPtr window, uint command);
    [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);

    public static Rectangle? FindSolidColor(int x, int y, int width, int height, Color target)
    {
        IntPtr prior = SetThreadDpiAwarenessContext(new IntPtr(-4));
        try
        {
            Rectangle bounds = Rectangle.Intersect(new Rectangle(x, y, width, height), SystemInformation.VirtualScreen);
            if (bounds.Width < 16 || bounds.Height < 16) return null;
            using (var screen = new Bitmap(bounds.Width, bounds.Height))
            {
                using (var graphics = Graphics.FromImage(screen))
                    graphics.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size);
                int count = 0, left = bounds.Width, top = bounds.Height, right = -1, bottom = -1;
                for (int row = 0; row < bounds.Height; row += 3)
                for (int column = 0; column < bounds.Width; column += 3)
                {
                    if (!Near(screen.GetPixel(column, row), target)) continue;
                    count++;
                    left = Math.Min(left, column);
                    top = Math.Min(top, row);
                    right = Math.Max(right, column);
                    bottom = Math.Max(bottom, row);
                }
                if (count < 28 || right - left < 12 || bottom - top < 9) return null;
                var center = new Point((left + right) / 2, (top + bottom) / 2);
                return Near(screen.GetPixel(center.X, center.Y), target)
                    ? (Rectangle?)Rectangle.FromLTRB(bounds.Left + left, bounds.Top + top,
                        bounds.Left + right + 1, bounds.Top + bottom + 1) : null;
            }
        }
        finally { if (prior != IntPtr.Zero) SetThreadDpiAwarenessContext(prior); }
    }

    private static bool Near(Color sample, Color target)
    {
        return Math.Abs(sample.R - target.R) <= 12 && Math.Abs(sample.G - target.G) <= 12 &&
            Math.Abs(sample.B - target.B) <= 12;
    }
}
'@

function Wait-PictureValue($process, [string] $description, [scriptblock] $probe, [int] $seconds = 15) {
    $deadline = [DateTime]::UtcNow.AddSeconds($seconds)
    while ([DateTime]::UtcNow -lt $deadline) {
        if ($process.HasExited) { throw "RHWP exited while checking $description." }
        try {
            $value = & $probe
            if ($value) { return $value }
        }
        catch [System.Windows.Automation.ElementNotAvailableException] {}
        Start-Sleep -Milliseconds 125
    }
    throw "Timed out checking $description."
}

function Write-PictureFixture([string] $path, $encoding, [System.Drawing.Color] $color) {
    $image = [System.Drawing.Bitmap]::new(96, 48, [System.Drawing.Imaging.PixelFormat]::Format24bppRgb)
    try {
        $graphics = [System.Drawing.Graphics]::FromImage($image)
        try { $graphics.Clear($color) }
        finally { $graphics.Dispose() }
        $image.Save($path, $encoding)
    }
    finally { $image.Dispose() }
}

function Read-ZipXml($zip, [string] $name) {
    $entry = $zip.GetEntry($name)
    if (-not $entry) { throw "Saved HWPX is missing $name." }
    $stream = $entry.Open()
    try {
        $xml = [System.Xml.XmlDocument]::new()
        $xml.PreserveWhitespace = $true
        $xml.XmlResolver = $null
        $xml.Load($stream)
        return ,$xml
    }
    finally { $stream.Dispose() }
}

function Read-SavedPicture([string] $path, [string] $expectedText, [string] $expectedSha, [string] $expectedType, [switch] $InCell) {
    $zip = [System.IO.Compression.ZipFile]::OpenRead($path)
    try {
        $section = Read-ZipXml $zip 'Contents/section0.xml'
        $text = ($section.SelectNodes("//*[local-name()='t']") | ForEach-Object { $_.InnerText }) -join ''
        if ($text -cne $expectedText) { throw 'The source paragraph text changed after the picture insertion.' }
        $location = if ($InCell) { "//*[local-name()='tc']/*[local-name()='subList']" }
            else { "/*[local-name()='sec']" }
        $pictures = $section.SelectNodes("$location/*[local-name()='p']/*[local-name()='run']/*[local-name()='pic']")
        $allPictures = $section.SelectNodes("//*[local-name()='pic']")
        if ($pictures.Count -ne 1 -or $allPictures.Count -ne 1) {
            throw "Expected one picture at the requested location in saved section0.xml. Found $($pictures.Count)."
        }
        $picture = $pictures.Item(0)
        $image = $picture.SelectSingleNode("./*[local-name()='img' and @binaryItemIDRef]")
        $size = $picture.SelectSingleNode("./*[local-name()='sz']")
        $position = $picture.SelectSingleNode("./*[local-name()='pos']")
        if (-not $image -or -not $size -or -not $position -or $position.GetAttribute('treatAsChar') -ne '1') {
            throw 'The saved picture is missing the expected inline placement, size, or embedded reference.'
        }
        $reference = $image.GetAttribute('binaryItemIDRef')
        $manifest = Read-ZipXml $zip 'Contents/content.hpf'
        $items = @($manifest.SelectNodes("//*[local-name()='manifest']/*[local-name()='item']") | Where-Object {
            $_.GetAttribute('id') -ceq $reference
        })
        if (-not $reference -or $items.Count -ne 1 -or $items[0].GetAttribute('media-type') -cne $expectedType) {
            throw 'The saved picture reference did not resolve to exactly one manifest entry of the expected type.'
        }
        $assetPath = $items[0].GetAttribute('href').Replace('\', '/').TrimStart('/')
        $asset = $zip.GetEntry($assetPath)
        if (-not $asset -or $assetPath -notlike 'BinData/*') { throw 'The referenced picture bytes are missing from BinData.' }
        $stream = $asset.Open()
        $sha = [System.Security.Cryptography.SHA256]::Create()
        try { $actualSha = [BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-', '').ToLowerInvariant() }
        finally { $sha.Dispose(); $stream.Dispose() }
        if ($actualSha -cne $expectedSha) { throw 'The referenced BinData payload differs from the file dropped by OLE.' }
        [PSCustomObject]@{
            asset = $assetPath
            bytes = $asset.Length
            sha256 = $actualSha
            widthHwpUnits = [int]$size.GetAttribute('width')
            heightHwpUnits = [int]$size.GetAttribute('height')
        }
    }
    finally { $zip.Dispose() }
}

function Wait-Document($process, [string] $copy, [string] $originalText) {
    return Wait-RhwpState $process 'the clean fixture paints its body paragraph' {
        param($w)
        $status = Find-RhwpId $w 'DocumentStatus'
        $save = Find-RhwpId $w 'SaveDocument'
        $process.MainWindowTitle.Contains([IO.Path]::GetFileName($copy)) -and $status -and
            [string]::IsNullOrEmpty($status.Current.Name) -and $save -and $save.Current.IsEnabled -and
            (@(Read-RhwpParagraphs $w) -join '') -ceq $originalText
    } 35
}

function Save-DocumentCopy($process, $editor, [string] $copy) {
    $before = (Get-FileHash -LiteralPath $copy -Algorithm SHA256).Hash
    $save = Find-RhwpId $editor 'SaveDocument'
    if (-not $save -or -not $save.Current.IsEnabled) { throw 'The native Save button is unavailable.' }
    $save.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    $null = Wait-RhwpState $process 'the picture edit is saved to the disposable HWPX copy' {
        -not $process.MainWindowTitle.Contains(' * ') -and
            (Get-FileHash -LiteralPath $copy -Algorithm SHA256).Hash -cne $before
    } 20
}

function Find-RenderedPictureBounds($editor, [System.Drawing.Color] $color) {
    $viewport = Find-RhwpId $editor 'DocumentViewport'
    $rectangle = $viewport.Current.BoundingRectangle
    if (-not $rectangle.IsEmpty) {
        return [RhwpPictureDropProof]::FindSolidColor([int]$rectangle.Left, [int]$rectangle.Top,
            [int]$rectangle.Width, [int]$rectangle.Height, $color)
    }
}

function Find-RenderedPicture($editor, [System.Drawing.Color] $color) {
    $bounds = Find-RenderedPictureBounds $editor $color
    if ($bounds) {
        return [System.Drawing.Point]::new([int]($bounds.Left + $bounds.Width / 2),
            [int]($bounds.Top + $bounds.Height / 2))
    }
}

function Resize-PictureFromGrip($process, $editor, [System.Drawing.Color] $color) {
    Set-RhwpForeground $process
    $bounds = Wait-PictureValue $process 'the picture pixels before dragging' { Find-RenderedPictureBounds $editor $color }
    [RhwpAcceptanceInput]::Click([int]($bounds.Left + $bounds.Width / 2),
        [int]($bounds.Top + $bounds.Height / 2), $process.Id)
    $null = Wait-RhwpState $process 'the picture is selected before dragging' {
        param($w)
        (Find-RhwpId $w 'DocumentStatus').Current.Name -ceq '그림 선택됨'
    } 15

    # Prefer the accessible handle when the local XAML tree exposes shape peers.
    # The fallback uses the same physical bottom-right corner, measured from the
    # fixture ink before its selection outline was drawn (3-pixel sampling).
    $grip = Find-RhwpId $editor 'PictureResizeGrip'
    $gripBounds = if ($grip) { $grip.Current.BoundingRectangle }
    if ($gripBounds -and -not $gripBounds.IsEmpty) {
        $x = [int]($gripBounds.Left + $gripBounds.Width / 2)
        $y = [int]($gripBounds.Top + $gripBounds.Height / 2)
    } else {
        $x = [int]($bounds.Right + 1)
        $y = [int]($bounds.Bottom + 1)
    }
    Assert-RhwpForeground $process
    [RhwpAcceptanceInput]::Drag($x, $y, $process.Id, 48, 24)
    $null = Wait-RhwpState $process 'one physical handle drag commits a picture resize' {
        param($w)
        $process.MainWindowTitle.Contains(' * ') -and
            (Find-RhwpId $w 'DocumentStatus').Current.Name -ceq '그림 크기를 변경했습니다.'
    } 20
    return [PSCustomObject]@{ x = $x; y = $y; dx = 48; dy = 24 }
}

function Assert-SavedGripResize($before, $after) {
    if ($after.widthHwpUnits -le $before.widthHwpUnits -or $after.heightHwpUnits -le $before.heightHwpUnits) {
        throw 'Dragging the handle did not increase both dimensions in the saved HWPX.'
    }
    if ([Math]::Abs($after.widthHwpUnits / $after.heightHwpUnits - $before.widthHwpUnits / $before.heightHwpUnits) -gt 0.002) {
        throw 'Dragging the handle changed the saved aspect ratio.'
    }
}

function Read-FixtureText([string] $path) {
    $zip = [System.IO.Compression.ZipFile]::OpenRead($path)
    try {
        $section = Read-ZipXml $zip 'Contents/section0.xml'
        return ($section.SelectNodes("//*[local-name()='t']") | ForEach-Object { $_.InnerText }) -join ''
    }
    finally { $zip.Dispose() }
}

function Get-PictureNumberBoxEdit($dialog, [string] $id) {
    $box = Find-RhwpId $dialog $id
    $condition = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Edit)
    return $box.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
}

function Resize-PictureFromContext($process, $editor, [IntPtr] $editorHandle, [System.Drawing.Color] $color) {
    Set-RhwpForeground $process
    $hit = Wait-PictureValue $process 'the distinctive saved PNG fills a visible rectangle' { Find-RenderedPicture $editor $color }
    Assert-RhwpForeground $process
    [RhwpAcceptanceInput]::RightClick($hit.X, $hit.Y, $process.Id)
    $command = Wait-PictureValue $process 'the picture hit opens enabled ContextPictureProperties' {
        $item = Find-RhwpId $editor 'ContextPictureProperties'
        if ($item -and $item.Current.ProcessId -eq $process.Id -and $item.Current.IsEnabled -and -not $item.Current.IsOffscreen) { $item }
    }
    $command.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    $dialog = Wait-PictureValue $process 'the distinct owned picture properties window and its fields' {
        $hwnd = [RhwpAcceptanceInput]::GetForegroundWindow()
        if ($hwnd -eq [IntPtr]::Zero -or $hwnd -eq $editorHandle -or
            [RhwpPictureDropProof]::GetWindow($hwnd, 4) -ne $editorHandle) { return }
        $element = [System.Windows.Automation.AutomationElement]::FromHandle($hwnd)
        if ($element.Current.ProcessId -eq $process.Id -and $element.Current.Name -ceq '그림 속성' -and
            (Find-RhwpId $element 'PictureWidth') -and (Find-RhwpId $element 'PictureHeight') -and
            (Find-RhwpId $element 'PictureKeepAspect') -and (Find-RhwpId $element 'PropertyApply')) {
            [PSCustomObject]@{ handle = $hwnd; element = $element }
        }
    }
    $width = Get-PictureNumberBoxEdit $dialog.element 'PictureWidth'
    $height = Get-PictureNumberBoxEdit $dialog.element 'PictureHeight'
    if (-not $width -or -not $height -or -not $width.Current.IsEnabled -or -not $height.Current.IsEnabled) {
        throw 'The picture dimensions are unavailable for the resize test.'
    }
    if ([RhwpAcceptanceInput]::GetForegroundWindow() -ne $dialog.handle) {
        throw 'The expected properties window lost the foreground.'
    }
    $width.SetFocus()
    $focused = [System.Windows.Automation.AutomationElement]::FocusedElement
    if (-not $focused -or $focused.Current.ProcessId -ne $process.Id -or
        -not [System.Windows.Automation.Automation]::Compare($focused, $width) -or
        [RhwpAcceptanceInput]::GetForegroundWindow() -ne $dialog.handle) {
        throw 'The width edit did not receive native keyboard focus.'
    }
    [RhwpAcceptanceInput]::Press([UInt16[]]@(0x11, 0x41))
    [RhwpAcceptanceInput]::Press([UInt16[]]@(0x33))
    [RhwpAcceptanceInput]::Press([UInt16[]]@(0x32))
    [RhwpAcceptanceInput]::Press([UInt16[]]@(0x09))
    $null = Wait-PictureValue $process 'the width and aspect-locked height are 32 and 16 mm' {
        $widthValue = $width.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.Value
        $heightValue = $height.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.Value
        $widthValue -match '^32(?:[.,]0+)?$' -and $heightValue -match '^16(?:[.,]0+)?$'
    }
    $apply = Find-RhwpId $dialog.element 'PropertyApply'
    $apply.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    $null = Wait-RhwpState $process 'the native picture resize committed and closed its owned window' {
        param($w)
        -not [RhwpPictureDropProof]::IsWindow($dialog.handle) -and $process.MainWindowTitle.Contains(' * ') -and
            (Find-RhwpId $w 'DocumentStatus').Current.Name -ceq '그림 크기를 변경했습니다.'
    } 15
    return [PSCustomObject]@{ handle = $dialog.handle.ToInt64(); ownerHandle = $editorHandle.ToInt64(); x = $hit.X; y = $hit.Y }
}

$exe = (Resolve-Path -LiteralPath $AppPath).Path
$original = (Resolve-Path -LiteralPath $Fixture).Path
$originalHash = (Get-FileHash -LiteralPath $original -Algorithm SHA256).Hash.ToLowerInvariant()
$exampleText = '안녕 Hello 123'
$pngColor = [System.Drawing.Color]::FromArgb(243, 19, 137)
$jpegColor = [System.Drawing.Color]::FromArgb(24, 224, 53)
$formats = @(
    @{ extension = 'png'; media = 'image/png'; encoding = [System.Drawing.Imaging.ImageFormat]::Png; color = $pngColor },
    @{ extension = 'jpg'; media = 'image/jpeg'; encoding = [System.Drawing.Imaging.ImageFormat]::Jpeg; color = $jpegColor }
)
$result = [ordered]@{
    status = 'failed'
    sourceRevision = $env:RHWP_APP_SOURCE
    appSha256 = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash.ToLowerInvariant()
    fixtureSha256 = $originalHash
    transfer = 'Physical file drag from Windows Explorer'
    pictures = @()
}
$app = $null
$temp = $null
try {
    $temp = Join-Path ([IO.Path]::GetTempPath()) ('rhwp-picture-drop-' + [Guid]::NewGuid().ToString('N'))
    $null = [IO.Directory]::CreateDirectory($temp)
    foreach ($format in $formats) {
        $image = Join-Path $temp ('picture.' + $format.extension)
        $copy = Join-Path $temp ('picture-' + $format.extension + '.hwpx')
        Write-PictureFixture $image $format.encoding $format.color
        $imageHash = (Get-FileHash -LiteralPath $image -Algorithm SHA256).Hash.ToLowerInvariant()
        Copy-Item -LiteralPath $original -Destination $copy
        $app = Start-RhwpProbe $exe $copy
        $editor = Wait-Document $app $copy $exampleText
        $editorHandle = $app.MainWindowHandle
        $bounds = Wait-PictureValue $app 'a visible current paragraph peer' {
            $current = [System.Windows.Automation.AutomationElement]::FromHandle($editorHandle)
            $canvas = Find-RhwpId $current 'DocumentCanvas'
            if ($canvas) {
                $paragraph = Find-RhwpClass $canvas 'DocumentParagraph' | Where-Object {
                    $_.Current.Name -ceq $exampleText -and -not $_.Current.IsOffscreen -and
                        -not $_.Current.BoundingRectangle.IsEmpty
                } | Select-Object -First 1
                if ($paragraph) { $paragraph.Current.BoundingRectangle }
            }
        }
        Set-RhwpForeground $app
        $dropX = [int]($bounds.Left + $bounds.Width * 0.5)
        $dropY = [int]($bounds.Top + $bounds.Height * 0.5)
        $effect = Invoke-ExplorerFileDrop $image $editorHandle $app.Id $dropX $dropY
        $editor = Wait-RhwpState $app "the dropped $($format.extension) marks this fixture dirty and returns the native editor" {
            param($w)
            $app.MainWindowHandle -eq $editorHandle -and $app.MainWindowTitle.Contains(' * ') -and
                (Find-RhwpId $w 'SaveDocument').Current.IsEnabled
        } 20
        Save-DocumentCopy $app $editor $copy
        $persisted = Read-SavedPicture $copy $exampleText $imageHash $format.media
        if ($persisted.widthHwpUnits -ne 7200 -or $persisted.heightHwpUnits -ne 3600) {
            throw 'The initial saved picture dimensions do not match a 96 x 48 pixel input.'
        }
        $result.pictures += [PSCustomObject]@{ extension = $format.extension; effect = $effect; saved = $persisted }
        if (-not (Stop-RhwpProbe $app)) { throw 'The edited fixture process did not close cleanly.' }
        $app = $null
    }

    if ($VerifyProperties) {
        $copy = Join-Path $temp 'picture-png.hwpx'
        $app = Start-RhwpProbe $exe $copy
        $editor = Wait-Document $app $copy $exampleText
        $result.properties = Resize-PictureFromContext $app $editor $app.MainWindowHandle $pngColor
        Save-DocumentCopy $app $editor $copy
        $result.resizedPicture = Read-SavedPicture $copy $exampleText $result.pictures[0].saved.sha256 'image/png'
        if ($result.resizedPicture.widthHwpUnits -ne 9071 -or $result.resizedPicture.heightHwpUnits -ne 4535) {
            throw 'The resized picture dimensions were not persisted as 32 x 16 mm.'
        }
        if (-not (Stop-RhwpProbe $app)) { throw 'The resized fixture process did not close cleanly.' }
        $app = $null
    }
    if ($VerifyDrag) {
        $copy = Join-Path $temp 'picture-png.hwpx'
        $baseline = Read-SavedPicture $copy $exampleText $result.pictures[0].saved.sha256 'image/png'
        $app = Start-RhwpProbe $exe $copy
        $editor = Wait-Document $app $copy $exampleText
        $drag = Resize-PictureFromGrip $app $editor $pngColor
        Save-DocumentCopy $app $editor $copy
        $resized = Read-SavedPicture $copy $exampleText $result.pictures[0].saved.sha256 'image/png'
        Assert-SavedGripResize $baseline $resized
        if (-not (Stop-RhwpProbe $app)) { throw 'The body grip-resize process did not close cleanly.' }
        $app = Start-RhwpProbe $exe $copy
        $editor = Wait-Document $app $copy $exampleText
        $null = Wait-PictureValue $app 'the drag-resized body picture paints after reopening' { Find-RenderedPicture $editor $pngColor }
        $result.dragResize = [ordered]@{ gesture = $drag; before = $baseline; saved = $resized; reopened = $true }
        if (-not (Stop-RhwpProbe $app)) { throw 'The reopened body grip-resize process did not close cleanly.' }
        $app = $null
    }
    if ($CellFixture) {
        $table = (Resolve-Path -LiteralPath $CellFixture).Path
        $tableHash = (Get-FileHash $table -Algorithm SHA256).Hash
        $copy = Join-Path $temp 'picture-cell.hwpx'
        $image = Join-Path $temp 'picture.png'
        $cellTextBefore = Read-FixtureText $table
        Copy-Item -LiteralPath $table -Destination $copy
        $app = Start-RhwpProbe $exe $copy
        $editor = Wait-RhwpState $app 'the target table cell has a visible text paragraph' {
            param($w)
            $canvas = Find-RhwpId $w 'DocumentCanvas'
            $visible = Find-RhwpClass $canvas 'DocumentParagraph' | Where-Object {
                $_.Current.Name -ceq $CellText -and -not $_.Current.IsOffscreen -and
                    -not $_.Current.BoundingRectangle.IsEmpty
            } | Select-Object -First 1
            $app.MainWindowTitle.Contains([IO.Path]::GetFileName($copy)) -and $visible
        } 45
        Set-RhwpForeground $app
        $targetBounds = Wait-PictureValue $app 'a current addressable cell paragraph' {
            $window = [System.Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
            $target = Find-RhwpClass (Find-RhwpId $window 'DocumentCanvas') 'DocumentParagraph' | Where-Object {
                $_.Current.Name -ceq $CellText -and -not $_.Current.IsOffscreen -and
                    -not $_.Current.BoundingRectangle.IsEmpty
            } | Select-Object -First 1
            if ($target) { $target.Current.BoundingRectangle }
        }
        $cellX = [int]($targetBounds.Left + $targetBounds.Width / 2)
        $cellY = [int]($targetBounds.Top + $targetBounds.Height / 2)
        [RhwpAcceptanceInput]::Click($cellX, $cellY, $app.Id)
        $null = Wait-RhwpState $app 'native text focus at the table-cell drop point' { Test-RhwpFocus $app 'DirectEditorInput' }
        $effect = Invoke-ExplorerFileDrop $image $app.MainWindowHandle $app.Id $cellX $cellY
        $result.cellDropAttempt = [ordered]@{ effect = $effect; x = $cellX; y = $cellY }
        $waitForDrop = { param($w) $app.MainWindowTitle.Contains(' * ') -and (Find-RhwpId $w 'SaveDocument').Current.IsEnabled }
        try { $editor = Wait-RhwpState $app 'the PNG dragged onto a cell dirties the document' $waitForDrop 10 }
        catch {
            $app.Refresh()
            if ($app.HasExited -or $app.MainWindowTitle.Contains(' * ')) { throw }
            $result.cellDropAttempt.explorerResult = $_.Exception.Message
            Set-RhwpForeground $app
            $effect = [RhwpShellFileDrop]::Drop($app.MainWindowHandle, $app.Id, $cellX, $cellY, [string[]]@($image))
            $editor = Wait-RhwpState $app 'a Windows OLE file drop inserts the PNG into the cell' $waitForDrop 16
        }
        Save-DocumentCopy $app $editor $copy
        $baseline = Read-SavedPicture $copy $cellTextBefore $result.pictures[0].saved.sha256 'image/png' -InCell
        $drag = Resize-PictureFromGrip $app $editor $pngColor
        Save-DocumentCopy $app $editor $copy
        $resized = Read-SavedPicture $copy $cellTextBefore $result.pictures[0].saved.sha256 'image/png' -InCell
        Assert-SavedGripResize $baseline $resized
        if (-not (Stop-RhwpProbe $app)) { throw 'The cell grip-resize process did not close cleanly.' }
        $app = Start-RhwpProbe $exe $copy
        $editor = Wait-RhwpState $app 'the cell-resized document reopens' {
            param($w)
            $app.MainWindowTitle.Contains([IO.Path]::GetFileName($copy)) -and (Find-RhwpId $w 'DocumentCanvas')
        } 30
        $null = Wait-PictureValue $app 'the resized cell picture paints after reopening' { Find-RenderedPicture $editor $pngColor }
        $result.cellDragResize = [ordered]@{ fixtureSha256 = $tableHash; effect = $effect; gesture = $drag;
            before = $baseline; saved = $resized; reopened = $true }
        if (-not (Stop-RhwpProbe $app)) { throw 'The reopened cell grip-resize process did not close cleanly.' }
        $app = $null
        if ((Get-FileHash $table -Algorithm SHA256).Hash -cne $tableHash) { throw 'The table fixture changed.' }
    }
    if ((Get-FileHash -LiteralPath $original -Algorithm SHA256).Hash.ToLowerInvariant() -cne $originalHash) {
        throw 'The original HWPX fixture changed.'
    }
    $result.status = 'passed'
}
catch {
    $result.error = $_.Exception.Message
    throw
}
finally {
    if ($app) { try { $null = Stop-RhwpProbe $app } catch {} }
    Write-RhwpEvidence $Evidence $result
    if ($temp -and [IO.Directory]::Exists($temp)) { [IO.Directory]::Delete($temp, $true) }
}
