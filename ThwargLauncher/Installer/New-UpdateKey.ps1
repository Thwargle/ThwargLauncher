#requires -Version 7.6
[CmdletBinding(DefaultParameterSetName='Generate')]
param(
    [Parameter(ParameterSetName='Generate')][string]$UpdateKeyPath,
    [Parameter(ParameterSetName='Generate')][securestring]$KeyPassword,
    [Parameter(Mandatory,ParameterSetName='EnrollCertificate')][ValidatePattern('^[0-9A-Fa-f]{40}$')][string]$CertificateThumbprint
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot\UpdateKey.ps1"

$path = Get-UpdateKeyPath $UpdateKeyPath
if ((Test-Path -LiteralPath $path) -or (Test-Path -LiteralPath $updateKeyPin)) {
    throw 'An update key or public fingerprint already exists. Restore the original key for future releases.'
}

function Write-NewFile([string]$Filename, [byte[]]$Bytes) {
    $stream = [IO.File]::Open($Filename, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
    try { $stream.Write($Bytes, 0, $Bytes.Length) } finally { $stream.Dispose() }
}

if ($CertificateThumbprint) {
    # Explicit enrollment only. Certificate renewal must never replace the pin.
    $cert = Get-Item -LiteralPath "Cert:\CurrentUser\My\$CertificateThumbprint"
    $key = $null
    try {
        $key = [Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPublicKey($cert)
        if (!$key -or $key.KeySize -lt 2048) { throw 'Use the original RSA update signing certificate (at least 2048 bits).' }
        $fingerprint = Get-UpdateKeyFingerprint $key
        Write-NewFile $updateKeyPin ([Text.Encoding]::ASCII.GetBytes($fingerprint + [Environment]::NewLine))
        Write-Host "Commit the public fingerprint file $updateKeyPin ($fingerprint)."
    } finally {
        if ($key) { $key.Dispose() }
        $cert.Dispose()
    }
    return
}

if (!$KeyPassword) {
    $KeyPassword = Read-Host 'New update key password (at least 16 characters)' -AsSecureString
    $confirmation = Read-Host 'Confirm the update key password' -AsSecureString
} else {
    $confirmation = $KeyPassword
}
if ($KeyPassword.Length -lt 16) { throw 'Use a strong password of at least 16 characters.' }

$key = [Security.Cryptography.RSA]::Create(3072)
$cert = $check = $null
try {
    # The certificate is a container for the pinned public key. It is never a Windows trust anchor.
    $request = [Security.Cryptography.X509Certificates.CertificateRequest]::new('CN=ThwargLauncher update verification',
        $key, [Security.Cryptography.HashAlgorithmName]::SHA256, [Security.Cryptography.RSASignaturePadding]::Pkcs1)
    $cert = $request.CreateSelfSigned([DateTimeOffset]::UtcNow.AddMinutes(-5), [DateTimeOffset]::UtcNow.AddYears(20))
    $pbe = [Security.Cryptography.PbeParameters]::new([Security.Cryptography.PbeEncryptionAlgorithm]::Aes256Cbc,
        [Security.Cryptography.HashAlgorithmName]::SHA256, 300000)
    $pfx = $cert.ExportPkcs12($pbe, [Net.NetworkCredential]::new('', $KeyPassword).Password)
    try { $check = Read-UpdateKey $pfx $confirmation }
    catch { throw 'Could not reopen the encrypted key. Check that the two passwords match. No files were written.' }
    if (!$check.HasPrivateKey -or !$check.Equals($cert)) { throw 'The private key failed its export check.' }

    $fingerprint = Get-UpdateKeyFingerprint $key
    $null = [IO.Directory]::CreateDirectory((Split-Path $path))
    Write-NewFile $path $pfx
    Write-NewFile $updateKeyPin ([Text.Encoding]::ASCII.GetBytes($fingerprint + [Environment]::NewLine))
    Write-Host "Back up the encrypted private key at $path and store its password separately."
    Write-Host "Commit only the public fingerprint file $updateKeyPin ($fingerprint)."
} finally {
    if ($check) { $check.Dispose() }
    if ($cert) { $cert.Dispose() }
    $key.Dispose()
}
