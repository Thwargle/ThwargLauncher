#requires -Version 7.2
# Used by Build-Release.ps1. All tools and intermediate outputs are local to obj.
function Get-ReleasePackage([string]$Name, [string]$Hash, [string]$PackageVersion = '5.0.2') {
    $filename = "$Name.$PackageVersion.nupkg"
    $pkg = Join-Path $toolRoot $filename
    if (!(Test-Path -LiteralPath $pkg)) {
        Invoke-WebRequest "https://api.nuget.org/v3-flatcontainer/$Name/$PackageVersion/$filename" -OutFile $pkg
    }
    if ((Get-FileHash -LiteralPath $pkg).Hash -ne $Hash) { throw "Unexpected NuGet package hash for $filename" }
    $folder = Join-Path $work $Name
    [IO.Compression.ZipFile]::ExtractToDirectory($pkg, $folder)
    return $folder
}

function Initialize-ReleaseTools {
    $script:toolRoot = (New-Item -ItemType Directory -Force -Path "$project\obj\release-tools").FullName
    $w = Get-ReleasePackage 'wix' 'F30EF0C74E2A986126539C5780BE93AC24E8136EAF723B1937B26272703AE173'
    $ui = Get-ReleasePackage 'wixtoolset.ui.wixext' '5EF2C707614B9F70B6BBADD2D4ABCB4124EFEE215E9B16BFBC80113079A604C7'
    $json = "$root\packages\Newtonsoft.Json.13.0.3\lib\net20\Newtonsoft.Json.dll"
    if (!(Test-Path -LiteralPath $json)) {
        $restore = Get-ReleasePackage 'newtonsoft.json' '872FC189E638AB1056555B03AAA38F68BCB54286E221AA646EB1129BABF63C77' '13.0.3'
        $null = New-Item -ItemType Directory -Force -Path (Split-Path $json)
        Copy-Item -LiteralPath "$restore\lib\net20\Newtonsoft.Json.dll" -Destination $json
    }
    if ((Get-FileHash -LiteralPath $json).Hash -ne '0F89B82C6B76816B17286951BA83201C71B6611F3E75E907552247DFC72034F2') {
        throw 'The shared .NET 2.0 Newtonsoft.Json binary did not match the expected release.'
    }
    $script:wix = "$w\tools\net6.0\any\wix.dll"
    $script:extension = "$ui\wixext5\WixToolset.UI.wixext.dll"
    $vswhere = Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Microsoft Visual Studio\Installer\vswhere.exe'
    $vs = & $vswhere -latest -products '*' -requires Microsoft.Component.MSBuild Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
    if (!$vs) { throw 'Install Visual Studio MSBuild and the C++ x86 tools.' }
    $script:msbuild = "$vs\MSBuild\Current\Bin\MSBuild.exe"
    $vc = (Get-ChildItem "$vs\VC\Tools\MSVC" -Directory | Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1).FullName
    $kits = Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Windows Kits\10'
    $sdk = (Get-ChildItem "$kits\Include" -Directory | Where-Object { Test-Path "$($_.FullName)\um\Msi.h" } |
        Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1).Name
    if (!$sdk) { throw 'Windows SDK headers and libraries are required.' }
    $script:signtool = "$kits\bin\$sdk\x64\signtool.exe"
    $script:guard = "$work\SetupGuard.dll"
    $include = "$kits\Include\$sdk"
    $lib = "$kits\Lib\$sdk"
    Push-Location -LiteralPath $work
    try {
        $defines = @()
        if ($TestOnly) { $defines += '/DTEST_FIXTURE' }
        & "$vc\bin\Hostx64\x86\cl.exe" @defines /nologo /O2 /EHsc /MT /LD /guard:cf /W4 "/I$vc\include" "/I$include\um" "/I$include\shared" "/I$include\ucrt" "$PSScriptRoot\SetupGuard.cpp" /link "/libpath:$vc\lib\x86" "/libpath:$lib\um\x86" "/libpath:$lib\ucrt\x86" "/out:$guard"
        if ($LASTEXITCODE) { throw 'Failed to build setup safety check.' }
    } finally { Pop-Location }
}

