[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $Source,
    [Parameter(Mandatory)][string] $Output
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
Copy-Item -LiteralPath $Source -Destination $Output
$document = [IO.Compression.ZipFile]::Open((Resolve-Path -LiteralPath $Output).Path, [IO.Compression.ZipArchiveMode]::Update)
try {
    $entry = $document.GetEntry('Contents/section0.xml')
    $reader = [IO.StreamReader]::new($entry.Open())
    try { [xml]$section = $reader.ReadToEnd() }
    finally { $reader.Dispose() }

    $root = $section.DocumentElement
    $first = $root.FirstChild
    $paragraphNamespace = $first.NamespaceURI
    $namespaces = [Xml.XmlNamespaceManager]::new($section.NameTable)
    $namespaces.AddNamespace('hp', $paragraphNamespace)
    $definition = $first.SelectSingleNode('hp:run/hp:secPr/hp:pagePr', $namespaces)
    $definition.SetAttribute('width', '73499')
    $definition.SetAttribute('height', '53113')
    $first.SelectSingleNode('hp:run/hp:t', $namespaces).InnerText = 'FIRST PAGE PHYSICAL PIXEL PREVIEW'
    $staleLayout = $first.SelectSingleNode('hp:linesegarray', $namespaces)
    [void]$first.RemoveChild($staleLayout)

    function Add-PdfMarker([string] $label, [uint32] $id, [string] $pageBreak) {
        $paragraph = $first.CloneNode($false)
        $paragraph.SetAttribute('pageBreak', $pageBreak)
        $paragraph.SetAttribute('id', $id.ToString())
        $run = $section.CreateElement('hp', 'run', $paragraphNamespace)
        $run.SetAttribute('charPrIDRef', '0')
        $text = $section.CreateElement('hp', 't', $paragraphNamespace)
        $text.InnerText = $label
        [void]$run.AppendChild($text)
        [void]$paragraph.AppendChild($run)
        [void]$root.AppendChild($paragraph)
    }

    Add-PdfMarker 'PAGE ONE MARKER 315' 3121190098 '0'
    Add-PdfMarker 'FIRST PAGE DOCUMENT INK' 3121190099 '0'
    Add-PdfMarker 'SECOND PAGE DISTINCT CONTENT 731' 3121190100 '1'
    Add-PdfMarker 'PAGE TWO MARKER 502' 3121190101 '0'
    Add-PdfMarker 'SECOND PAGE DOCUMENT INK' 3121190102 '0'

    $entry.Delete()
    $replacement = $document.CreateEntry('Contents/section0.xml')
    $stream = $replacement.Open()
    try { $section.Save($stream) }
    finally { $stream.Dispose() }

    $entry = $document.GetEntry('Contents/header.xml')
    $reader = [IO.StreamReader]::new($entry.Open())
    try { [xml]$header = $reader.ReadToEnd() }
    finally { $reader.Dispose() }
    $style = $header.SelectSingleNode("//*[local-name()='charPr' and @id='0']")
    if (-not $style) { throw 'No base character style was available to enlarge the test marker.' }
    $style.SetAttribute('height', '2300')
    $entry.Delete()
    $replacement = $document.CreateEntry('Contents/header.xml')
    $stream = $replacement.Open()
    try { $header.Save($stream) }
    finally { $stream.Dispose() }
}
finally { $document.Dispose() }
