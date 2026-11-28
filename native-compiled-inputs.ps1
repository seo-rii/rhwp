function Get-NativeCompiledInputsSha256 {
    # The release DLL build excludes test sources. A candidate can be reused for
    # corrected contract tests only if all other tracked source entries match.
    $entries = @(git ls-tree -r --full-tree HEAD | Where-Object {
        $_ -notmatch '\tbindings/Native/tests/'
    })
    if ($entries.Count -eq 0) { throw 'The source tree inventory is unavailable.' }
    $bytes = [Text.Encoding]::UTF8.GetBytes(($entries -join "`n"))
    return [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)).ToLowerInvariant()
}
