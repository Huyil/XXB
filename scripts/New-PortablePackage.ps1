#Requires -Version 5.1
# 此脚本只用于用户明确要求的便携版发布；开发调试请双击根目录 Run-Development.cmd。
[CmdletBinding()]
param(
    [string] $DotNet = 'dotnet',
    [ValidatePattern('^[A-Za-z0-9][A-Za-z0-9._-]*$')]
    [string] $PackageName = 'XXB-win-x64-portable',
    [ValidatePattern('^\d+\.\d+\.\d+$')]
    [string] $VersionOverride,
    [switch] $CreatePackage,
    [switch] $SkipVisualStudioInitialization,
    # These lists are paired by index.
    [Alias('PreviousPackageDirectories')]
    [string[]] $PreviousPackageDirectory = @(),
    [ValidatePattern('^\d+\.\d+\.\d+$')]
    [Alias('PreviousVersions')]
    [string[]] $PreviousVersion = @(),
    [ValidatePattern('^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$')]
    [string] $ReleaseRepository = 'MYWENT/XXB'
)

$ErrorActionPreference = 'Stop'
if (!$CreatePackage) {
    Write-Host '开发调试不需要打包。请双击根目录 Run-Development.cmd；确认要发布便携版时使用 -CreatePackage。'
    exit 0
}
if ($PreviousPackageDirectory.Count -ne $PreviousVersion.Count) {
    throw 'PreviousPackageDirectory and PreviousVersion must contain the same number of items.'
}

$dotnetExe = (Get-Command -Name $DotNet -CommandType Application).Source
$root = Split-Path -Parent $PSScriptRoot
$desktopProjectPath = Join-Path $root 'src/Desktop/Desktop.csproj'
[xml]$desktopProject = Get-Content -LiteralPath $desktopProjectPath -Raw
$version = if ($VersionOverride) { $VersionOverride } else { [string]$desktopProject.Project.PropertyGroup.Version }
if ($version -notmatch '^\d+\.\d+\.\d+$') {
    throw "The Desktop project version is not a three-part version: $version"
}
$artifacts = Join-Path $root 'artifacts'
$archive = Join-Path $artifacts "$PackageName.zip"
if (Test-Path -LiteralPath $archive) {
    throw "Package already exists: $archive"
}
$previousPackages = [System.Collections.Generic.List[object]]::new()
$previousVersions = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
for ($index = 0; $index -lt $PreviousVersion.Count; $index++) {
    $baseVersion = $PreviousVersion[$index]
    if ([version]$baseVersion -lt [version]'1.1.0') {
        throw "PreviousVersion $baseVersion is below the minimum supported update base 1.1.0."
    }
    if ([version]$baseVersion -ge [version]$version) {
        throw "PreviousVersion $baseVersion must be older than the current application version $version."
    }
    if (!$previousVersions.Add($baseVersion)) {
        throw "PreviousVersion $baseVersion was provided more than once."
    }

    $previousDirectory = (Resolve-Path -LiteralPath $PreviousPackageDirectory[$index]).Path
    $previousAssembly = Join-Path $previousDirectory 'app/XXB.dll'
    if (!(Test-Path -LiteralPath $previousAssembly -PathType Leaf)) {
        throw "PreviousPackageDirectory for $baseVersion must contain the extracted app/XXB.dll from a portable package."
    }

    $assemblyVersion = [Reflection.AssemblyName]::GetAssemblyName($previousAssembly).Version
    $directoryVersion = '{0}.{1}.{2}' -f $assemblyVersion.Major, $assemblyVersion.Minor, [Math]::Max($assemblyVersion.Build, 0)
    if ($directoryVersion -ne $baseVersion) {
        throw "PreviousPackageDirectory version $directoryVersion does not match PreviousVersion $baseVersion."
    }

    $previousPackages.Add([pscustomobject]@{
        Directory = $previousDirectory
        Version = $baseVersion
    })
}

