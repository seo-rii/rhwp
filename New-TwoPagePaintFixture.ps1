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
    $definition.SetAttribute('width', '39600')
    $definition.SetAttribute('height', '26000')
    $first.SelectSingleNode('hp:run/hp:t', $namespaces).InnerText = 'first page'
    $staleLayout = $first.SelectSingleNode('hp:linesegarray', $namespaces)
    [void]$first.RemoveChild($staleLayout)

    $second = $first.CloneNode($false)
    $second.SetAttribute('pageBreak', '1')
    $second.SetAttribute('id', '3121190099')
    $run = $section.CreateElement('hp', 'run', $paragraphNamespace)
    $run.SetAttribute('charPrIDRef', '0')
    $text = $section.CreateElement('hp', 't', $paragraphNamespace)
    $text.InnerText = '731'
    [void]$run.AppendChild($text)
    [void]$second.AppendChild($run)
    [void]$root.AppendChild($second)

    $entry.Delete()
    $replacement = $document.CreateEntry('Contents/section0.xml')
    $stream = $replacement.Open()
    try { $section.Save($stream) }
    finally { $stream.Dispose() }
}
finally { $document.Dispose() }
