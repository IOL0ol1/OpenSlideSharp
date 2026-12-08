#requires -Version 5.1
<#
Packs OpenSlideSharp, OpenSlideSharp.SkiaSharp, OpenSlideSharp.runtime, OpenSlideSharp.AspNetCore and the
OpenSlideSharp.Tool .NET tool into artifacts/smoke-feed and proves the nupkgs work for real consumers (net10.0,
an ASP.NET Core app, net48 x64 and AnyCPU, no-runtime, the installed tool, the desktop viewer published
self-contained as one executable with its licenses for this machine's RID, and a Visual Studio C++ project), plus
the 32-bit build warning.

Packing first checks, with eng/Get-OpenSlide.ps1 -Platform all -Verify, that artifacts/native holds exactly the
binaries and notices eng/openslide.json pins. Every restore of an OpenSlideSharp package (the tool pack, the smoke
builds, the tool install, the viewer) takes it from artifacts/smoke-feed only, never from nuget.org, and is checked to
have got the feed's nupkg.

-SkipPack reuses the nupkgs already in artifacts/smoke-feed (CI downloads them
there) instead of packing; everything else, including the nupkg content
assertions, still runs. net48 and the C++ stage only run on Windows.

-PackOnly packs and checks the nupkg contents, as the release does, and runs no
smoke test: the five nupkgs are left in artifacts/smoke-feed.

-OpenSlideUpstreamVersion is passed to every pack (see Directory.Build.props),
and every OpenSlideSharp assembly in the nupkgs must then have the
InformationalVersion <Version>+openslide.<OpenSlideUpstreamVersion>.
#>
[CmdletBinding()]
param(
    [string]$Version = "0.0.0-smoke.$([DateTime]::UtcNow.ToString('yyyyMMddHHmmss'))",
    [switch]$SkipPack,
    [switch]$PackOnly,
    [string]$OpenSlideUpstreamVersion
)

$ErrorActionPreference = 'Stop'
if ($SkipPack -and $PackOnly) { throw '-SkipPack and -PackOnly cannot be used together.' }
Add-Type -AssemblyName System.IO.Compression.FileSystem
Import-Module (Join-Path $PSScriptRoot 'LocalFeed.psm1') -Force
Import-Module (Join-Path $PSScriptRoot 'NuGetVersion.psm1') -Force

# $IsWindows exists from PowerShell 6.0 on; Windows PowerShell (Desktop edition) is always Windows, whatever variables
# a module in the session may have defined.
$onWindows = if ($PSVersionTable.PSEdition -eq 'Desktop') { $true } else { [bool]$IsWindows }

$root = Split-Path -Parent $PSScriptRoot
$artifacts = Join-Path $root 'artifacts'
$feed = Join-Path $artifacts 'smoke-feed'
$smokeProj = Join-Path $root 'test/PackageSmoke'
$packages = Join-Path $artifacts 'smoke-packages'
$fixture = Join-Path $root 'test/OpenSlideSharp.Tests/Fixtures/small.svs'

function Invoke-Native {
    param([string]$Exe, [string[]]$Arguments)
    & $Exe @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$Exe $($Arguments -join ' ') failed with exit code $LASTEXITCODE" }
}

# Start clean: no stale feeds, caches or outputs. With -SkipPack the feed is the input, so keep it.
# Per item: a bare pipeline into Remove-Item fails on 5.1 when there is nothing to remove.
Get-ChildItem $artifacts -Filter 'smoke*' -ErrorAction SilentlyContinue |
    Where-Object { -not ($SkipPack -and $_.Name -eq 'smoke-feed') } |
    ForEach-Object { Remove-Item $_.FullName -Recurse -Force }
New-Item -ItemType Directory -Force $feed | Out-Null

# 1. Pack all packages (or, with -SkipPack, require them to be in the feed already).
if ($SkipPack) {
    foreach ($id in 'OpenSlideSharp', 'OpenSlideSharp.SkiaSharp', 'OpenSlideSharp.runtime', 'OpenSlideSharp.AspNetCore', 'OpenSlideSharp.Tool') {
        $nupkg = Join-Path $feed "$id.$Version.nupkg"
        if (-not (Test-Path $nupkg)) { throw "-SkipPack: '$nupkg' not found; put the nupkgs for version $Version into $feed first" }
    }
}
else {
    # Pack only what eng/openslide.json pins: every platform's binaries, licenses and openslide-bin.json.
    & (Join-Path $PSScriptRoot 'Get-OpenSlide.ps1') -Platform all -Verify

    $versionProps = @("-p:Version=$Version")
    if ($OpenSlideUpstreamVersion) { $versionProps += "-p:OpenSlideUpstreamVersion=$OpenSlideUpstreamVersion" }
    foreach ($proj in 'src/OpenSlideSharp/OpenSlideSharp.csproj', 'src/OpenSlideSharp.SkiaSharp/OpenSlideSharp.SkiaSharp.csproj', 'src/OpenSlideSharp.runtime/OpenSlideSharp.runtime.csproj', 'src/OpenSlideSharp.AspNetCore/OpenSlideSharp.AspNetCore.csproj') {
        Invoke-Native dotnet (@('pack', (Join-Path $root $proj), '-c', 'Release', '-o', $feed) + $versionProps)
    }

    # The tool carries the native library of every RID through OpenSlideSharp.runtime, restored from the feed just
    # packed, and from nowhere else (see eng/LocalFeed.psm1). It restores into the isolated cache, so smoke versions
    # never reach the user's NuGet cache, and builds into its own artifacts folder, so the regular build output keeps
    # its own restore.
    $env:NUGET_PACKAGES = $packages
    $toolArtifacts = Join-Path $artifacts 'smoke/pack-tool'
    $nugetConfig = New-LocalFeedConfig -Feed $feed -Path (Join-Path $toolArtifacts 'NuGet.config')
    Invoke-Native dotnet (@('pack', (Join-Path $root 'src/OpenSlideSharp.Tool/OpenSlideSharp.Tool.csproj'), '-c', 'Release', '-o', $feed) +
        $versionProps + @('-p:UseOpenSlideRuntimePackage=true', "-p:RestoreConfigFile=$nugetConfig", '--artifacts-path', $toolArtifacts))
    Assert-RestoredFromFeed -AssetsFile (Join-Path $toolArtifacts 'obj/OpenSlideSharp.Tool/project.assets.json') -Feed $feed -Require 'OpenSlideSharp.runtime'
}

# 2. Assert nupkg contents.
function Get-NupkgEntries([string]$Path) {
    $zip = [IO.Compression.ZipFile]::OpenRead($Path)
    try { return @($zip.Entries | ForEach-Object { [Uri]::UnescapeDataString($_.FullName) }) }
    finally { $zip.Dispose() }
}

function Get-NupkgText([string]$Path, [string]$Name) {
    $zip = [IO.Compression.ZipFile]::OpenRead($Path)
    try {
        $e = $zip.GetEntry($Name)
        if (-not $e) { throw "$Path has no '$Name'" }
        $sr = New-Object IO.StreamReader($e.Open())
        try { return $sr.ReadToEnd() } finally { $sr.Dispose() }
    }
    finally { $zip.Dispose() }
}

# The openslide-bin build the packages carry, and its archives (asset keys), each with its own licenses/<key>/.
$manifest = Get-Content (Join-Path $root 'eng/openslide.json') -Raw | ConvertFrom-Json
$binKeys = @($manifest.assets.PSObject.Properties.Name)

$runtimeNupkg = Join-Path $feed "OpenSlideSharp.runtime.$Version.nupkg"
$entries = Get-NupkgEntries $runtimeNupkg
$entries | ForEach-Object { "  runtime: $_" }
$required = @(
    'runtimes/win-x64/native/libopenslide-1.dll',
    'runtimes/linux-x64/native/libopenslide-1.so',
    'runtimes/linux-arm64/native/libopenslide-1.so',
    'runtimes/osx-arm64/native/libopenslide-1.dylib',
    'runtimes/osx-x64/native/libopenslide-1.dylib',
    'build/net462/OpenSlideSharp.runtime.targets',
    'build/native/OpenSlideSharp.runtime.targets',
    'build/native/include/openslide/openslide.h',
    'build/native/include/openslide/openslide-features.h',
    'build/native/lib/x64/libopenslide.lib',
    'lib/netstandard2.0/_._',
    'buildTransitive/net462/OpenSlideSharp.runtime.targets',
    'LICENSE.txt', 'openslide-bin.json', 'README.md', 'openslide_logo.png'
)
# Each archive's notices: licenses/<key>/ with VERSIONS.md and openslide-bin's licenses/<project>/<file> layout.
foreach ($key in $binKeys) { $required += "licenses/$key/VERSIONS.md", "licenses/$key/OpenSlide/COPYING.LESSER" }
foreach ($r in $required) {
    if ($entries -notcontains $r) { throw "runtime nupkg is missing '$r'" }
}
$licenseRoots = @($entries | Where-Object { $_ -like 'licenses/*' } | ForEach-Object { ($_ -split '/')[1] } | Sort-Object -Unique)
if (($licenseRoots -join ', ') -cne (($binKeys | Sort-Object) -join ', ')) {
    throw "runtime nupkg has licenses/{$($licenseRoots -join ', ')}, expected one folder per openslide-bin archive: $(($binKeys | Sort-Object) -join ', ')"
}
if ($entries | Where-Object { $_ -match '^licenses/[^/]+/([^/]+)/\1/' }) { throw 'runtime nupkg has doubled directories under licenses/<platform>/' }
# The old layout's single VERSIONS.md and versions.json, of whichever archive was extracted last, are gone.
foreach ($stale in 'VERSIONS.md', 'versions.json') {
    if ($entries -contains $stale) { throw "runtime nupkg still has '$stale' at its root" }
}
# openslide-bin.json describes exactly the build in eng/openslide.json, with its source tarball.
$binJson = Get-NupkgText $runtimeNupkg 'openslide-bin.json' | ConvertFrom-Json
$binFields = @($binJson.PSObject.Properties.Name)
if (($binFields -join ', ') -cne 'channel, binVersion, openslideVersion, openslideCommit, date, source') { throw "runtime openslide-bin.json has the fields '$($binFields -join ', ')'" }
foreach ($f in 'channel', 'binVersion', 'openslideVersion', 'openslideCommit', 'date') {
    if ("$($binJson.$f)" -cne "$($manifest.$f)") { throw "runtime openslide-bin.json: $f is '$($binJson.$f)', eng/openslide.json has '$($manifest.$f)'" }
}
if ("$($binJson.source.url)" -cne "$($manifest.source.url)" -or "$($binJson.source.sha256)" -cne "$($manifest.source.sha256)") {
    throw "runtime openslide-bin.json: source is '$($binJson.source.url)' ($($binJson.source.sha256)), eng/openslide.json has '$($manifest.source.url)' ($($manifest.source.sha256))"
}
if ($entries | Where-Object { $_ -match '\.debug$' }) { throw "runtime nupkg contains .debug files" }
if ($entries | Where-Object { $_ -match '\.dSYM(/|$)' }) { throw "runtime nupkg contains .dSYM entries" }
if ($entries | Where-Object { $_ -match '(^|/)slidetool' }) { throw "runtime nupkg contains slidetool" }
if ($entries | Where-Object { $_ -like 'lib/*.dll' -or $_ -like 'lib/*/*.dll' }) { throw "runtime nupkg contains lib/**/*.dll" }

function Get-NuspecXml([string]$Path) {
    $zip = [IO.Compression.ZipFile]::OpenRead($Path)
    try {
        $e = $zip.Entries | Where-Object { $_.FullName -like '*.nuspec' } | Select-Object -First 1
        $sr = New-Object IO.StreamReader($e.Open())
        try { return [xml]$sr.ReadToEnd() } finally { $sr.Dispose() }
    }
    finally { $zip.Dispose() }
}

$rtMeta = (Get-NuspecXml $runtimeNupkg).package.metadata
$rtDeps = @($rtMeta.dependencies.group | Where-Object { $_ -and $_.HasChildNodes })
if ($rtMeta.dependencies -and ($rtMeta.dependencies.dependency -or $rtDeps.Count -gt 0)) { throw "runtime nuspec declares dependencies" }
if ($rtMeta.license.type -ne 'file' -or $rtMeta.license.InnerText -ne 'LICENSE.txt') {
    throw "runtime nuspec license is '$($rtMeta.license.InnerText)' ($($rtMeta.license.type)), expected <license type=`"file`">LICENSE.txt</license>"
}
if (($rtMeta.tags -split '\s+') -notcontains 'native') { throw "runtime nuspec tags lack 'native': $($rtMeta.tags)" }

# Asserts a nuspec's dependency groups exactly: the same target frameworks as $Expected's keys, and in each group the
# same package ids as that key's table, with those minimum versions.
function Assert-DependencyGroups([string]$Name, $Meta, [hashtable]$Expected) {
    $groups = @($Meta.dependencies.group | Where-Object { $_ })
    $tfms = ($groups | ForEach-Object { $_.targetFramework } | Sort-Object) -join ', '
    $wantTfms = ($Expected.Keys | Sort-Object) -join ', '
    if ($tfms -cne $wantTfms) { throw "$Name nuspec has dependency groups for '$tfms', expected exactly '$wantTfms'" }
    foreach ($g in $groups) {
        $want = $Expected[$g.targetFramework]
        $deps = @{}
        foreach ($d in @($g.dependency | Where-Object { $_ })) { $deps[$d.id] = $d.version }
        $ids = ($deps.Keys | Sort-Object) -join ', '
        $wantIds = ($want.Keys | Sort-Object) -join ', '
        if ($ids -cne $wantIds) { throw "$Name nuspec group '$($g.targetFramework)' depends on '$ids', expected exactly '$wantIds'" }
        foreach ($id in $want.Keys) {
            # NuGet writes a minimum version as '[x, )' or 'x' depending on the packer; accept both.
            if ($deps[$id] -notmatch ('^\[?' + [regex]::Escape($want[$id]) + '(, \))?\]?$')) {
                throw "$Name nuspec group '$($g.targetFramework)': $id version is '$($deps[$id])', expected $($want[$id])"
            }
        }
    }
}

# The versions the packages were built against, from central package management.
$central = @{}
foreach ($pv in ([xml](Get-Content (Join-Path $root 'Directory.Packages.props') -Raw)).SelectNodes('//PackageVersion')) { $central[$pv.Include] = $pv.Version }

# The core and Skia packages never depend on the runtime package: the native library is the app's choice.
$coreMeta = (Get-NuspecXml (Join-Path $feed "OpenSlideSharp.$Version.nupkg")).package.metadata
Assert-DependencyGroups 'core' $coreMeta @{
    'net10.0'         = @{}
    '.NETStandard2.0' = @{ 'System.Memory' = $central['System.Memory']; 'System.Text.Json' = $central['System.Text.Json'] }
    '.NETStandard2.1' = @{ 'System.Text.Json' = $central['System.Text.Json'] }
}

$skiaMeta = (Get-NuspecXml (Join-Path $feed "OpenSlideSharp.SkiaSharp.$Version.nupkg")).package.metadata
if ($skiaMeta.license.InnerText -ne 'MIT') { throw "Skia nuspec license is '$($skiaMeta.license.InnerText)', expected MIT" }
$skiaDeps = @{
    'OpenSlideSharp'                              = $Version
    'SkiaSharp'                                   = $central['SkiaSharp']
    'SkiaSharp.NativeAssets.Linux.NoDependencies' = $central['SkiaSharp.NativeAssets.Linux.NoDependencies']
}
Assert-DependencyGroups 'Skia' $skiaMeta @{ 'net10.0' = $skiaDeps; '.NETStandard2.0' = $skiaDeps; '.NETStandard2.1' = $skiaDeps }

# OpenSlideSharp.AspNetCore: net10.0 only, on the core and Skia packages of the same version and the ASP.NET Core
# shared framework. The native library is the app's choice, so no runtime package.
$aspMeta = (Get-NuspecXml (Join-Path $feed "OpenSlideSharp.AspNetCore.$Version.nupkg")).package.metadata
Assert-DependencyGroups 'AspNetCore' $aspMeta @{ 'net10.0' = @{ 'OpenSlideSharp' = $Version; 'OpenSlideSharp.SkiaSharp' = $Version } }
if ($aspMeta.SelectNodes("//*[local-name()='frameworkReference'][@name='Microsoft.AspNetCore.App']").Count -ne 1) {
    throw 'AspNetCore nuspec lacks frameworkReference Microsoft.AspNetCore.App'
}

# OpenSlideSharp.Tool: a .NET tool with the OpenSlide and SkiaSharp native libraries of every supported platform.
$toolNupkg = Join-Path $feed "OpenSlideSharp.Tool.$Version.nupkg"
$toolTypes = @((Get-NuspecXml $toolNupkg).package.metadata.packageTypes.packageType | ForEach-Object { $_.name })
if ($toolTypes -notcontains 'DotnetTool') { throw "tool nuspec package types are '$($toolTypes -join ', ')', expected DotnetTool" }
$toolEntries = Get-NupkgEntries $toolNupkg
$toolNative = 'tools/net10.0/any/runtimes'
$toolEntries | Where-Object { $_ -like "$toolNative/*" } | ForEach-Object { "  tool: $_" }
$toolRequired = @(
    'tools/net10.0/any/DotnetToolSettings.xml',
    "$toolNative/win-x64/native/libopenslide-1.dll",
    "$toolNative/linux-x64/native/libopenslide-1.so",
    "$toolNative/linux-arm64/native/libopenslide-1.so",
    "$toolNative/osx-arm64/native/libopenslide-1.dylib",
    "$toolNative/osx-x64/native/libopenslide-1.dylib",
    "$toolNative/win-x64/native/libSkiaSharp.dll",
    "$toolNative/linux-x64/native/libSkiaSharp.so",
    "$toolNative/linux-arm64/native/libSkiaSharp.so",
    "$toolNative/osx/native/libSkiaSharp.dylib"
)
foreach ($r in $toolRequired) {
    if ($toolEntries -notcontains $r) { throw "tool nupkg is missing '$r'" }
}
if ($toolEntries | Where-Object { $_ -like "$toolNative/*.pdb" }) { throw 'tool nupkg contains native .pdb files' }

# Only the RIDs OpenSlide ships (plus SkiaSharp's universal "osx"): SkiaSharp's other RIDs could never run.
$toolRids = @($toolEntries | Where-Object { $_ -like "$toolNative/*" } | ForEach-Object { ($_.Substring($toolNative.Length + 1) -split '/')[0] } | Sort-Object -Unique)
$extraRids = @($toolRids | Where-Object { $_ -notin 'win-x64', 'linux-x64', 'linux-arm64', 'osx', 'osx-x64', 'osx-arm64' })
if ($extraRids.Count -gt 0) { throw "tool nupkg has native assets for unsupported RIDs: $($extraRids -join ', ')" }

# The tool redistributes LGPL-2.1 OpenSlide (with openslide-bin's statically linked libraries), SkiaSharp and Skia,
# System.CommandLine and the OpenSeadragon viewer files: their licenses must travel with it, and its LICENSE.txt must
# state them.
$toolEntries | Where-Object { $_ -like 'licenses/*' } | ForEach-Object { "  tool: $_" }
foreach ($r in @('LICENSE.txt', 'licenses/openslide-bin/openslide-bin.json') + @($binKeys | ForEach-Object { "licenses/openslide-bin/$_/VERSIONS.md", "licenses/openslide-bin/$_/OpenSlide/COPYING.LESSER" })) {
    if ($toolEntries -notcontains $r) { throw "tool nupkg is missing '$r'" }
}
# Exactly the runtime package's licenses/<platform>/ trees, under licenses/openslide-bin/.
$openslideBinLicenses = @($toolEntries | Where-Object { $_ -like 'licenses/openslide-bin/*/*' } | ForEach-Object { $_.Substring('licenses/openslide-bin/'.Length) } | Sort-Object)
$runtimeLicenses = @($entries | Where-Object { $_ -like 'licenses/*/*' } | ForEach-Object { $_.Substring('licenses/'.Length) } | Sort-Object)
if (($openslideBinLicenses -join "`n") -cne ($runtimeLicenses -join "`n")) {
    throw "tool nupkg has $($openslideBinLicenses.Count) files under licenses/openslide-bin/<platform>/, not the runtime nupkg's $($runtimeLicenses.Count) under licenses/<platform>/"
}
foreach ($r in 'licenses/viewer/LICENSE.openseadragon', 'licenses/viewer/LICENSE.openseadragon-scalebar', 'licenses/skiasharp/LICENSE.txt', 'licenses/skiasharp/THIRD-PARTY-NOTICES.txt') {
    if ($toolEntries -notcontains $r) { throw "tool nupkg is missing '$r'" }
}
$toolMeta = (Get-NuspecXml $toolNupkg).package.metadata
if ($toolMeta.license.type -ne 'file' -or $toolMeta.license.InnerText -ne 'LICENSE.txt') {
    throw "tool nuspec license is '$($toolMeta.license.InnerText)' ($($toolMeta.license.type)), expected <license type=`"file`">LICENSE.txt</license>"
}
if ($toolMeta.description -notmatch 'openslide-bin source tarball') { throw "tool nuspec description does not name the OpenSlide source: $($toolMeta.description)" }
# Both license files point to the OpenSlide source: the tarball openslide-bin.json names, and its copy on the
# OpenSlideSharp GitHub release (nightly openslide-bin builds are removed after a while).
foreach ($license in @(@{ Name = 'runtime'; Text = Get-NupkgText $runtimeNupkg 'LICENSE.txt' }, @{ Name = 'tool'; Text = Get-NupkgText $toolNupkg 'LICENSE.txt' })) {
    foreach ($phrase in 'source.sha256', 'openslide-bin-<binVersion>.tar.gz', 'https://github.com/IOL0ol1/OpenSlideSharp/releases') {
        if (-not $license.Text.Contains($phrase)) { throw "$($license.Name) LICENSE.txt does not mention '$phrase'" }
    }
}
foreach ($phrase in 'LGPL-2.1-only', 'licenses/openslide-bin/<platform>/OpenSlide/COPYING.LESSER', 'licenses/skiasharp/', 'licenses/viewer/', 'System.CommandLine') {
    if (-not (Get-NupkgText $toolNupkg 'LICENSE.txt').Contains($phrase)) { throw "tool LICENSE.txt does not mention '$phrase'" }
}
$toolSize = (Get-Item $toolNupkg).Length
Write-Host ("tool nupkg size: {0:N1} MB ({1} bytes)" -f ($toolSize / 1MB), $toolSize)

# With -OpenSlideUpstreamVersion every OpenSlideSharp assembly in the packages names the OpenSlide it was released with.
if ($OpenSlideUpstreamVersion) {
    $wantInfo = "$Version+openslide.$OpenSlideUpstreamVersion"
    $infoDir = Join-Path $artifacts 'smoke/informational-version'
    New-Item -ItemType Directory -Force $infoDir | Out-Null
    foreach ($id in 'OpenSlideSharp', 'OpenSlideSharp.SkiaSharp', 'OpenSlideSharp.AspNetCore', 'OpenSlideSharp.Tool') {
        $zip = [IO.Compression.ZipFile]::OpenRead((Join-Path $feed "$id.$Version.nupkg"))
        try {
            $dlls = @($zip.Entries | Where-Object { $_.FullName -match '(^|/)OpenSlideSharp[^/]*\.dll$' })
            if ($dlls.Count -eq 0) { throw "$id nupkg has no OpenSlideSharp assembly" }
            foreach ($dll in $dlls) {
                $file = Join-Path $infoDir "$([Guid]::NewGuid().ToString('N')).dll"
                [IO.Compression.ZipFileExtensions]::ExtractToFile($dll, $file)
                # ProductVersion is the InformationalVersion (from the version resource on Windows, the metadata elsewhere).
                $info = [Diagnostics.FileVersionInfo]::GetVersionInfo($file).ProductVersion
                if ($info -cne $wantInfo) { throw "$id nupkg: $($dll.FullName) has InformationalVersion '$info', expected '$wantInfo'" }
            }
            Write-Host "$id nupkg: $($dlls.Count) assemblies with InformationalVersion $wantInfo"
        }
        finally { $zip.Dispose() }
    }
}

if ($PackOnly) {
    Write-Host "Packed and checked the packages in $feed (-PackOnly: no smoke tests)."
    exit 0
}

# 3. Consume the packages from an isolated global cache.
$env:NUGET_PACKAGES = $packages

# Builds the smoke project; returns the output folder and the captured build log. Its NuGet.config maps OpenSlideSharp*
# to the feed only; the packages it restored must be the feed's.
function Build-Smoke {
    param([string]$Name, [string]$Tfm, [string[]]$Extra)
    $out = Join-Path $artifacts "smoke/$Name"
    $result = Invoke-CapturedCommand 'dotnet' (@('build', $smokeProj, '-c', 'Release', '-f', $Tfm, '--artifacts-path', $out, "-p:OpenSlideSharpVersion=$Version") + $Extra)
    $log = $result.Output
    Write-Host $log
    if ($result.ExitCode -ne 0) { throw "[$Name] dotnet build failed with exit code $($result.ExitCode)" }
    Assert-RestoredFromFeed -AssetsFile (Join-Path $out 'obj/PackageSmoke/project.assets.json') -Feed $feed -Require 'OpenSlideSharp'
    return [pscustomobject]@{ Bin = (Join-Path $out "bin/PackageSmoke/release_$Tfm"); Log = $log }
}

# Reads the target architecture a managed assembly was compiled for: x64, x86, anycpu or anycpu32bitpreferred.
# System.Reflection.Metadata (PEReader) is .NET Core only, so the PE headers are read directly.
function Get-AssemblyArch([string]$Path) {
    $bytes = [IO.File]::ReadAllBytes($Path)
    if ($bytes.Length -lt 0x40 -or [BitConverter]::ToUInt16($bytes, 0) -ne 0x5A4D) { throw "$Path is not a PE file." }
    $pe = [BitConverter]::ToInt32($bytes, 0x3C)
    if ([BitConverter]::ToUInt32($bytes, $pe) -ne 0x00004550) { throw "$Path is not a PE file." }
    $coff = $pe + 4
    $machine = [BitConverter]::ToUInt16($bytes, $coff)
    $optional = $coff + 20
    $sections = $optional + [BitConverter]::ToUInt16($bytes, $coff + 16)
    $sectionCount = [BitConverter]::ToUInt16($bytes, $coff + 2)
    # The CLR runtime header (data directory 14) holds the CorFlags: ILONLY, 32BITREQUIRED, 32BITPREFERRED.
    $flags = 0
    $corRva = [BitConverter]::ToUInt32($bytes, $optional + $(if ([BitConverter]::ToUInt16($bytes, $optional) -eq 0x20B) { 112 } else { 96 }) + 14 * 8)
    if ($corRva -ne 0) {
        for ($i = 0; $i -lt $sectionCount; $i++) {
            $section = $sections + 40 * $i
            $virtualAddress = [BitConverter]::ToUInt32($bytes, $section + 12)
            $size = [Math]::Max([BitConverter]::ToUInt32($bytes, $section + 8), [BitConverter]::ToUInt32($bytes, $section + 16))
            if ($corRva -lt $virtualAddress -or $corRva -ge $virtualAddress + $size) { continue }
            $offset = $corRva - $virtualAddress + [BitConverter]::ToInt32($bytes, $section + 20)
            $flags = [BitConverter]::ToUInt32($bytes, $offset + 16)
            break
        }
    }
    if ($machine -eq 0x8664) { return 'x64' }                       # AMD64
    if ($machine -ne 0x014C) { return ('machine 0x{0:x4}' -f $machine) }
    if ($flags -band 0x00000002) { return 'x86' }                    # Requires32Bit
    if ($flags -band 0x00020000) { return 'anycpu32bitpreferred' }   # Prefers32Bit
    return 'anycpu'
}

function Invoke-Smoke {
    param([string]$Name, [string]$Tfm, [string[]]$Extra, [string]$ExpectedArch, [int]$ExpectedExit, [string]$ExpectedText)
    Write-Host "== smoke: $Name ($Tfm)"
    $build = Build-Smoke -Name $Name -Tfm $Tfm -Extra $Extra
    if ($build.Log -match 'OPENSLIDE001') { throw "[$Name] unexpected 32-bit process warning OPENSLIDE001" }
    $bin = $build.Bin
    $assembly = Join-Path $bin $(if ($Tfm -eq 'net48') { 'PackageSmoke.exe' } else { 'PackageSmoke.dll' })
    $arch = Get-AssemblyArch $assembly
    Write-Host "assembly architecture: $arch"
    if ($arch -ne $ExpectedArch) { throw "[$Name] expected a(n) $ExpectedArch assembly, got $arch" }
    if ($Tfm -eq 'net48') {
        # Exactly one copy, beside the exe: NuGet's x64 RID copy and the package targets must never both apply.
        $dlls = @(Get-ChildItem $bin -Recurse -Filter 'libopenslide-1.dll')
        $dlls | ForEach-Object { Write-Host "native: $($_.FullName)" }
        if ($dlls.Count -ne 1 -or $dlls[0].DirectoryName -ne [IO.Path]::GetFullPath($bin)) {
            throw "[$Name] expected exactly one libopenslide-1.dll directly in $bin, found $($dlls.Count)"
        }
        $result = Invoke-CapturedCommand $assembly @($fixture)
    }
    else { $result = Invoke-CapturedCommand 'dotnet' @($assembly, $fixture) }
    $code = $result.ExitCode
    $text = $result.Output
    Write-Host $text
    if ($code -ne $ExpectedExit) { throw "[$Name] expected exit code $ExpectedExit, got $code" }
    if ($text -notmatch [regex]::Escape($ExpectedText)) { throw "[$Name] output does not contain '$ExpectedText'" }
    if ($ExpectedExit -eq 0 -and $text -notmatch 'png=ok') { throw "[$Name] output does not contain 'png=ok'" }
    if ($ExpectedExit -eq 0 -and $text -notmatch 'zarr=ok') { throw "[$Name] output does not contain 'zarr=ok'" }
    Write-Host "PASS: $Name"
}

# The net10.0 assembly must stay AnyCPU so it also runs on arm64 hosts.
Invoke-Smoke -Name 'net10.0' -Tfm 'net10.0' -Extra @() -ExpectedArch 'anycpu' -ExpectedExit 0 -ExpectedText 'vendor=aperio'
# An ASP.NET Core app that serves the slide through OpenSlideSharp.AspNetCore and fetches a DZI, a tile and zarr.json.
Invoke-Smoke -Name 'aspnetcore' -Tfm 'net10.0' -Extra @('-p:SmokeAspNetCore=true') -ExpectedArch 'anycpu' -ExpectedExit 0 -ExpectedText 'aspnetcore=ok'
if ($onWindows) {
    Invoke-Smoke -Name 'net48' -Tfm 'net48' -Extra @() -ExpectedArch 'x64' -ExpectedExit 0 -ExpectedText 'vendor=aperio'
    # A default .NET Framework console app: AnyCPU, for which the SDK infers the win-x86 RuntimeIdentifier.
    Invoke-Smoke -Name 'net48-anycpu' -Tfm 'net48' -Extra @('-p:SmokeAnyCpu=true') -ExpectedArch 'anycpu' -ExpectedExit 0 -ExpectedText 'vendor=aperio'

    # A 32-bit .NET Framework exe cannot load the x64 library: the build must warn. Build only, never run it.
    Write-Host '== smoke: net48-x86 (build only, expects warning OPENSLIDE001)'
    $build = Build-Smoke -Name 'net48-x86' -Tfm 'net48' -Extra @('-p:PlatformTarget=x86')
    if ($build.Log -notmatch 'OPENSLIDE001: .*x64 only') { throw "[net48-x86] build output lacks warning OPENSLIDE001" }
    Write-Host 'PASS: net48-x86 warns'
}

# 4. Without the runtime package the core must explain what is missing.
Invoke-Smoke -Name 'no-runtime' -Tfm 'net10.0' -Extra @('-p:WithoutRuntime=true') -ExpectedArch 'anycpu' -ExpectedExit 3 -ExpectedText 'OpenSlideSharp.runtime'

# 5. The tool, installed from the feed the way users install it, exports Deep Zoom tiles.
Write-Host '== smoke: openslide-sharp tool'
# Keep the tool path short: Windows does not load a native library whose path is longer than MAX_PATH (260).
$toolTemp = Join-Path $(if ($env:RUNNER_TEMP) { $env:RUNNER_TEMP } else { [IO.Path]::GetTempPath() }) ('oss-' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
try {
    $toolPath = Join-Path $toolTemp 'bin'
    # From the feed only: a tool package has no dependencies, so the feed is its only source.
    Invoke-Native dotnet @('tool', 'install', 'OpenSlideSharp.Tool', '--tool-path', $toolPath, '--source', $feed, '--version', $Version)
    $lower = "openslidesharp.tool/$($Version.ToLowerInvariant())"
    $installed = Join-Path $toolPath ".store/$lower/$lower/openslidesharp.tool.$($Version.ToLowerInvariant()).nupkg"
    if ((Get-NupkgSha512 $installed) -cne (Get-NupkgSha512 (Join-Path $feed "OpenSlideSharp.Tool.$Version.nupkg"))) {
        throw "[tool] the installed $installed is not the feed's OpenSlideSharp.Tool.$Version.nupkg"
    }
    $toolExe = Join-Path $toolPath $(if ($onWindows) { 'openslide-sharp.exe' } else { 'openslide-sharp' })
    $toolOut = Join-Path $toolTemp 'small'
    Invoke-Native $toolExe @('deepzoom', $fixture, '-o', $toolOut)
    if (-not (Test-Path -PathType Leaf "$toolOut.dzi")) { throw "[tool] $toolOut.dzi was not written" }
    $tiles = @(Get-ChildItem "${toolOut}_files" -Recurse -File -Filter '*.jpeg' -ErrorAction SilentlyContinue)
    if ($tiles.Count -eq 0) { throw "[tool] no .jpeg tiles under ${toolOut}_files" }
    Write-Host "PASS: tool ($($tiles.Count) tiles)"
}
finally {
    Remove-Item $toolTemp -Recurse -Force -ErrorAction SilentlyContinue
}

# 6. The desktop viewer, published the way its releases are (eng/Publish-Viewer.ps1): self-contained, one executable
# and its licenses, for this machine's RID, with the native OpenSlide library from the runtime package in the feed,
# and run with --check, which reads the slide without a window.
Write-Host '== smoke: viewer (self-contained single file)'
& (Join-Path $PSScriptRoot 'Publish-Viewer.ps1') -Version $Version -Feed $feed -OpenSlideUpstreamVersion $OpenSlideUpstreamVersion `
    -ArtifactsPath (Join-Path $artifacts 'smoke/viewer')

# 7. Native C++ consumer (Visual Studio vcxproj via packages.config), Windows only.
if ($onWindows) {
    $cppProj = Join-Path $root 'test/NativeCppSmoke'
    # nuget.exe is pinned to one release (see https://dist.nuget.org/tools.json) and used only with this sha256.
    $nugetVersion = '8.0.0'
    $nugetSha256 = 'd4ddb222cb8fca8200b59e82286c0cba9c29b4fce6f9835fdfa54e67c9483d07'
    $nuget = Join-Path $artifacts 'tools/nuget.exe'
    if ((Test-Path $nuget) -and (Get-FileHash $nuget -Algorithm SHA256).Hash -ne $nugetSha256) {
        Write-Host "Cached $nuget is not nuget.exe $nugetVersion; downloading again."
        Remove-Item $nuget -Force
    }
    if (-not (Test-Path $nuget)) {
        New-Item -ItemType Directory -Force (Split-Path $nuget) | Out-Null
        $part = "$nuget.part"
        try { Invoke-WebRequest "https://dist.nuget.org/win-x86-commandline/v$nugetVersion/nuget.exe" -OutFile $part }
        catch { Remove-Item $part -Force -ErrorAction SilentlyContinue; throw }
        $actual = (Get-FileHash $part -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($actual -ne $nugetSha256) {
            Remove-Item $part -Force
            throw "nuget.exe $nugetVersion has sha256 $actual, expected $nugetSha256. The download was deleted."
        }
        Move-Item $part $nuget -Force
    }

    Write-Host '== smoke: native C++ (x64)'
    $pkgConfig = Join-Path $cppProj 'packages.config'
    Set-Content $pkgConfig -Encoding utf8 -Value @"
<?xml version="1.0" encoding="utf-8"?>
<packages>
  <package id="OpenSlideSharp.runtime" version="$Version" targetFramework="native" />
</packages>
"@
    # Fresh restore: remove packages and previous build output.
    foreach ($d in 'packages', 'Release', 'x64', 'Win32') { Remove-Item (Join-Path $cppProj $d) -Recurse -Force -ErrorAction SilentlyContinue }
    Invoke-Native $nuget @('restore', $pkgConfig, '-PackagesDirectory', (Join-Path $cppProj 'packages'), '-Source', $feed, '-NonInteractive')

    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
    $msbuild = & $vswhere -latest -requires Microsoft.Component.MSBuild -find 'MSBuild/**/Bin/MSBuild.exe' | Select-Object -First 1
    if (-not $msbuild) { throw 'MSBuild not found via vswhere' }
    $vcxproj = Join-Path $cppProj 'NativeCppSmoke.vcxproj'

    Invoke-Native $msbuild @($vcxproj, '/nologo', '/v:minimal', '/p:Configuration=Release', '/p:Platform=x64', "/p:OpenSlideRuntimeVersion=$Version")
    $exe = Join-Path $cppProj 'x64/Release/NativeCppSmoke.exe'
    if (-not (Test-Path (Join-Path (Split-Path $exe) 'libopenslide-1.dll'))) { throw 'libopenslide-1.dll was not copied beside the exe' }
    $result = Invoke-CapturedCommand $exe @($fixture)
    $code = $result.ExitCode
    $text = $result.Output
    Write-Host $text
    if ($code -ne 0) { throw "[native C++] expected exit code 0, got $code" }
    if ($text -notmatch 'version=4\.') { throw "[native C++] output lacks 'version=4.'" }
    if ($text -notmatch 'size=16x16') { throw "[native C++] output lacks 'size=16x16'" }
    Write-Host 'PASS: native C++ x64'

    # Win32 must be rejected with an explanation.
    $result32 = Invoke-CapturedCommand $msbuild @($vcxproj, '/nologo', '/v:minimal', '/p:Configuration=Release', '/p:Platform=Win32', "/p:OpenSlideRuntimeVersion=$Version")
    $code32 = $result32.ExitCode
    $text32 = $result32.Output
    # The expected MSBuild error is not echoed on success: CI problem matchers would report it as a failure.
    if ($code32 -eq 0) { Write-Host $text32; throw '[native C++ Win32] build unexpectedly succeeded' }
    if ($text32 -notmatch 'Windows binaries for x64 only') { Write-Host $text32; throw "[native C++ Win32] output lacks 'Windows binaries for x64 only'" }
    Write-Host 'PASS: native C++ Win32 rejected'
}

Write-Host 'All package smoke tests passed.'
# Expected-failure builds above leave a non-zero $LASTEXITCODE, which a CI pwsh step would report as its result.
exit 0
