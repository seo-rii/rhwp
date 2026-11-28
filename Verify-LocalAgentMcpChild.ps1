[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $AppPath,
    [Parameter(Mandatory)][string] $Evidence
)
$ErrorActionPreference = 'Stop'
$exe = (Resolve-Path -LiteralPath $AppPath).Path
$id = [Guid]::NewGuid().ToString('N')
$localData = [Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)
$workspace = Join-Path $localData "RHWP/LocalAgent/$id"
$utf8 = [Text.UTF8Encoding]::new($false)
$proof = [ordered]@{
    status = 'failed'
    executableSha256 = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash.ToLowerInvariant()
}
$process = $null
try {
    $null = New-Item -ItemType Directory -Path $workspace
    $selection = 'RHWP fixture: 한글 선택 123'
    $digest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($utf8.GetBytes($selection))).ToLowerInvariant()
    $context = @{ Scope = 'selection'; Text = $selection; Truncated = $false; CanPropose = $true }
    [IO.File]::WriteAllText((Join-Path $workspace 'context.json'), ($context | ConvertTo-Json -Compress), $utf8)
    $start = [Diagnostics.ProcessStartInfo]::new($exe)
    $start.UseShellExecute = $false
    $start.WorkingDirectory = $workspace
    $start.RedirectStandardInput = $start.RedirectStandardOutput = $start.RedirectStandardError = $true
    $start.StandardInputEncoding = $start.StandardOutputEncoding = $utf8
    $start.CreateNoWindow = $true
    $start.ArgumentList.Add('--rhwp-local-agent-mcp')
    $start.ArgumentList.Add($id)
    $process = [Diagnostics.Process]::Start($start)
    $out = $process.StandardOutput.ReadToEndAsync()
    $stderr = $process.StandardError.ReadToEndAsync()
    $messages = @(
        @{ jsonrpc = '2.0'; id = 1; method = 'initialize'; params = @{ protocolVersion = '2025-11-25' } }
        @{ jsonrpc = '2.0'; method = 'notifications/initialized' }
        @{ jsonrpc = '2.0'; id = 2; method = 'tools/list' }
        @{ jsonrpc = '2.0'; id = 3; method = 'tools/call'; params = @{ name = 'read_context'; arguments = @{} } }
        @{ jsonrpc = '2.0'; id = 4; method = 'tools/call'; params = @{
            name = 'propose_replacement'; arguments = @{ expectedSha256 = ('0' * 64); replacement = '잘못된 제안' }
        } }
        @{ jsonrpc = '2.0'; id = 5; method = 'tools/call'; params = @{
            name = 'propose_replacement'; arguments = @{ expectedSha256 = $digest; replacement = '새 문장' }
        } }
    )
    foreach ($message in $messages) { $process.StandardInput.WriteLine(($message | ConvertTo-Json -Depth 8 -Compress)) }
    $process.StandardInput.Close()
    if (-not $process.WaitForExit(18000) -or $process.ExitCode -ne 0) {
        throw 'The WinUI executable did not complete the standalone MCP pipe run.'
    }
    if ($stderr.GetAwaiter().GetResult()) { throw 'The standalone MCP process unexpectedly reported stderr.' }
    $replies = @($out.GetAwaiter().GetResult().Split([char]10) | Where-Object {
        -not [string]::IsNullOrWhiteSpace($_)
    } | ConvertFrom-Json)
    if ($replies.Count -ne 5 -or $replies[0].result.protocolVersion -cne '2025-11-25' -or
        ($replies[1].result.tools.name -join ',') -cne 'read_context,propose_replacement') {
        throw 'Unexpected MCP initialization, message framing, or tool discovery.'
    }
    $returned = $replies[2].result.content[0].text | ConvertFrom-Json
    if ($returned.text -cne $selection -or $returned.sha256 -cne $digest -or
        -not $replies[3].result.isError -or $replies[4].result.isError) {
        throw 'The local MCP read or hash-bound proposal contract failed.'
    }
    $proposal = Get-Content -LiteralPath (Join-Path $workspace 'proposal.json') -Raw | ConvertFrom-Json
    if ($proposal.ContextSha256 -cne $digest -or $proposal.Replacement -cne '새 문장') {
        throw 'The accepted proposal was not staged with the correct context.'
    }
    $proof.protocol = $replies[0].result.protocolVersion
    $proof.readSelection = $true
    $proof.rejectedStaleHash = $true
    $proof.stagedProposal = $true
    $proof.status = 'passed'
}
catch {
    $proof.error = $_.Exception.Message
    throw
}
finally {
    if ($process) {
        if (-not $process.HasExited) { $process.Kill($true); $process.WaitForExit() }
        $process.Dispose()
    }
    if (Test-Path -LiteralPath $workspace) { Remove-Item -LiteralPath $workspace -Recurse -Force }
    $proof | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $Evidence -Encoding utf8
}
