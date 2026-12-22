#requires -Version 7.2
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot\..\Installer\UpdateKey.ps1"
# This script runs in its own scope. Never read or overwrite the production pin.
$null = [IO.Directory]::CreateDirectory("$PSScriptRoot\..\ThwargLauncher\obj")
$updateKeyPin = Join-Path $PSScriptRoot ("..\ThwargLauncher\obj\pin-{0}.sha256" -f [guid]::NewGuid())
$original = [Security.Cryptography.RSA]::Create(2048)
$replacement = [Security.Cryptography.RSA]::Create(2048)
function Assert-RejectedKey($Key, $Expected) {
    try { Assert-UpdateKey $Key }
    catch { if ($_.Exception.Message -notlike $Expected) { throw }; return }
    throw 'Release signing accepted an unpinned key.'
}
try {
    Assert-RejectedKey $original 'Missing UpdateKey.sha256*'
    [IO.File]::WriteAllText($updateKeyPin, 'truncated')
    Assert-RejectedKey $original '*does not match*'
    [IO.File]::WriteAllText($updateKeyPin, (Get-UpdateKeyFingerprint $original))
    Assert-UpdateKey $original
    Assert-RejectedKey $replacement '*does not match*'
    Write-Host 'Update key continuity, missing pin and malformed pin checks passed.'
} finally {
    $original.Dispose()
    $replacement.Dispose()
    [IO.File]::Delete($updateKeyPin)
}
