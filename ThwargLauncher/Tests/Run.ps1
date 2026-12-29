# Run after building ThwargLauncher.sln in the selected configuration.
param([ValidateSet('Debug','Release')] [string]$Configuration = 'Debug', [string]$Binaries, [string]$ReleaseFolder, [string]$LegacyFilter)
$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot '..\ThwargLauncher'
if (!$Binaries) { $Binaries = Join-Path $project "bin\$Configuration" }
$source = (Resolve-Path -LiteralPath $Binaries).Path
$test = (New-Item -ItemType Directory -Path (Join-Path $project ("obj\Regression tests " + [Guid]::NewGuid().ToString('N')))).FullName
Get-ChildItem -LiteralPath $source -File -Include *.exe,*.dll,*.config | Copy-Item -Destination $test
Copy-Item -LiteralPath (Join-Path $project 'SimpleLaunch\SimpleLaunchWindow.xaml') -Destination $test
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319'
$references = @('ThwargLauncher.exe', 'ThwargFilter.dll', 'CSharpCLI.dll') | ForEach-Object { "/reference:$test\$_" }
$references += @('PresentationFramework', 'PresentationCore', 'WindowsBase') | ForEach-Object { "/reference:$framework\WPF\$_.dll" }
$exe = Join-Path $test 'ThwargRegressionTests.exe'
$sources = 'RegressionTests.cs','CompatibilityTests.cs','RecoveryTests.cs','LogCleanupTests.cs','UpdateTests.cs' | ForEach-Object { Join-Path $PSScriptRoot $_ }
& "$framework\csc.exe" /nologo /reference:System.Xaml.dll /reference:System.Net.Http.dll /platform:x86 /target:exe "/out:$exe" @references @sources
if ($LASTEXITCODE) { throw 'Test compilation failed' }
Copy-Item -LiteralPath "$test\ThwargLauncher.exe.config" -Destination "$exe.config"
if ($LegacyFilter) {
    Copy-Item -LiteralPath $LegacyFilter -Destination "$test\Legacy.ThwargFilter.dll"
    # Point the original serializer's logger at the synthetic %APPDATA% directory.
    Copy-Item -LiteralPath "$test\ThwargFilter.dll.config" -Destination "$test\Legacy.ThwargFilter.dll.config"
}
Push-Location -LiteralPath $test
try {
    $env:THWARG_TEST_RELEASE = $ReleaseFolder
    & $exe
    if ($LASTEXITCODE) { throw "Regression tests failed in $test" }
} finally {
    $env:THWARG_TEST_RELEASE = $null
    Pop-Location
}