if ($SkipVisualStudioInitialization) {
    foreach ($toolName in @('cl.exe', 'rc.exe')) {
        if (!(Get-Command -Name $toolName -CommandType Application -ErrorAction SilentlyContinue)) {
            throw "The initialized build environment does not provide $toolName."
        }
    }
    if ([string]::IsNullOrWhiteSpace($env:VCToolsRedistDir) -or
        !(Test-Path -LiteralPath $env:VCToolsRedistDir -PathType Container)) {
        throw 'The initialized build environment does not provide VCToolsRedistDir.'
    }
}
else {
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (!(Test-Path -LiteralPath $vswhere)) {
        throw 'Install Visual Studio Build Tools with the x64 C++ tools and a Windows SDK.'
    }
    $vsPath = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
    if (!$vsPath) {
        throw 'The Visual Studio x64 C++ tools were not found.'
    }
    Import-Module (Join-Path $vsPath 'Common7/Tools/Microsoft.VisualStudio.DevShell.dll')
    Enter-VsDevShell -VsInstallPath $vsPath -SkipAutomaticLocation -Arch amd64 -HostArch amd64
}

$null = New-Item -ItemType Directory -Force -Path $artifacts
$stageName = 'portable-build-' + [Guid]::NewGuid().ToString('N')
$stage = Join-Path $artifacts $stageName
$package = Join-Path $stage 'XXB'
$app = Join-Path $package 'app'
$null = New-Item -ItemType Directory -Path $app

& $dotnetExe publish (Join-Path $root 'src/Desktop/Desktop.csproj') -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=false "-p:Version=$version" -o $app
if ($LASTEXITCODE -ne 0) { throw "Desktop publish failed with exit code $LASTEXITCODE." }
$publishedAssembly = Join-Path $app 'XXB.dll'
if (!(Test-Path -LiteralPath $publishedAssembly -PathType Leaf)) {
    throw 'Desktop publish did not produce XXB.dll.'
}
$publishedAssemblyVersion = [Reflection.AssemblyName]::GetAssemblyName($publishedAssembly).Version
$publishedVersion = '{0}.{1}.{2}' -f $publishedAssemblyVersion.Major, $publishedAssemblyVersion.Minor, [Math]::Max($publishedAssemblyVersion.Build, 0)
if ($publishedVersion -ne $version) {
    throw "Published application version $publishedVersion does not match requested version $version."
}

