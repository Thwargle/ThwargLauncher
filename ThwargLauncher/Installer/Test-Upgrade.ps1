#requires -Version 7.2
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Work,
    [Parameter(Mandatory)][guid]$LabId,
    [Parameter(Mandatory)][version]$Version,
    [Parameter(Mandatory)][string]$LegacyDirectory
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$production = [guid]'FEB2E1D3-6E17-4EC1-A634-9F806BEAAE54'
$base = (Resolve-Path -LiteralPath "$PSScriptRoot\..\ThwargLauncher\obj").Path
$Work = (Resolve-Path -LiteralPath $Work).Path
if ($LabId -eq $production -or $LabId -eq [guid]::Empty -or (Split-Path $Work) -ne $base -or
    (Split-Path $Work -Leaf) -notmatch '^Release-[0-9a-f]{32}$') { throw 'Invalid test workspace or identity' }
$legacy = "$Work\legacy.msi"
$new = "$Work\stage\ThwargLauncher-$Version.msi"
$folder = "$Work\Existing custom install"
$data = "$Work\Simulated AppData\ThwargLauncher"
$reg = "Software\Thwargle Games\UpgradeTests\$LabId"
$installer = New-Object -ComObject WindowsInstaller.Installer

function Read-MsiTable([string]$Package,[string]$Sql) {
    $db = $installer.OpenDatabase($Package,0)
    $view = $db.OpenView($Sql)
    [void]$view.Execute()
    try {
        while ($row = $view.Fetch()) { $row.StringData(1) }
    } finally { [void]$view.Close() }
}

function Read-MsiProperty([string]$Package,[string]$Name) {
    Read-MsiTable $Package ('SELECT `Value` FROM `Property` WHERE `Property`=''{0}''' -f $Name)
}
# Never execute the production-layout MSI. Only accept the two per-user
# fixtures created for this run, with no link to a real UpgradeCode.
$layout = "$Work\machine-layout.msi"
if ([guid](Read-MsiProperty $layout 'UpgradeCode') -ne $production -or
    (Read-MsiProperty $layout 'ALLUSERS') -ne '1' -or
    (Read-MsiProperty $layout 'ProductVersion') -ne $Version.ToString()) { throw 'Unexpected release identity' }
foreach ($package in $legacy,$new) {
    $related = @(Read-MsiTable $package 'SELECT `UpgradeCode` FROM `Upgrade`')
    if ([guid](Read-MsiProperty $package 'UpgradeCode') -ne $LabId -or
        (Read-MsiProperty $package 'ALLUSERS') -or
        !$related.Count -or ($related | Where-Object { [guid]$_ -ne $LabId })) {
        throw "Refusing to install non-test package $package"
    }
}
$oldCode = Read-MsiProperty $legacy 'ProductCode'
$newCode = Read-MsiProperty $new 'ProductCode'
if ($oldCode -eq $newCode -or $oldCode -eq '{2AE880B5-F094-4BB6-913C-0FB7DD2EDCA1}') { throw 'Unexpected product identity' }

function Invoke-TestMsi([string]$Name, [string]$Operation, [string]$Extra = '', [switch]$ExpectFailure) {
    $log = "$Work\$Name.log"
    $argsLine = '{0} /qn /norestart /l*v "{1}" {2}' -f $Operation,$log,$Extra
    $proc = Start-Process -FilePath "$env:SystemRoot\System32\msiexec.exe" -ArgumentList $argsLine -WindowStyle Hidden -PassThru -Wait
    Write-Host "$Name returned $($proc.ExitCode)"
    if ((!$ExpectFailure -and $proc.ExitCode -ne 0) -or ($ExpectFailure -and $proc.ExitCode -ne 1603)) {
        Get-Content -LiteralPath $log -Tail 12
        throw "Unexpected installer result $($proc.ExitCode). See $log"
    }
}

