#requires -Version 7.3
param([Parameter(Mandatory)][string]$Destination, [switch]$ViewerSmoke)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (-not $IsWindows -or [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture -ne 'X64') {
    throw 'Build the CLI archive on Windows x64.'
}
$root = (New-Item -ItemType Directory -Path $Destination).FullName
$stage = (New-Item -ItemType Directory -Path (Join-Path $root 'stage')).FullName
$dist = (New-Item -ItemType Directory -Path (Join-Path $root 'dist')).FullName
$project = [xml](Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot '../src/SuirenSDK.RDP/SuirenSDK.RDP.csproj'))
$version = $project.Project.PropertyGroup.Version
$properties = @('-p:EnableSourceControlManagerQueries=false', '-p:DebugType=None', '-p:DebugSymbols=false')
Push-Location (Join-Path $PSScriptRoot '..')
try {
    $commit = git rev-parse HEAD
    $properties += "-p:RepositoryCommit=$commit"
    $extra = @()
    if ($ViewerSmoke) { $extra = @('--', '--viewer-smoke') }
    dotnet run --project tests/SuirenSDK.RDP.Tests -c Release @properties @extra
    dotnet pack src/SuirenSDK.RDP -c Release @properties --no-build -o $dist
    dotnet publish tools/SuirenSDK.RDP.Cli -c Release @properties "-p:Version=$version" --no-self-contained -o $stage

    Copy-Item -LiteralPath 'README.md','LICENSE' -Destination $stage
    $documents = @('CHANGELOG.md','docs/spec-v0.1.0.md','docs/spec-v5.0.0.md','docs/developer-v5.md',
        'docs/diagnostics-v5.md','docs/classic-repaint-v5.md','docs/release-5.0.0.md','docs/validation-5.0.md',
        'docs/clipboard-folders.md','docs/clipboard-limits.md','docs/release-5.1.0.md',
        'docs/release-5.1.0-beta.1.md','docs/release-5.1.0-beta.2.md',
        'samples/ClipboardFolders/ClipboardSelection.cs','samples/ClipboardFolders/ClipboardStorage.cs',
        'samples/ClipboardFolders/README.md','docs/validation-2.0.md','docs/validation-3.0.md','docs/validation-4.0.md','src/SuirenSDK.RDP/README.md')
    foreach ($path in $documents) {
        $target = Join-Path $stage $path
        $null = New-Item -ItemType Directory -Force -Path (Split-Path $target)
        Copy-Item -LiteralPath $path -Destination $target
    }

    $zip = Join-Path $dist "SuirenSDK-RDP-v$version-win-x64.zip"
    $package = Join-Path $dist "SuirenSDK.RDP.$version.nupkg"
    $expected = $documents + @('LICENSE','README.md',
        'SuirenSDK.RDP.dll','SuirenSDK.RDP.Cli.exe','SuirenSDK.RDP.Cli.dll',
        'SuirenSDK.RDP.Cli.deps.json','SuirenSDK.RDP.Cli.runtimeconfig.json')
    $names = Get-ChildItem $stage -Recurse -File | ForEach-Object {
        [IO.Path]::GetRelativePath($stage, $_.FullName).Replace('\','/')
    }
    if (Compare-Object $expected $names) { throw 'Unexpected CLI archive inputs.' }
    [IO.Compression.ZipFile]::CreateFromDirectory($stage, $zip)
    $unpacked = Join-Path $root 'unpacked'
    [IO.Compression.ZipFile]::ExtractToDirectory($zip, $unpacked)
    foreach ($name in $expected) {
        $copy = Join-Path $unpacked $name
        if ((Get-FileHash $copy).Hash -ne (Get-FileHash (Join-Path $stage $name)).Hash) { throw 'ZIP mismatch.' }
        if ($name -match '\.(exe|dll)$') {
            $bytes = [IO.File]::ReadAllBytes($copy)
            $text = [Text.Encoding]::UTF8.GetString($bytes) + [Text.Encoding]::Unicode.GetString($bytes)
            if ($text.Contains($PWD.Path) -or $text -match '[A-Za-z]:[\\/]Users[\\/]') { throw 'Build path in binary.' }
        }
    }
    $exe = Join-Path $unpacked 'SuirenSDK.RDP.Cli.exe'
    $pe = [IO.File]::ReadAllBytes($exe)
    if ([BitConverter]::ToUInt16($pe,[BitConverter]::ToInt32($pe,60)+4) -ne 0x8664) { throw 'Unexpected architecture.' }
    & $exe --help
    if ((& $exe --version) -cne "SuirenSDK.RDP $version") { throw 'Incorrect SDK version in ZIP.' }
    & $exe --self-test
    'PASS packaged CLI offline SDK check and version'
    dotnet tests/SuirenSDK.RDP.Tests/bin/Release/net10.0/SuirenSDK.RDP.Tests.dll --verify-cli $exe

    $feed = Join-Path $root 'package'
    [IO.Compression.ZipFile]::ExtractToDirectory($package, $feed)
    $binaries = @(Get-ChildItem $feed -Recurse -File -Include '*.dll','*.exe','*.pdb')
    if ($binaries.Count -ne 1 -or $binaries[0].Name -cne 'SuirenSDK.RDP.dll') { throw 'Unexpected NuGet binaries.' }
    $manifest = [xml](Get-Content -Raw -LiteralPath (Join-Path $feed 'SuirenSDK.RDP.nuspec'))
    $metadata = $manifest.package.metadata
    if ($metadata.id -cne 'SuirenSDK.RDP' -or $metadata.version -ne $version -or
        $metadata.license.InnerText -cne 'Apache-2.0' -or $metadata.license.type -cne 'expression' -or
        $metadata.repository.commit -ne $commit -or
        $metadata.repository.url -ne 'https://github.com/SUIREN-KazutoHashimoto/SuirenSDK-RDP') {
        throw 'Unexpected NuGet identity.'
    }

    # An isolated consumer must restore the exact package without a source project reference.
    $app = (New-Item -ItemType Directory -Path (Join-Path $root 'consumer')).FullName
    Copy-Item -Path 'tests/SuirenSDK.RDP.PackageTests/*.csproj','tests/SuirenSDK.RDP.PackageTests/Program.cs' -Destination $app
    dotnet restore $app --source $dist --packages (Join-Path $root 'cache') --no-http-cache -p:NuGetAudit=false
    dotnet run --project $app --no-restore -c Release
    $hash = (Get-FileHash 'tests/SuirenSDK.RDP.Tests/bin/Release/net10.0/SuirenSDK.RDP.dll').Hash
    foreach ($file in @("$unpacked/SuirenSDK.RDP.dll","$feed/lib/net10.0/SuirenSDK.RDP.dll",
                         "$app/bin/Release/net10.0/SuirenSDK.RDP.dll")) {
        if ((Get-FileHash $file).Hash -ne $hash) { throw 'SDK binary mismatch.' }
    }

    # Keep the UI reference in a separate project outside the source tree and package.
    $gui = (New-Item -ItemType Directory -Path (Join-Path $root 'gui')).FullName
    Copy-Item -Path 'tests/SuirenSDK.RDP.PackageTests/*.csproj','tests/SuirenSDK.RDP.PackageTests/WinForms.cs' -Destination $gui
    dotnet restore $gui --source $dist --packages (Join-Path $root 'gui-cache') --no-http-cache -p:NuGetAudit=false -p:GuiSmoke=true
    dotnet build $gui --no-restore -c Release -p:GuiSmoke=true
    $guiOutput = Join-Path $gui 'bin/Release/net10.0-windows'
    if ((Get-FileHash "$guiOutput/SuirenSDK.RDP.dll").Hash -ne $hash) { throw 'GUI SDK mismatch.' }
    dotnet "$guiOutput/SuirenSDK.RDP.PackageTests.dll"

    # Build the original consumers with their original SDK before substituting the candidate binary.
    $baselines = [ordered]@{
        '1.8.0' = 'a5e05b21ce31f05e87b6b49c0742c3c9803463693149f70f7ed906db14f54d23'
        '3.20.0' = 'afe3c6ae7dd93e614f9f4554263705c9269d734480e062a0f889471e58499c46'
        '3.0.0' = 'a8b99bfb5ed7f83da266eb0775b113bc79ceb54e2e807e73c73e4db7a6b65ec2'
        '2.8.0' = '1de3d2a1abc36190edc26d9a8e1e11781fef06df0cb0fbbe6730ceb2592f112b'
    }
    if ($version -cin @('5.0.0-beta.1', '5.0.0-beta.2', '5.0.0-beta.3', '5.0.0-beta.4', '5.0.0-beta.5', '5.0.0-beta.6', '5.0.0-beta.7', '5.0.0-beta.8', '5.0.0', '5.1.0-beta.1', '5.1.0-beta.2', '5.1.0')) {
        $baselines['4.0.1'] = '0fde279dd4fe67e2ca67a989df2b33626f4b7e85ae19e89aa6cdeb5f69d6ec18'
    }
    if ($version -cin @('5.0.0-beta.2', '5.0.0-beta.3', '5.0.0-beta.4', '5.0.0-beta.5', '5.0.0-beta.6', '5.0.0-beta.7', '5.0.0-beta.8', '5.0.0', '5.1.0-beta.1', '5.1.0-beta.2', '5.1.0')) {
        $baselines['5.0.0-beta.1'] = 'c63fe30338a4699f3e9f574c1d5e2c804a2c4bbdcf35cd48f832ab84e61485e7'
    }
    if ($version -cin @('5.0.0-beta.3', '5.0.0-beta.4', '5.0.0-beta.5', '5.0.0-beta.6', '5.0.0-beta.7', '5.0.0-beta.8', '5.0.0', '5.1.0-beta.1', '5.1.0-beta.2', '5.1.0')) {
        $baselines['5.0.0-beta.2'] = 'acedad2f0e7700da22cc467e15d06b5fe9f936e5885e1d01c93e9f801660eb70'
    }
    if ($version -cin @('5.0.0-beta.4', '5.0.0-beta.5', '5.0.0-beta.6', '5.0.0-beta.7', '5.0.0-beta.8', '5.0.0', '5.1.0-beta.1', '5.1.0-beta.2', '5.1.0')) {
        $baselines['5.0.0-beta.3'] = '425460deb7e8a81bcfbd4b433dae2a447feadfd870a81ca920d64dbffeb7e3ed'
    }
    if ($version -cin @('5.0.0-beta.5', '5.0.0-beta.6', '5.0.0-beta.7', '5.0.0-beta.8', '5.0.0', '5.1.0-beta.1', '5.1.0-beta.2', '5.1.0')) {
        $baselines['5.0.0-beta.4'] = '5977338c72bdf640434796a712c383dc1181b90caa909c1ffd99575723961a1f'
    }
    if ($version -cin @('5.0.0-beta.6', '5.0.0-beta.7', '5.0.0-beta.8', '5.0.0', '5.1.0-beta.1', '5.1.0-beta.2', '5.1.0')) {
        $baselines['5.0.0-beta.5'] = 'be7cdeb43b3842779c8982ce3177846a80b1eed1830a43d44318ddf8ac3f309d'
    }
    if ($version -cin @('5.0.0-beta.7', '5.0.0-beta.8', '5.0.0', '5.1.0-beta.1', '5.1.0-beta.2', '5.1.0')) {
        $baselines['5.0.0-beta.6'] = '193168f66a8cb76acd6824374b23c3f883069d1deb431b650e772a96cfe15cdf'
    }
    if ($version -cin @('5.0.0-beta.8', '5.0.0', '5.1.0-beta.1', '5.1.0-beta.2', '5.1.0')) {
        $baselines['5.0.0-beta.7'] = '967b235055c8ad1e67cf6197f6391de811c11a51cacd8e79910abc3a2ecc006f'
    }
    if ($version -cin @('5.0.0', '5.1.0-beta.1', '5.1.0-beta.2', '5.1.0')) {
        $baselines['5.0.0-beta.8'] = 'ef6878cd869a7cca339d7dcd5fa35c80d162c079e1c41e814b89e96323c0c00c'
    }
    if ($version -cin @('5.1.0-beta.1', '5.1.0-beta.2', '5.1.0')) {
        $baselines['5.0.0'] = 'ddd48c2a54bb82a534cca2fd4181e32f851da73dea3c60a714add60222f3babd'
    }
    if ($version -cin @('5.1.0-beta.2', '5.1.0')) {
        $baselines['5.1.0-beta.1'] = '4f8de6406bef8bd846ed8c6ad919315e8d590c3d253ed1781cead80b2e3cb39b'
    }
    if ($version -ceq '5.1.0') {
        $baselines['5.1.0-beta.2'] = '66ce360affe725d27e42daf6de1e4a6081b95c111af07da6c4bfcd2c6e1cd8a0'
    }
    foreach ($baseline in $baselines.Keys) {
        $legacy = (New-Item -ItemType Directory -Path (Join-Path $root "legacy-$baseline")).FullName
        $revision = $baselines[$baseline]
        git merge-base --is-ancestor $revision HEAD
        foreach ($file in 'Program.cs','SuirenSDK.RDP.PackageTests.csproj') {
            git show "$($revision):tests/SuirenSDK.RDP.PackageTests/$file" | Set-Content -LiteralPath (Join-Path $legacy $file) -Encoding utf8NoBOM
        }
        $oldCache = Join-Path $root "legacy-cache-$baseline"
        dotnet restore $legacy --source https://api.nuget.org/v3/index.json --packages $oldCache --no-http-cache -p:NuGetAudit=false
        dotnet build $legacy -c Release --no-restore
        $bin = Join-Path $legacy 'bin/Release/net10.0'
        $dll = Join-Path $bin 'SuirenSDK.RDP.dll'
        $consumer = Join-Path $bin 'SuirenSDK.RDP.PackageTests.dll'
        $old = Get-FileHash "$oldCache/suirensdk.rdp/$baseline/lib/net10.0/SuirenSDK.RDP.dll"
        if ((Get-FileHash $dll).Hash -ne $old.Hash -or $old.Hash -eq $hash) { throw 'Unexpected baseline SDK.' }
        $original = (Get-FileHash $consumer).Hash
        dotnet $consumer
        $replacement = Join-Path $root "substitution-$baseline"
        Copy-Item -LiteralPath $bin -Destination $replacement -Recurse
        Copy-Item -LiteralPath "$feed/lib/net10.0/SuirenSDK.RDP.dll" -Destination "$replacement/SuirenSDK.RDP.dll" -Force
        if ((Get-FileHash "$replacement/SuirenSDK.RDP.dll").Hash -ne $hash -or
            (Get-FileHash "$replacement/SuirenSDK.RDP.PackageTests.dll").Hash -ne $original) {
            throw 'Unexpected binary substitution.'
        }
        dotnet "$replacement/SuirenSDK.RDP.PackageTests.dll"
        "PASS $baseline consumer with the candidate SDK and no recompile"
    }

    # Isolate the apphost build to avoid an incremental build reusing the x64 executable.
    $armBuild = Join-Path $root 'arm-build'
    $armStage = Join-Path $root 'arm-stage'
    $armOutput = Join-Path $root 'arm-output'
    dotnet publish tools/SuirenSDK.RDP.Cli -c Release @properties "-p:Version=$version" --no-self-contained --artifacts-path $armBuild -p:DefaultAppHostRuntimeIdentifier=win-arm64 -p:UseAppHost=true -o $armOutput
    Copy-Item -LiteralPath $stage -Destination $armStage -Recurse
    $entry = 'SuirenSDK.RDP.Cli.exe'
    Copy-Item -LiteralPath (Join-Path $armOutput $entry) -Destination (Join-Path $armStage $entry) -Force
    $armZip = Join-Path $dist "SuirenSDK-RDP-v$version-win-arm64.zip"
    [IO.Compression.ZipFile]::CreateFromDirectory($armStage, $armZip)
    $armCheck = Join-Path $root 'arm-check'
    [IO.Compression.ZipFile]::ExtractToDirectory($armZip, $armCheck)
    $armNames = Get-ChildItem $armCheck -Recurse -File | ForEach-Object {
        [IO.Path]::GetRelativePath($armCheck, $_.FullName).Replace('\','/')
    }
    if (Compare-Object $expected $armNames) { throw 'Unexpected ARM64 archive contents.' }
    foreach ($name in $expected) {
        $source = if ($name -eq $entry) { $armOutput } else { $stage }
        if ((Get-FileHash (Join-Path $source $name)).Hash -ne (Get-FileHash (Join-Path $armCheck $name)).Hash) {
            throw 'ARM64 archive mismatch.'
        }
    }
    $hostBytes = [IO.File]::ReadAllBytes((Join-Path $armCheck $entry))
    if ([BitConverter]::ToUInt16($hostBytes,[BitConverter]::ToInt32($hostBytes,60)+4) -ne 0xaa64) { throw 'Unexpected ARM64 architecture.' }
    $hostText = [Text.Encoding]::UTF8.GetString($hostBytes)
    if (!$hostText.Contains('SuirenSDK.RDP.Cli.dll') -or $hostText.Contains($PWD.Path) -or $hostText -match '[A-Za-z]:[\\/]Users[\\/]') {
        throw 'Unexpected ARM64 apphost binding.'
    }
    dotnet (Join-Path $armCheck 'SuirenSDK.RDP.Cli.dll') --self-test
    'PASS ARM64 apphost architecture, identical managed files and offline check on x64'

    $checksums = foreach ($file in $zip,$armZip,$package) {
        (Get-FileHash $file).Hash.ToLowerInvariant() + '  ' + [IO.Path]::GetFileName($file)
    }
    $checksums | Set-Content -LiteralPath (Join-Path $dist 'SHA256SUMS.txt') -Encoding ascii
    $checksums
    'PASS identical SDK in tests, ZIP, NuGet and isolated consumer'
}
finally { Pop-Location }