# Preserve 7.4 component identity, file groupings and key paths. Late major
# upgrades require matching component reference counts across both packages.
$componentMap = [ordered]@{
    '4FCECFE5-6D37-417A-A4C3-094EEDEA8AAA' = @('ThwargLauncher.exe')
    '04FCA4A0-319B-4DC8-BF2B-18411F4698F0' = @('ThwargFilter.dll')
    '0F63A4D9-B1FA-40B9-B1C9-B7A74980D57A' = @('App.config','ThwargLauncher.exe.config','ThwargFilter.dll.config')
    '01CFA4D6-26A1-47DD-96ED-CC17D8C00B31' = @('CSharpCLI.dll')
    '8BEC767A-8C3B-4CD7-81EC-6971DA292B36' = @('Decal.Adapter.dll')
    'CA028219-950A-449E-B5E9-BD368D00929E' = @('injector.dll')
    '119A274B-B115-480B-BC93-356B1016AA42' = @('Intelli.WPF.Controls.dll')
    'C8787569-DBBD-4F7E-A4F9-E4DB32E06125' = @('Newtonsoft.Json.dll')
    'F9749020-279A-4F75-B435-41787CD84A95' = @('stdole.dll')
    'E282A294-1839-45AE-8A9F-62250E92E2ED' = @('VCS5.dll')
    '924688CE-C3DC-45C0-AC92-91537CED247F' = @('VirindiViewService.dll')
    '6C58CEE3-2EE5-4A9C-B385-71E0B0F483F2' = @('Images\ACCoverArt.jpg','Images\Credit.PNG','Images\DecalSetting.png',
        'Images\ThwargLogo.ico','Images\ThwargLogo.png','Images\UserPreferences.png')
    'E5103B02-5554-4B50-88A5-DF4DEC1C86C3' = @('Images\backgrounds\acwallpaperwide10yrs.jpg','Images\backgrounds\acwallpaperwideaerbax.jpg',
        'Images\backgrounds\acwallpaperwideaerfalle.jpg','Images\backgrounds\acwallpaperwideGroup.jpg')
}
$fixtureIds = @{}
function New-LauncherPackage([string]$Source, [string]$Version, [string]$Output, [string]$LabId, [switch]$Legacy) {
    if ($Legacy -and !$LabId) { throw 'The 7.4 fixture is only permitted with an isolated test identity.' }
    $groups = [ordered]@{} + $componentMap
    if ($Legacy) { $groups['EF193832-3372-4BCB-B654-67B262593350'] = @('updater.exe','updater.ini') }
    $payload = Join-Path $work "Payload-$Version-$LabId.wxs"
    $rows = foreach ($entry in $groups.GetEnumerator()) {
        $guid = $entry.Key
        if ($LabId) {
            if (!$fixtureIds.ContainsKey($guid)) { $fixtureIds[$guid] = [guid]::NewGuid().ToString() }
            $guid = $fixtureIds[$guid]
        }
        $primary = $entry.Value[0]
        $directory = switch (Split-Path $primary) {
            'Images' { 'Images' }
            'Images\backgrounds' { 'Backgrounds' }
            default { 'INSTALLFOLDER' }
        }
        $component = $primary -replace '[^a-zA-Z0-9]', '_'
        '<Component Id="C_{0}" Directory="{1}" Guid="{2}">' -f $component,$directory,$guid
        foreach ($file in $entry.Value) {
            $path = (Resolve-Path -LiteralPath (Join-Path $Source $file)).Path
            $id = $file -replace '[^a-zA-Z0-9]', '_'
            $key = if ($file -eq $primary) { 'yes' } else { 'no' }
            '<File Id="F_{0}" Source="{1}" KeyPath="{2}" />' -f $id,[Security.SecurityElement]::Escape($path),$key
        }
        if (!$LabId -and $primary -eq 'ThwargLauncher.exe') {
            '<Shortcut Id="StartShortcut" Directory="Menu" Name="ThwargLauncher" Target="[INSTALLFOLDER]ThwargLauncher.exe" WorkingDirectory="INSTALLFOLDER" />'
            '<Shortcut Id="DesktopShortcut" Directory="DesktopFolder" Name="ThwargLauncher" Target="[INSTALLFOLDER]ThwargLauncher.exe" WorkingDirectory="INSTALLFOLDER" />'
        }
        '</Component>'
    }
    Set-Content -LiteralPath $payload -Encoding utf8 -Value (@('<Wix xmlns="http://wixtoolset.org/schemas/v4/wxs"><Fragment><ComponentGroup Id="Payload">') + $rows + '</ComponentGroup></Fragment></Wix>')
    $options = @('build','-arch','x86','-pdbtype','none','-ext',$extension,'-d',"Guard=$guard",'-d',"Version=$Version",
        '-d',"Source=$project",'-o',$Output,"$PSScriptRoot\Launcher.wxs",$payload)
    if ($LabId) { $options += @('-d',"LabId=$LabId") }
    & dotnet --roll-forward Major $wix @options
    if ($LASTEXITCODE) { throw "WiX failed to build $Output" }
}
