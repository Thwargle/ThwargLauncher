# Shared by New-UpdateKey.ps1 and Build-Release.ps1.
$updateKeyPin = Join-Path $PSScriptRoot 'UpdateKey.sha256'

function Get-UpdateKeyPath([string]$Path) {
    if (!$Path) {
        $Path = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Thwargle Games\Signing\ThwargLauncher-Updates.pfx'
    }
    $fullPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Path)
    $repository = (Split-Path (Split-Path $PSScriptRoot)) + '\'
    if ($fullPath.StartsWith($repository, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Keep the private update key outside the repository.'
    }
    return $fullPath
}

function Get-UpdateKeyFingerprint([Security.Cryptography.RSA]$Key) {
    return [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($Key.ExportSubjectPublicKeyInfo()))
}

# Both the certificate and PFX release paths must use the already enrolled key.
function Assert-UpdateKey([Security.Cryptography.RSA]$Key) {
    if (!(Test-Path -LiteralPath $updateKeyPin -PathType Leaf)) {
        throw 'Missing UpdateKey.sha256. Restore the original fingerprint or enroll the first release key with New-UpdateKey.ps1.'
    }
    $expected = [IO.File]::ReadAllText($updateKeyPin).Trim()
    if ($expected -notmatch '^[0-9a-fA-F]{64}$' -or (Get-UpdateKeyFingerprint $Key) -ne $expected) {
        throw 'Update signing key does not match UpdateKey.sha256. Restore the original signing key so installed clients can verify updates.'
    }
}

function Read-UpdateKey([byte[]]$Bytes, [securestring]$Password) {
    if (!$Password -or !$Password.Length) { throw 'An update key password is required.' }
    # Never install the private key or change certificate trust on this machine.
    return [Security.Cryptography.X509Certificates.X509Certificate2]::new($Bytes, $Password,
        [Security.Cryptography.X509Certificates.X509KeyStorageFlags]::EphemeralKeySet)
}