$updaterBuild = Join-Path $package '.updater-build'
$null = New-Item -ItemType Directory -Path $updaterBuild
& $dotnetExe publish (Join-Path $root 'src/Updater/Updater.csproj') -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true "-p:Version=$version" -o $updaterBuild
if ($LASTEXITCODE -ne 0) { throw "Updater publish failed with exit code $LASTEXITCODE." }
$updaterExecutable = Join-Path $updaterBuild 'XXB.Updater.exe'
if (!(Test-Path -LiteralPath $updaterExecutable -PathType Leaf)) {
    throw 'Updater publish did not produce XXB.Updater.exe.'
}
Copy-Item -LiteralPath $updaterExecutable -Destination (Join-Path $package 'XXB.Updater.exe')
$updaterBuildFull = [IO.Path]::GetFullPath($updaterBuild).TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
$packageFull = [IO.Path]::GetFullPath($package).TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
if (!$updaterBuildFull.StartsWith($packageFull, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Refusing to remove updater build output outside the package staging directory.'
}
Remove-Item -LiteralPath $updaterBuild -Recurse -Force

foreach ($required in @('XXB.exe', 'coreclr.dll', 'DirectML.dll', 'assets/ocr/ch_PP-OCRv6_rec.onnx',
        'assets/ocr/ch_PP-OCRv6_det.onnx', 'assets/ocr/ppocrv6_tiny_dict.txt', 'assets/creature_catalog.xlsx')) {
    if (!(Test-Path -LiteralPath (Join-Path $app $required) -PathType Leaf)) {
        throw "Published application is missing $required."
    }
}

# NVIDIA providers are delivered separately; the portable ZIP stays CPU/DirectML-only.
$nvidiaProviderDirectory = [IO.Path]::GetFullPath((Join-Path $app 'nvidia'))
$appDirectory = [IO.Path]::GetFullPath($app).TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
if (!$nvidiaProviderDirectory.StartsWith($appDirectory, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Refusing to remove NVIDIA providers outside the staged application directory.'
}
if (Test-Path -LiteralPath $nvidiaProviderDirectory -PathType Container) {
    Remove-Item -LiteralPath $nvidiaProviderDirectory -Recurse -Force
}
if (Test-Path -LiteralPath $nvidiaProviderDirectory) {
    throw 'The portable package still contains NVIDIA provider files.'
}
foreach ($folder in @('fish', 'baixian', 'haiyang', 'keng')) {
    $models = Join-Path $app "assets/$folder"
    if (!(Test-Path -LiteralPath $models -PathType Container) -or
        !(Get-ChildItem -LiteralPath $models -File | Where-Object Extension -EQ '.onnx' | Select-Object -First 1)) {
        throw "Published application is missing an ONNX model in assets/$folder."
    }
}

# ONNX Runtime imports these MSVC libraries even when it uses the CPU.
# The redistributable folder is named after the toolset (VC143, VC145, ...), so discover
# the x64 desktop CRT instead of assuming the version that happens to be installed locally.
$crtLibraries = @('msvcp140.dll', 'msvcp140_1.dll', 'vcruntime140.dll', 'vcruntime140_1.dll')
$crtCandidates = @(
    Get-ChildItem -LiteralPath $env:VCToolsRedistDir -Directory -Recurse -Filter 'Microsoft.VC*.CRT' |
        Where-Object {
            $candidate = $_
            if ($candidate.FullName -notmatch '\\x64\\' -or $candidate.FullName -match '\\OneCore\\') {
                return $false
            }
            foreach ($library in $crtLibraries) {
                if (!(Test-Path -LiteralPath (Join-Path $candidate.FullName $library) -PathType Leaf)) {
                    return $false
                }
            }
            return $true
        } |
        Sort-Object -Property FullName -Descending
)
if ($crtCandidates.Count -eq 0) {
    throw "No x64 desktop MSVC runtime directory containing $($crtLibraries -join ', ') was found under $env:VCToolsRedistDir."
}
$crt = $crtCandidates[0].FullName
Write-Host "Using MSVC runtime libraries from $crt"
foreach ($library in $crtLibraries) {
    Copy-Item -LiteralPath (Join-Path $crt $library) -Destination $app
}
$null = New-Item -ItemType File -Path (Join-Path $app '.xxb-portable')

$launcher = Join-Path $root 'src/Launcher'
$icons = Join-Path $root 'src/Desktop/Assets'
$resource = Join-Path $stage 'Launcher.res'
$object = Join-Path $stage 'Launcher.obj'
$entryPoint = Join-Path $package 'XXB.exe'

& rc.exe /nologo /i $icons /fo $resource (Join-Path $launcher 'Launcher.rc')
if ($LASTEXITCODE -ne 0) { throw "Launcher resources failed with exit code $LASTEXITCODE." }
& cl.exe /nologo /W4 /WX /O2 /MT /utf-8 "/Fo$object" "/Fe$entryPoint" `
    (Join-Path $launcher 'Launcher.c') $resource /link /SUBSYSTEM:WINDOWS user32.lib
if ($LASTEXITCODE -ne 0) { throw "Launcher build failed with exit code $LASTEXITCODE." }

Add-Type -AssemblyName System.IO.Compression.FileSystem
$stagedArchive = Join-Path $stage 'package.zip'
[IO.Compression.ZipFile]::CreateFromDirectory($package, $stagedArchive, [IO.Compression.CompressionLevel]::Optimal, $true)
[IO.File]::Move($stagedArchive, $archive)

function Get-AppFileHashes([string] $Directory) {
    $basePath = [IO.Path]::GetFullPath($Directory).TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
    $files = [System.Collections.Generic.Dictionary[string, string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($file in Get-ChildItem -LiteralPath $Directory -File -Recurse) {
        $fullPath = [IO.Path]::GetFullPath($file.FullName)
        $relativePath = $fullPath.Substring($basePath.Length).Replace('\', '/')
        if ($relativePath.Equals('nvidia', [StringComparison]::OrdinalIgnoreCase) -or
            $relativePath.StartsWith('nvidia/', [StringComparison]::OrdinalIgnoreCase)) {
            continue
        }

        $files.Add($relativePath, (Get-FileHash -LiteralPath $fullPath -Algorithm SHA256).Hash.ToLowerInvariant())
    }
    return $files
}

$patches = [System.Collections.Generic.List[object]]::new()
if ($previousPackages.Count -gt 0) {
    $currentFiles = Get-AppFileHashes $app
    $utf8 = [Text.UTF8Encoding]::new($false)
    foreach ($previousPackage in $previousPackages) {
        $previousApp = Join-Path $previousPackage.Directory 'app'
        $previousFiles = Get-AppFileHashes $previousApp
        $changedFiles = @(
            foreach ($relativePath in ($currentFiles.Keys | Sort-Object)) {
                if (!$previousFiles.ContainsKey($relativePath) -or
                    $previousFiles[$relativePath] -ne $currentFiles[$relativePath]) {
                    [ordered]@{
                        path = $relativePath
                        sha256 = $currentFiles[$relativePath]
                    }
                }
            }
        )
        $deletedFiles = @(
            $previousFiles.Keys |
                Where-Object { !$currentFiles.ContainsKey($_) } |
                Sort-Object
        )
        $patchName = "$PackageName-v$version-from-v$($previousPackage.Version).patch.zip"
        $patchArchive = Join-Path $artifacts $patchName
        if (Test-Path -LiteralPath $patchArchive) {
            throw "Patch package already exists: $patchArchive"
        }

        $patchManifest = [ordered]@{
            schemaVersion = 1
            fromVersion = $previousPackage.Version
            version = $version
            files = $changedFiles
            deleted = $deletedFiles
        }
        $patchJson = $patchManifest | ConvertTo-Json -Depth 8
        $patchStream = [IO.File]::Open($patchArchive, [IO.FileMode]::CreateNew)
        try {
            $zip = [IO.Compression.ZipArchive]::new(
                $patchStream, [IO.Compression.ZipArchiveMode]::Create, $false)
            try {
                foreach ($file in $changedFiles) {
                    $entry = $zip.CreateEntry("XXB/app/$($file.path)", [IO.Compression.CompressionLevel]::Optimal)
                    $entryStream = $entry.Open()
                    $source = [IO.File]::OpenRead((Join-Path $app $file.path.Replace('/', '\')))
                    try { $source.CopyTo($entryStream) }
                    finally {
                        $source.Dispose()
                        $entryStream.Dispose()
                    }
                }

                foreach ($entryData in @(
                    @{ Name = 'XXB/XXB-patch.json'; Text = $patchJson },
                    @{ Name = 'XXB/DELETED.txt'; Text = (($deletedFiles | ForEach-Object { "app/$_" }) -join "`r`n") }
                )) {
                    $entry = $zip.CreateEntry($entryData.Name, [IO.Compression.CompressionLevel]::Optimal)
                    $entryStream = $entry.Open()
                    try {
                        $bytes = $utf8.GetBytes($entryData.Text)
                        $entryStream.Write($bytes, 0, $bytes.Length)
                    }
                    finally {
                        $entryStream.Dispose()
                    }
                }
            }
            finally {
                $zip.Dispose()
            }
        }
        finally {
            $patchStream.Dispose()
        }

        $patches.Add([ordered]@{
            fromVersion = $previousPackage.Version
            asset = [ordered]@{
                name = $patchName
                url = "https://api.gitcode.com/api/v5/repos/$ReleaseRepository/releases/v$version/attach_files/$([Uri]::EscapeDataString($patchName))/download"
                sha256 = (Get-FileHash -LiteralPath $patchArchive -Algorithm SHA256).Hash.ToLowerInvariant()
                sizeBytes = (Get-Item -LiteralPath $patchArchive).Length
            }
        })
    }
}

$manifestPatches = @($patches.ToArray())
$manifest = [ordered]@{
    schemaVersion = 1
    version = $version
    full = [ordered]@{
        name = [IO.Path]::GetFileName($archive)
        url = "https://api.gitcode.com/api/v5/repos/$ReleaseRepository/releases/v$version/attach_files/$([Uri]::EscapeDataString([IO.Path]::GetFileName($archive)))/download"
        sha256 = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash.ToLowerInvariant()
        sizeBytes = (Get-Item -LiteralPath $archive).Length
    }
    patches = $manifestPatches
}
$manifestPath = Join-Path $artifacts 'XXB-update.json'
[IO.File]::WriteAllText($manifestPath, ($manifest | ConvertTo-Json -Depth 10), [Text.UTF8Encoding]::new($false))

Write-Host "已生成便携包：$archive"
Write-Host "已保留打包暂存目录：$stage"
if ($patches.Count -gt 0) {
    foreach ($patch in $patches) {
        Write-Host "已生成增量包：$($patch.asset.name)"
    }
}
Write-Host "更新清单（GitCode Release 附件名需为 XXB-update.json）：$manifestPath"
Get-Item -LiteralPath $archive
