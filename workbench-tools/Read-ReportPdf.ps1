[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Path,
    [Parameter(Mandatory)][int]$ExpectedPages
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Runtime.WindowsRuntime
$fileType = [Windows.Storage.StorageFile, Windows.Storage, ContentType=WindowsRuntime]
$pdfType = [Windows.Data.Pdf.PdfDocument, Windows.Data.Pdf, ContentType=WindowsRuntime]
$asTask = [System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object {
    $_.Name -eq 'AsTask' -and $_.IsGenericMethodDefinition -and $_.GetParameters().Count -eq 1 -and
        $_.GetParameters()[0].ParameterType.Name -ceq 'IAsyncOperation`1'
} | Select-Object -First 1
$file = $asTask.MakeGenericMethod($fileType).Invoke($null, @($fileType::GetFileFromPathAsync($Path)))
if (-not $file.Wait(20000)) { throw 'Timed out opening the report PDF.' }
$opened = $asTask.MakeGenericMethod($pdfType).Invoke($null, @($pdfType::LoadFromFileAsync($file.Result)))
if (-not $opened.Wait(20000)) { throw 'Timed out reading the report PDF.' }
if ($opened.Result.PageCount -ne $ExpectedPages) {
    throw "Windows read $($opened.Result.PageCount) pages, expected $ExpectedPages."
}
Write-Output "Windows.Data.Pdf read all $ExpectedPages pages."
