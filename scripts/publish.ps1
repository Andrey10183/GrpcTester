#requires -Version 7.0
[CmdletBinding(DefaultParameterSetName = 'Selected')]
param(
    [Parameter(ParameterSetName = 'Selected', Position = 0)]
    [ValidateSet('win-x64', 'win-arm64', 'linux-x64', 'linux-arm64', 'osx-x64', 'osx-arm64')]
    [string[]] $Runtime,

    [Parameter(Mandatory, ParameterSetName = 'All')]
    [switch] $All
)

$ErrorActionPreference = 'Stop'
$dotnet = (Get-Command dotnet -CommandType Application).Source
$repo = Split-Path -Parent $PSScriptRoot
$project = Join-Path $repo 'GrpcTester.csproj'
$outputRoot = Join-Path $repo 'artifacts' 'publish'

if ($All) {
    $Runtime = @('win-x64', 'win-arm64', 'linux-x64', 'linux-arm64', 'osx-x64', 'osx-arm64')
}
elseif (!$Runtime) {
    $platform = if ($IsWindows) { 'win' } elseif ($IsLinux) { 'linux' } elseif ($IsMacOS) { 'osx' }
    $architecture = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant()
    if (!$platform -or $architecture -notin @('x64', 'arm64')) {
        throw 'Pass -Runtime to select a supported platform and architecture.'
    }
    $Runtime = @("$platform-$architecture")
}

$versionJson = & $dotnet msbuild $project -nologo -target:PrepareGrpcTesterVersion '-getProperty:VersionPrefix,_GrpcTesterResolvedBuildNumber'
if ($LASTEXITCODE -ne 0) { throw "Could not reserve a build number (exit code $LASTEXITCODE)." }
$version = ($versionJson | Out-String | ConvertFrom-Json).Properties
$releaseVersion = $version.VersionPrefix
$buildNumber = $version._GrpcTesterResolvedBuildNumber
Write-Host "Publishing gRPC Tester v${releaseVersion}+build.$buildNumber"

$bundleInfo = @"
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
    <key>CFBundleExecutable</key>
    <string>GrpcTester</string>
    <key>CFBundleIdentifier</key>
    <string>com.grpctester.desktop</string>
    <key>CFBundleName</key>
    <string>gRPC Tester</string>
    <key>CFBundleShortVersionString</key>
    <string>$releaseVersion</string>
    <key>CFBundleVersion</key>
    <string>$buildNumber</string>
    <key>CFBundlePackageType</key>
    <string>APPL</string>
</dict>
</plist>
"@

foreach ($rid in $Runtime) {
    $stage = Join-Path $outputRoot ('.publish-' + [Guid]::NewGuid().ToString('N'))
    $null = New-Item -ItemType Directory -Path $stage
    try {
        $publishArgs = @(
            'publish', $project, '--configuration', 'Release', '--runtime', $rid,
            '--self-contained', 'true', '--output', $stage,
            '-p:UseAppHost=true', '-p:PublishSingleFile=true',
            '-p:IncludeNativeLibrariesForSelfExtract=true', '-p:PublishTrimmed=false',
            '-p:DebugType=none', '-p:DebugSymbols=false', "-p:GrpcTesterBuildNumber=$buildNumber"
        )
        & $dotnet @publishArgs
        if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed for $rid (exit code $LASTEXITCODE)." }

        $executableName = if ($rid.StartsWith('win-')) { 'GrpcTester.exe' } else { 'GrpcTester' }
        $files = @(Get-ChildItem -LiteralPath $stage -Force)
        if ($files.Count -ne 1 -or $files[0].PSIsContainer -or $files[0].Name -ne $executableName) {
            throw "Expected a single $executableName for ${rid}. Found: $($files.Name -join ', ')."
        }

        $targetDirectory = Join-Path $outputRoot $rid
        if ($rid.StartsWith('osx-')) {
            $app = Join-Path $targetDirectory 'GrpcTester.app'
            $contents = Join-Path $app 'Contents'
            $targetDirectory = Join-Path $contents 'MacOS'
        }
        $null = New-Item -ItemType Directory -Path $targetDirectory -Force
        $target = Join-Path $targetDirectory $executableName
        Copy-Item -LiteralPath $files[0].FullName -Destination $target -Force
        if (!$IsWindows -and !$rid.StartsWith('win-')) {
            & chmod +x $target
            if ($LASTEXITCODE -ne 0) { throw "Could not make $target executable." }
        }
        if ($rid.StartsWith('osx-')) {
            Set-Content -LiteralPath (Join-Path $contents 'Info.plist') -Value $bundleInfo -Encoding utf8NoBOM
            Write-Host "Published $rid -> $app"
        }
        else {
            Write-Host "Published $rid -> $target"
        }
    }
    finally {
        $resolvedStage = (Resolve-Path -LiteralPath $stage).Path
        $resolvedRoot = (Resolve-Path -LiteralPath $outputRoot).Path
        if ((Split-Path -Parent $resolvedStage) -eq $resolvedRoot -and (Split-Path -Leaf $resolvedStage) -match '^\.publish-[a-f0-9]{32}$') {
            Remove-Item -LiteralPath $resolvedStage -Recurse -Force
        }
    }
}
