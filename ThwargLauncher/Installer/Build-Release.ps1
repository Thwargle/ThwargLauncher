#requires -Version 7.2
[CmdletBinding(DefaultParameterSetName='Signed')]
param(
    [Parameter(Mandatory,ParameterSetName='Local')][switch]$TestOnly,
    [Parameter(Mandatory,ParameterSetName='OwnKey')][switch]$UseLocalKey,
    [Parameter(ParameterSetName='OwnKey')][string]$UpdateKeyPath,
    [Parameter(ParameterSetName='OwnKey')][securestring]$KeyPassword,
    [Parameter(Mandatory,ParameterSetName='Signed')]
    [Parameter(ParameterSetName='OwnKey')][ValidatePattern('^[0-9A-Fa-f]{40}$')][string]$CertificateThumbprint,
    [string]$NotesFile = "$PSScriptRoot\ReleaseNotes.txt",
    [string]$LegacyDirectory = (Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Thwargle Games\ThwargLauncher')
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$root = Split-Path $PSScriptRoot
$project = Join-Path $root 'ThwargLauncher'
. "$PSScriptRoot\Tools.ps1"
. "$PSScriptRoot\UpdateKey.ps1"
$versionText = Get-Content -LiteralPath "$root\ReleaseVersion.cs" -Raw
if ($versionText -notmatch 'const string Version = "(\d+\.\d+\.\d+\.0)"') { throw 'Expected a four-part version ending in .0' }
$version = $Matches[1]
$v = [version]$version
if ($v -le [version]'7.4.0.0' -or $v.ToString() -ne $version -or $v.Major -gt 255 -or $v.Minor -gt 255 -or $v.Build -gt 65534) {
    throw 'Use an MSI-compatible version after 7.4.0.0.'
}
$notes = (Get-Content -LiteralPath $NotesFile -Raw).Trim()
if (!$notes -or [Text.Encoding]::UTF8.GetByteCount($notes) -gt 16000) { throw 'Release notes must be between 1 and 16000 bytes.' }
function Set-ReleaseSignature([string]$Filename) {
    & $signtool sign /sha1 $CertificateThumbprint /fd SHA256 /tr 'http://timestamp.digicert.com' /td SHA256 $Filename
    if ($LASTEXITCODE) { throw "Signing failed for $Filename" }
    & $signtool verify /pa /tw $Filename
    if ($LASTEXITCODE) { throw "Signature verification failed for $Filename" }
}

$labId = $key = $cert = $null
try {
    if ($TestOnly) {
        & "$root\Tests\Test-UpdateKey.ps1"
        $labId = [guid]::NewGuid().ToString()
        $key = [Security.Cryptography.RSA]::Create(2048)
        $request = [Security.Cryptography.X509Certificates.CertificateRequest]::new('CN=ThwargLauncher local test only', $key,
            [Security.Cryptography.HashAlgorithmName]::SHA256, [Security.Cryptography.RSASignaturePadding]::Pkcs1)
        $cert = $request.CreateSelfSigned([DateTimeOffset]::UtcNow.AddMinutes(-5), [DateTimeOffset]::UtcNow.AddDays(1))
    } else {
        if ($CertificateThumbprint) {
            $cert = Get-Item -LiteralPath "Cert:\CurrentUser\My\$CertificateThumbprint"
            $usages = @($cert.Extensions | Where-Object { $_ -is [Security.Cryptography.X509Certificates.X509EnhancedKeyUsageExtension] } |
                ForEach-Object { $_.EnhancedKeyUsages } | ForEach-Object { $_.Value })
            if (!$cert.HasPrivateKey -or !$cert.Verify() -or '1.3.6.1.5.5.7.3.3' -notin $usages) {
                throw 'Authenticode requires a trusted, current code signing certificate with a private key.'
            }
        }
        if ($UseLocalKey) {
            $path = Get-UpdateKeyPath $UpdateKeyPath
            if (!(Test-Path -LiteralPath $path -PathType Leaf)) { throw "Restore the private update key at $path or specify -UpdateKeyPath." }
            if (!$KeyPassword) { $KeyPassword = Read-Host 'Update key password' -AsSecureString }
            if ($cert) { $cert.Dispose() }
            $cert = Read-UpdateKey ([IO.File]::ReadAllBytes($path)) $KeyPassword
        }
        if (!$cert) { throw 'Specify -UseLocalKey or -CertificateThumbprint for a release.' }
        $key = [Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($cert)
        if (!$key -or $key.KeySize -lt 2048) { throw 'Use an RSA update signing key with at least 2048 bits.' }
        Assert-UpdateKey $key
        if (!$CertificateThumbprint) { Write-Warning 'Only the update manifest will be signed. Windows may display Unknown publisher for the installer.' }
    }
    $work = (New-Item -ItemType Directory -Path "$project\obj\Release-$([Guid]::NewGuid().ToString('N'))").FullName
    Write-Host "Build workspace $work"
    $public = "$work\UpdateSigner.cer"
    [IO.File]::WriteAllBytes($public, $cert.Export([Security.Cryptography.X509Certificates.X509ContentType]::Cert))
    Initialize-ReleaseTools
    $bin = "$work\bin"
    & $msbuild "$project\ThwargLauncher.csproj" /t:Rebuild /nologo /v:minimal /p:Configuration=Release /p:UseSharedCompilation=false "/p:OutDir=$bin/" "/p:UpdateCertificate=$public"
    if ($LASTEXITCODE) { throw 'Launcher build failed.' }
    foreach ($name in 'ThwargLauncher.exe','ThwargFilter.dll') {
        $binary = Get-Item -LiteralPath "$bin\$name"
        if ($binary.VersionInfo.FileVersion -ne $version -or [Reflection.AssemblyName]::GetAssemblyName($binary.FullName).Version.ToString() -ne $version) {
            throw "Refusing to package mismatched $name. Both the launcher and filter must be $version."
        }
        if ($CertificateThumbprint) { Set-ReleaseSignature "$bin\$name" }
    }
    if ($CertificateThumbprint) { Set-ReleaseSignature $guard }
    Copy-Item -LiteralPath "$project\Images\ThwargLogo.ico","$project\Images\ThwargLogo.png" -Destination "$bin\Images"
    $stage = (New-Item -ItemType Directory -Path "$work\stage").FullName
    $filename = "ThwargLauncher-$version.msi"
    $package = Join-Path $stage $filename
    New-LauncherPackage -Source $bin -Version $version -Output $package -LabId $labId
    if ($CertificateThumbprint) { Set-ReleaseSignature $package }
    $size = (Get-Item -LiteralPath $package).Length
    $hash = (Get-FileHash -LiteralPath $package -Algorithm SHA256).Hash
    $payload = [Text.Encoding]::UTF8.GetBytes((ConvertTo-Json -Compress -InputObject ([ordered]@{
        version=$version; notes=$notes; size=$size; sha256=$hash
    })))
    $signature = $key.SignData($payload, [Security.Cryptography.HashAlgorithmName]::SHA256, [Security.Cryptography.RSASignaturePadding]::Pkcs1)
    $json = ConvertTo-Json -Compress -InputObject ([ordered]@{
        payload=[Convert]::ToBase64String($payload); signature=[Convert]::ToBase64String($signature)
    })
    [IO.File]::WriteAllText("$stage\stable.json", $json, [Text.UTF8Encoding]::new($false))

    # The old 7.4 updater expects its original INI schema. Its MD5 field is for
    # compatibility only. The new updater verifies the signed SHA-256 digest.
    $url = if ($TestOnly) { 'https://example.invalid/' } else { 'https://thwargle.com/thwarglauncher/updates/' }
    $legacy = @(
        ';aiu;', '', "[ThwargLauncher-$version]", 'Name = ThwargLauncher', "ProductVersion = $version",
        "URL = $url$filename", "Size = $size", "ReleaseDate = $([DateTime]::UtcNow.ToString('dd/MM/yyyy',[cultureinfo]::InvariantCulture))",
        "MD5 = $((Get-FileHash -LiteralPath $package -Algorithm MD5).Hash.ToLowerInvariant())", "SHA256 = $hash",
        "ServerFileName = $filename", 'RegistryKey = HKUD\Software\Thwargle Games\ThwargLauncher\Version',
        "Version = $version", 'UpdatedApplications = ThwargLauncher[1.0-7.4]',
        "Description = ThwargLauncher $version includes the new built-in updater.",
        'Description1 = Exit all game clients before installing. Your accounts and profiles will be kept.',
        'Description2 = If setup reports that the launcher is open, exit it and run the installer from thwargle.com.',
        'AutoCloseApplication = [APPDIR]ThwargLauncher.exe'
    )
    [IO.File]::WriteAllLines("$stage\updates.txt", $legacy, [Text.Encoding]::ASCII)
    $legacyFilter = if ($TestOnly) { Join-Path $LegacyDirectory 'ThwargFilter.dll' }
    & "$root\Tests\Run.ps1" -Configuration Release -Binaries $bin -ReleaseFolder $stage -LegacyFilter $legacyFilter
    if ($TestOnly) {
        if ((Get-Item -LiteralPath "$LegacyDirectory\ThwargLauncher.exe").VersionInfo.FileVersion -ne '7.4.0.0') {
            throw 'Provide an installed 7.4.0.0 folder with -LegacyDirectory.'
        }
        New-LauncherPackage -Source $LegacyDirectory -Version '7.4.0.0' -Output "$work\legacy.msi" -LabId $labId -Legacy
        New-LauncherPackage -Source $bin -Version $version -Output "$work\machine-layout.msi"
        & "$PSScriptRoot\Test-Upgrade.ps1" -Work $work -LabId $labId -Version $version -LegacyDirectory $LegacyDirectory
        Write-Host "Passed isolated upgrade tests. Test binaries and manifests must never be published."
    } else {
        $output = Join-Path $root "artifacts\$version"
        if (Test-Path -LiteralPath $output) { throw 'Version already staged. Inspect the existing release before rebuilding.' }
        $null = New-Item -ItemType Directory -Force -Path (Split-Path $output)
        [IO.Directory]::Move($stage,$output)
        Write-Host "Release and signed manifest staged in $output. Nothing has been uploaded."
        Write-Host "$filename SHA-256 $hash"
    }
} finally {
    if ($key) { $key.Dispose() }
    if ($cert) { $cert.Dispose() }
}