function Test-Data([string]$Expected, [string]$Mode) {
    if (([Microsoft.Win32.Registry]::CurrentUser.OpenSubKey($reg)).GetValue('Version') -ne $Expected -or
        (Get-Item -LiteralPath "$folder\ThwargLauncher.exe").VersionInfo.FileVersion -ne $Expected) {
        throw 'Installer did not preserve the custom destination and version marker.'
    }
    $source = if ($Expected -eq '7.4.0.0') { $LegacyDirectory } else { "$Work\bin" }
    foreach ($name in 'ThwargLauncher.exe','ThwargFilter.dll','ThwargLauncher.exe.config','ThwargFilter.dll.config') {
        if ((Get-FileHash -LiteralPath "$folder\$name").Hash -ne (Get-FileHash -LiteralPath "$source\$name").Hash) {
            throw "The installed $name differs from the $Expected release."
        }
    }
    & "$Work\UpgradeData.exe" $folder $data $Expected $Mode
    if ($LASTEXITCODE) { throw 'Installed data compatibility check failed.' }
}

function Test-OldUpdater {
    $temp = (New-Item -ItemType Directory -Path "$Work\Check-$([guid]::NewGuid())").FullName
    $null = New-Item -ItemType Directory -Path "$temp\cache"
    Copy-Item -LiteralPath "$folder\updater.exe" -Destination $temp
    $feed = Get-Content -LiteralPath "$Work\stage\updates.txt" -Raw
    $url = 'file://' + "$temp\updates.txt".Replace('\','/')
    $ini = @('[General]', "AppDir=$temp\", "ID={$LabId}", 'ApplicationName=ThwargLauncher', "CompanyName=FeedCheck-$LabId",
        'ApplicationVersion=7.4.0.0', 'DefaultCommandLine=/justcheck','CheckFrequency=2', "DownloadsFolder=$temp\cache\",
        'Flags=PerMachine|ShowConfigOptionsButton',"URL=$url")
    [IO.File]::WriteAllLines("$temp\updater.ini", $ini, [Text.Encoding]::ASCII)
    [IO.File]::WriteAllText("$temp\updates.txt", $feed.Replace('HKUD\Software\Thwargle Games\ThwargLauncher\Version',"HKCU\$reg\Version"),[Text.Encoding]::ASCII)
    $check = Start-Process -FilePath "$temp\updater.exe" -ArgumentList '/justcheck' -WorkingDirectory $temp -WindowStyle Hidden -PassThru -Wait
    if ($check.ExitCode -ne 0) { throw "The legacy updater did not detect the upgrade ($($check.ExitCode))" }
    Write-Host 'The 7.4 updater recognized the local release.'
}

function Build-SettingsProbe([string]$Source, [switch]$Legacy) {
    $inputs = if ($Legacy) { '/define:LEGACY' } else { "$PSScriptRoot\..\ReleaseVersion.cs" }
    & "$framework\csc.exe" /nologo /platform:x86 /reference:System.Configuration.dll "/out:$probe" "$PSScriptRoot\..\Tests\UpgradeSettings.cs" $inputs
    if ($LASTEXITCODE) { throw 'Could not compile settings probe' }
    Copy-Item -LiteralPath "$Source\ThwargLauncher.exe.config" -Destination "$probe.config" -Force
}

function Get-FixtureSnapshot {
    (Get-ChildItem -LiteralPath $data -Recurse -File | Sort-Object FullName | ForEach-Object {
        $_.FullName + '=' + (Get-FileHash -LiteralPath $_.FullName).Hash
    }) -join '|'
}

if (Test-Path -LiteralPath $folder) { throw 'Use a fresh test directory.' }
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319'
& "$framework\csc.exe" /nologo /platform:x86 /target:exe "/out:$Work\UpgradeData.exe" "$PSScriptRoot\..\Tests\UpgradeData.cs"
if ($LASTEXITCODE) { throw 'Could not compile upgrade checks' }
try {
    Invoke-TestMsi 'legacy-install' ('/i "{0}"' -f $legacy) ('INSTALLFOLDER="{0}"' -f $folder)
    if ((Get-FileHash "$folder\updater.exe").Hash -ne (Get-FileHash "$LegacyDirectory\updater.exe").Hash) {
        throw 'Wrong legacy updater.'
    }
    Test-Data '7.4.0.0' 'create'
    $before = Get-FixtureSnapshot
    Test-OldUpdater
    $install = '/i "{0}"' -f $new
    $lock = (New-Item -ItemType Directory -Path "$Work\lock-$([Guid]::NewGuid())").FullName
    $holder = Start-Process -FilePath "$Work\UpgradeData.exe" -ArgumentList ('"{0}" "{1}" 7.4.0.0 hold' -f $folder,$lock) -PassThru -WindowStyle Hidden
    try {
        for ($i=0; $i -lt 100 -and !(Test-Path -LiteralPath "$lock\ready"); $i++) { Start-Sleep -Milliseconds 100 }
        if (!(Test-Path -LiteralPath "$lock\ready")) { throw 'Could not start filter lock simulation.' }
        Invoke-TestMsi 'locked' $install -ExpectFailure
        if (!(Select-String -Path "$Work\locked.log" -SimpleMatch 'Close ThwargLauncher and all games' -Quiet)) { throw 'Missing client guard' }
    } finally {
        [IO.File]::WriteAllText("$lock\release",'done')
        [void]$holder.WaitForExit(5000)
    }
    Invoke-TestMsi 'rollback' $install 'FAILUPGRADE=1' -ExpectFailure
    if (!(Select-String -Path "$Work\rollback.log" -SimpleMatch 'Intentional rollback test' -Quiet)) { throw 'Failure injection was not reached.' }
    Test-Data '7.4.0.0' 'verify'
    if ($installer.ProductState($oldCode) -ne 5) { throw 'Rollback did not restore the MSI registration.' }
    if ($before -ne (Get-FixtureSnapshot)) { throw 'Rollback changed account or profile data.' }
    # Exercise the actual inherited MSI lock through the x86 setup process.
    $probe = "$Work\ThwargSettingsProbe.exe"
    Build-SettingsProbe "$Work\bin"
    & $probe "$Work\bin" install $new "$Work\upgrade.log"
    if ($LASTEXITCODE) { throw "Upgrade with locked package failed ($LASTEXITCODE). See $Work\upgrade.log" }
    Write-Host 'Upgrade with inherited package lock returned 0'
    if ($installer.ProductState($oldCode) -ne -1) { throw 'Old product still registered.' }
    if ($before -ne (Get-FixtureSnapshot)) { throw 'Upgrade changed account or profile data.' }
    Test-Data $Version.ToString() 'verify'
    Build-SettingsProbe $LegacyDirectory -Legacy
    & $probe $LegacyDirectory create
    if ($LASTEXITCODE) { throw 'Original settings fixture failed' }
    Build-SettingsProbe $folder
    & $probe $folder verify
    if ($LASTEXITCODE) { throw 'Settings migration failed' }
    if ((Test-Path -LiteralPath "$folder\updater.exe") -or (Test-Path -LiteralPath "$folder\updater.ini")) { throw 'Obsolete updater remains.' }
    Invoke-TestMsi 'downgrade' ('/i "{0}"' -f $legacy) -ExpectFailure
    Test-Data $Version.ToString() 'verify'
} finally {
    foreach ($product in $newCode,$oldCode) {
        if ($installer.ProductState($product) -eq 5) {
            Invoke-TestMsi "uninstall-$product" "/x $product"
        }
    }
}
if ($before -ne (Get-FixtureSnapshot)) { throw 'Uninstall changed test data.' }
if ($installer.ProductState($oldCode) -ne -1 -or $installer.ProductState($newCode) -ne -1) {
    throw 'Windows Installer did not remove the test registrations.'
}
Write-Host 'Upgrade, rollback, downgrade rejection and data preservation passed.'
