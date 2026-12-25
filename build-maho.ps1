<#
.SYNOPSIS
    Build script for the Maho toolchain (miryo, mahoc, Maho) for Windows and cross-platform PowerShell.

.DESCRIPTION
    Compiles the Maho toolchain into the bin/ directory with separate maho/, miryo/, and eisho/ layouts.
    Supports host platform builds, single-file packaging, debug builds, and multi-platform compilation.

.PARAMETER All
    Compiles for all major platforms (linux-x64, linux-arm64, win-x64, osx-x64, osx-arm64).

.PARAMETER MiryoRelease
    Builds publishable single-file miryo binaries for all major platforms plus release config, manifest, source tarball, and SHA256SUMS.txt into bin\release\.

.PARAMETER Platform
    Compiles for a specific platform target (e.g. linux-arm64, win-x64, osx-arm64).

.PARAMETER SingleFile
    Produces self-contained trimmed NativeAOT executables (no bundled .NET runtime, no JIT).

.PARAMETER Debug
    Builds with Debug configuration and emits PDB symbol files.

.PARAMETER Install
    Installs the built toolchain directly into ~/.maho.

.EXAMPLE
    .\build-maho.ps1
    Builds the host platform toolchain into bin\ (fast incremental test build).

.EXAMPLE
    .\build-maho.ps1 -SingleFile
    Builds standalone distribution package into bin\.

.EXAMPLE
    .\build-maho.ps1 -Platform win-x64
    Builds the toolchain for Windows x64 into bin\win-x64\.

.EXAMPLE
    .\build-maho.ps1 -Install
    Builds and installs into ~/.maho.
#>

[CmdletBinding()]
param(
    [Alias("a")]
    [switch]$All,

    [switch]$MiryoRelease,

    [Alias("p")]
    [string]$Platform,

    [Alias("s", "Single")]
    [switch]$SingleFile,

    [Alias("d")]
    [switch]$Debug,

    [Alias("i")]
    [switch]$Install,

    [Alias("h")]
    [switch]$Help
)

$ErrorActionPreference = "Stop"

$RepoRoot = $PSScriptRoot
$CliProject = Join-Path $RepoRoot "src\MahoCli\MahoCli.csproj"
$ServerProject = Join-Path $RepoRoot "src\MahoServer\MahoServer.csproj"
$ServerHostProject = Join-Path $RepoRoot "src\MahoServerHost\MahoServerHost.csproj"
$ServerManagerProject = Join-Path $RepoRoot "src\MahoServerManager\MahoServerManager.csproj"
$MiryoProject = Join-Path $RepoRoot "src\Miryo\Miryo.csproj"
$MiryoUpdateProject = Join-Path $RepoRoot "src\MiryoUpdate\MiryoUpdate.csproj"
$MahoProject = Join-Path $RepoRoot "src\Maho\Maho.csproj"
$EishoDumpProject = Join-Path $RepoRoot "src\EishoDump\EishoDump.csproj"
$Eil2LlvmIrProject = Join-Path $RepoRoot "src\Eil2LlvmIr\Eil2LlvmIr.csproj"
$BinDir = Join-Path $RepoRoot "bin"

if ($Help) {
    Get-Help $MyInvocation.MyCommand.Path
    exit 0
}

function Get-HostRid {
    $isArm = [System.Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture -eq [System.Runtime.InteropServices.Architecture]::Arm64
    $arch = if ($isArm) { "arm64" } else { "x64" }

    if ([System.Runtime.InteropServices.RuntimeInformation]::IsOSPlatform([System.Runtime.InteropServices.OSPlatform]::Windows)) {
        return "win-$arch"
    }
    elseif ([System.Runtime.InteropServices.RuntimeInformation]::IsOSPlatform([System.Runtime.InteropServices.OSPlatform]::OSX)) {
        return "osx-$arch"
    }
    else {
        return "linux-$arch"
    }
}

function Find-Binary([string]$dir, [string]$name = "mahoc") {
    $exePath = Join-Path $dir "$name.exe"
    $unixPath = Join-Path $dir $name

    if (Test-Path $exePath) { return $exePath }
    if (Test-Path $unixPath) { return $unixPath }
    return $exePath
}

function Publish-Target([string]$rid, [string]$outDir) {
    $config = if ($Debug) { "Debug" } else { "Release" }
    $toolVersion = (Select-String -Path $CliProject -Pattern "<Version>(.*?)</Version>").Matches.Groups[1].Value.Trim()
    if (-not $toolVersion) { $toolVersion = "0.2.0" }
    $layoutVersion = ($toolVersion -split "\.")[0..1] -join "."
    if (-not $layoutVersion) { $layoutVersion = "0.2" }
    $miryoVersion = (Select-String -Path $MiryoProject -Pattern "<Version>(.*?)</Version>").Matches.Groups[1].Value.Trim()
    if (-not $miryoVersion) { $miryoVersion = "1.0.0" }
    $eishoVersion = (Select-String -Path $EishoDumpProject -Pattern "<Version>(.*?)</Version>").Matches.Groups[1].Value.Trim()
    if (-not $eishoVersion) { $eishoVersion = "0.1.0" }
    $baseArgs = @()

    if ($Debug) {
        $baseArgs += "-p:DebugType=portable"
        $baseArgs += "-p:GenerateDependencyFile=true"
    }
    else {
        $baseArgs += "-p:DebugType=None"
        $baseArgs += "-p:GenerateDependencyFile=false"
    }

    $binArgs = @($baseArgs)
    $toolsArgs = @($baseArgs)
    $serverMgrArgs = @($baseArgs)

    if ($SingleFile) {
        $currentHostRid = Get-HostRid
        if ($rid -ne $currentHostRid) {
            throw "NativeAOT (-SingleFile) currently requires target RID '$rid' to match host RID '$currentHostRid'. Build on the target OS/architecture, or omit -SingleFile for framework-dependent cross-platform output."
        }
        $aotArgs = @(
            "-r", $rid,
            "--self-contained",
            "-p:PublishAot=true",
            "-p:TrimMode=full",
            "-p:OptimizationPreference=Speed",
            "-p:InvariantGlobalization=true",
            "-p:StripSymbols=true",
            "-p:UseSystemResourceKeys=true"
        )
        $binArgs += $aotArgs
        $toolsArgs += $aotArgs
        $serverMgrArgs += $aotArgs
    }
    elseif ($rid) {
        $binArgs += @("-r", $rid, "--no-self-contained")
        $toolsArgs += @("-r", $rid, "--no-self-contained")
        $serverMgrArgs += @("-r", $rid, "--no-self-contained")
    }

    $mahoDir = Join-Path $outDir "maho"
    $miryoDir = Join-Path $outDir "miryo"
    $eishoDir = Join-Path $outDir "eisho"
    $eishoToolsDir = Join-Path $eishoDir "tools"
    $toolsDir = Join-Path $mahoDir "tools\$layoutVersion"
    $shimsDir = Join-Path $mahoDir "shims"
    $compilerDir = Join-Path $mahoDir "compiler\$layoutVersion"
    $serverDir = Join-Path $mahoDir "server"
    $mahoRuntimeDir = Join-Path $mahoDir "runtime"
    $miryoRuntimeDir = Join-Path $miryoDir "runtime"

    foreach ($d in @($miryoDir, $eishoToolsDir, $toolsDir, $shimsDir, $compilerDir, $serverDir)) {
        if (-not (Test-Path $d)) {
            New-Item -ItemType Directory -Path $d -Force | Out-Null
        }
    }

    if ($SingleFile) {
        # Remove stale managed DLLs and bundled runtime directories from prior non-AOT builds.
        if (Test-Path $mahoRuntimeDir) { Remove-Item -Path $mahoRuntimeDir -Recurse -Force }
        if (Test-Path $miryoRuntimeDir) { Remove-Item -Path $miryoRuntimeDir -Recurse -Force }
        Get-ChildItem -Path $miryoDir -Include *.dll, *.runtimeconfig.json -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue
        Get-ChildItem -Path $eishoToolsDir -Include *.dll, *.runtimeconfig.json -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue
        Get-ChildItem -Path $toolsDir -Include *.dll, *.runtimeconfig.json -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue
        Get-ChildItem -Path $serverDir -Include *.runtimeconfig.json, server-manager.dll -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue
    }

    # 1. Publish miryo tools: miryo and miryo-update into miryo/
    dotnet publish "$MiryoProject" -c $config -o "$miryoDir" @binArgs --nologo -v q
    dotnet publish "$MiryoUpdateProject" -c $config -o "$miryoDir" @binArgs --nologo -v q
    $binManifest = @"
{
  "version": "$miryoVersion",
  "miryo": "miryo",
  "miryoUpdate": "miryo-update",
  "channel": "stable"
}
"@
    Set-Content -Path (Join-Path $miryoDir "manifest.json") -Value $binManifest

    # 2. Publish versioned tools: mahoc and maho-server into maho/tools/{version}
    dotnet publish "$CliProject" -c $config -o "$toolsDir" @toolsArgs --nologo -v q
    dotnet publish "$ServerHostProject" -c $config -o "$toolsDir" @toolsArgs --nologo -v q

    $toolManifest = @"
{
  "version": "$toolVersion",
  "targetCompilerVersion": "$layoutVersion",
  "tools": {
    "mahoc": "mahoc",
    "maho-server": "maho-server"
  }
}
"@
    Set-Content -Path (Join-Path $toolsDir "manifest.json") -Value $toolManifest

    # 3. Publish compiler library: Maho.dll into maho/compiler/{version}
    dotnet publish "$MahoProject" -c $config -o "$compilerDir" @baseArgs --nologo -v q
    $compilerManifest = @"
{
  "version": "$toolVersion",
  "assembly": "Maho.dll"
}
"@
    Set-Content -Path (Join-Path $compilerDir "manifest.json") -Value $compilerManifest

    # 4. NativeAOT (-SingleFile) executables are self-contained and require no bundled .NET runtime.

    # 5. Publish server components: MahoServer.dll and server-manager into maho/server/
    dotnet publish "$ServerProject" -c $config -o "$serverDir" @baseArgs --nologo -v q
    dotnet publish "$ServerManagerProject" -c $config -o "$serverDir" @serverMgrArgs --nologo -v q
    $rootManifest = @"
{
  "activeCompilerVersion": "$layoutVersion",
  "installedTools": ["$layoutVersion"],
  "installedCompilers": ["$layoutVersion"]
}
"@
    Set-Content -Path (Join-Path $serverDir "manifest.json") -Value $rootManifest

    # 5b. Publish Eisho runtime tools: eisho-dump and eil2llvmir into eisho/tools/
    dotnet publish "$EishoDumpProject" -c $config -o "$eishoToolsDir" @binArgs --nologo -v q
    dotnet publish "$Eil2LlvmIrProject" -c $config -o "$eishoToolsDir" @binArgs --nologo -v q
    $eishoManifest = @"
{
  "version": "$eishoVersion",
  "tools": {
    "eisho-dump": "eisho-dump",
    "eil2llvmir": "eil2llvmir"
  }
}
"@
    Set-Content -Path (Join-Path $eishoToolsDir "manifest.json") -Value $eishoManifest

    # 6. Generate shims in maho/shims/
    if ($rid -like "win-*") {
        Set-Content -Path (Join-Path $shimsDir "mahoc.cmd") -Value "@`"%~dp0..\tools\$layoutVersion\mahoc.exe`" %*"
        Set-Content -Path (Join-Path $shimsDir "maho-server.cmd") -Value "@`"%~dp0..\tools\$layoutVersion\maho-server.exe`" %*"
    }
    else {
        Set-Content -Path (Join-Path $shimsDir "mahoc") -Value "#!/usr/bin/env sh`nexec `"`$HOME/.maho/tools/$layoutVersion/mahoc`" `"`$@`""
        Set-Content -Path (Join-Path $shimsDir "maho-server") -Value "#!/usr/bin/env sh`nexec `"`$HOME/.maho/tools/$layoutVersion/maho-server`" `"`$@`""
    }

    # 7. Generate miryo.config inside miryo folder alongside miryo
    $configContent = @"
# Miryo Manager Configuration

[toolchain]
default_version = "$layoutVersion"
channel = "stable"
verify_checksums = true
allow_colocated_tool_binaries = false

[repositories]
default_url = "https://github.com/Luserus/maho/releases"
github = "https://github.com/Luserus/maho/releases"

[network]
max_retries = 3

[tools]
mahoc = ["../maho/tools/$layoutVersion/mahoc", "../maho/shims/mahoc", "mahoc"]
mahoc_server = ["../maho/tools/$layoutVersion/maho-server", "../maho/shims/maho-server", "maho-server"]
mahoc_compiler = ["../maho/compiler/$layoutVersion"]
server_manager = ["../maho/server/server-manager", "server-manager"]
eisho_dump = ["../eisho/tools/eisho-dump", "eisho-dump"]
eil2llvmir = ["../eisho/tools/eil2llvmir", "eil2llvmir"]

[templates]
bin_template = "Name: `"{project_name}`"\nOutputType: bin\nEntryFile: `"src/Program.mh`"\nImplicitTopLevel: true\n"
lib_template = "Name: `"{project_name}`"\nOutputType: lib\nEntryFile: `"src/Lib.mh`"\nImplicitTopLevel: false\n"
bin_source_path = "src/Program.mh"
bin_source = "println(`"Hello from {project_name}!`");\n"
lib_source_path = "src/Lib.mh"
lib_source = "public struct {module_name};\n"
workspace_template = "Name: `"{workspace_name}`"\nVersion: `"0.1.0`"\nToolchainVersion: `"{toolchain_version}`"\n\nMembers: []\n"
workspace_root_template = "Name: `"{workspace_name}`"\nRoot: true\nVersion: `"0.1.0`"\nToolchainVersion: `"{toolchain_version}`"\n\nMembers: []\nTargetDirectory: `"target`"\nBinDirectory: `"bin`"\n"
gitignore = "target/\nbin/\nobj/\n"
"@
    Set-Content -Path (Join-Path $miryoDir "miryo.config") -Value $configContent

    if (-not $Debug) {
        Get-ChildItem -Path $outDir -Include *.deps.json, *.pdb, *.dbg -Recurse -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue
    }
}

function Normalize-Rid([string]$inputRid) {
    switch ($inputRid) {
        { $_ -in "win", "windows" } { return "win-x64" }
        { $_ -in "windows-x64", "win64" } { return "win-x64" }
        "windows-arm64" { return "win-arm64" }
        "linux" { return "linux-x64" }
        "linux-aarch64" { return "linux-arm64" }
        { $_ -in "osx", "mac", "macos" } { return "osx-x64" }
        { $_ -in "macos-x64", "mac-x64" } { return "osx-x64" }
        { $_ -in "macos-arm64", "mac-arm64" } { return "osx-arm64" }
        default { return $inputRid }
    }
}

$hostRid = Get-HostRid

if ($All -and $Platform) {
    throw "Cannot specify both -All and -Platform"
}
if ($MiryoRelease -and ($All -or $Platform)) {
    throw "Cannot combine -MiryoRelease with -All or -Platform"
}

$cliVer = (Select-String -Path $CliProject -Pattern "<Version>(.*?)</Version>").Matches.Groups[1].Value.Trim()
if (-not $cliVer) { $cliVer = "0.2.0" }
$layoutVersion = ($cliVer -split "\.")[0..1] -join "."
if (-not $layoutVersion) { $layoutVersion = "0.2" }

if (-not (Test-Path $BinDir)) {
    New-Item -ItemType Directory -Path $BinDir -Force | Out-Null
}

if ($MiryoRelease) {
    $platforms = @("linux-x64", "linux-arm64", "win-x64", "osx-x64", "osx-arm64")
    $releaseDir = Join-Path $BinDir "release"
    if (Test-Path $releaseDir) { Remove-Item -Recurse -Force $releaseDir }
    New-Item -ItemType Directory -Path $releaseDir -Force | Out-Null

    Write-Host "==> Building publishable miryo release assets ($cliVer) into $releaseDir..." -ForegroundColor Cyan

    foreach ($rid in $platforms) {
        Write-Host "  -> Publishing miryo for $rid..."
        $tmpOut = Join-Path $BinDir ".miryo-release-tmp\$rid"
        if (Test-Path $tmpOut) { Remove-Item -Recurse -Force $tmpOut }
        New-Item -ItemType Directory -Path $tmpOut -Force | Out-Null
        $ext = if ($rid.StartsWith("win-")) { ".exe" } else { "" }

        if ($rid -eq $hostRid -and $SingleFile) {
            dotnet publish "$MiryoProject" -c Release -r $rid -p:PublishAot=true -p:InvariantGlobalization=true -p:OptimizationPreference=Speed -p:DebugType=None -p:GenerateDependencyFile=false -o "$tmpOut" --nologo -v q
        }
        else {
            dotnet publish "$MiryoProject" -c Release -r $rid -p:PublishSingleFile=true --self-contained true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -p:GenerateDependencyFile=false -o "$tmpOut" --nologo -v q
        }

        Copy-Item -Force (Join-Path $tmpOut "miryo$ext") (Join-Path $releaseDir "miryo-$rid$ext")
    }
    Remove-Item -Recurse -Force (Join-Path $BinDir ".miryo-release-tmp") -ErrorAction SilentlyContinue

    $releaseConfig = @"
# Canonical release configuration for Miryo.
# Published alongside GitHub Releases and downloaded automatically by ``miryo sdk install``
# when no local miryo.config is present.

[toolchain]
default_version = "$layoutVersion"
channel = "stable"
verify_checksums = true
allow_colocated_tool_binaries = false

[repositories]
default_url = "https://github.com/Luserus/maho/releases"
github = "https://github.com/Luserus/maho/releases"

[network]
max_retries = 3

[tools]
mahoc = [
    "{toolchain_root}/tools/{version}/mahoc{exe_ext}",
    "{toolchain_root}/shims/mahoc{exe_ext}",
    "mahoc"
]
mahoc_server = [
    "{toolchain_root}/tools/{version}/maho-server{exe_ext}",
    "{toolchain_root}/shims/maho-server{exe_ext}",
    "maho-server"
]
mahoc_compiler = [
    "{toolchain_root}/compiler/{version}"
]
server_manager = [
    "{toolchain_root}/server/server-manager{exe_ext}",
    "server-manager"
]
il2llvmir = ["./il2llvmir", "il2llvmir"]
llvm_opt = ["opt", "/usr/bin/opt"]
llvm_clang = ["clang", "/usr/bin/clang"]

[build]
default_target_dir = "target"
default_bin_dir = "bin"
use_compiler_server = true

[templates]
bin_template = "Name: `"{project_name}`"\nOutputType: bin\nEntryFile: `"src/Program.mh`"\nImplicitTopLevel: true\n"
lib_template = "Name: `"{project_name}`"\nOutputType: lib\nEntryFile: `"src/Lib.mh`"\nImplicitTopLevel: false\n"
bin_source_path = "src/Program.mh"
bin_source = "println(`"Hello from {project_name}!`");\n"
lib_source_path = "src/Lib.mh"
lib_source = "public struct {module_name};\n"
workspace_template = "Name: `"{workspace_name}`"\nVersion: `"0.1.0`"\nToolchainVersion: `"{toolchain_version}`"\n\nMembers: []\n"
workspace_root_template = "Name: `"{workspace_name}`"\nRoot: true\nVersion: `"0.1.0`"\nToolchainVersion: `"{toolchain_version}`"\n\nMembers: []\nTargetDirectory: `"target`"\nBinDirectory: `"bin`"\n"
gitignore = "target/\nbin/\nobj/\n"
"@
    Set-Content -Path (Join-Path $releaseDir "miryo.config") -Value $releaseConfig

    $tarPath = Join-Path $releaseDir "maho-$cliVer-src.tar.gz"
    git -C $RepoRoot archive --format=tar.gz --prefix="maho-$cliVer/" -o $tarPath HEAD
    $srcSha = (Get-FileHash -Algorithm SHA256 $tarPath).Hash.ToLowerInvariant()

    $manifestJson = @"
{
  "schemaVersion": 1,
  "name": "maho-toolchain",
  "version": "$cliVer",
  "layoutVersion": "$layoutVersion",
  "miryoVersion": "$cliVer",
  "source": {
    "type": "tarball",
    "url": "https://github.com/Luserus/maho/releases/download/v$cliVer/maho-$cliVer-src.tar.gz",
    "sha256": "$srcSha"
  },
  "components": {
    "maho-compiler": {
      "version": "$cliVer",
      "checks": [{ "command": "dotnet", "args": ["--version"], "minVersion": "11.0" }],
      "steps": [{ "command": "dotnet", "args": ["publish", "src/Maho/Maho.csproj", "-c", "{config}", "-o", "{stage}/maho/compiler/{layoutVersion}", "--nologo", "-v", "q"] }],
      "installPath": "maho/compiler/{layoutVersion}",
      "cleanupPatterns": ["*.pdb"],
      "manifest": { "file": "manifest.json", "content": { "id": "maho-compiler", "version": "{version}", "layoutVersion": "{layoutVersion}", "assembly": "Maho.dll" } }
    },
    "mahoc": {
      "version": "$cliVer",
      "dependsOn": ["maho-compiler"],
      "checks": [{ "command": "dotnet", "args": ["--version"], "minVersion": "11.0" }],
      "steps": [{ "command": "dotnet", "args": ["publish", "src/MahoCli/MahoCli.csproj", "-c", "{config}", "-r", "{rid}", "-o", "{stage}/maho/tools/{layoutVersion}", "--nologo", "-v", "q"] }],
      "installPath": "maho/tools/{layoutVersion}",
      "cleanupPatterns": ["*.pdb"],
      "shims": ["mahoc"]
    },
    "maho-server": {
      "version": "$cliVer",
      "dependsOn": ["maho-compiler"],
      "checks": [{ "command": "dotnet", "args": ["--version"], "minVersion": "11.0" }],
      "steps": [{ "command": "dotnet", "args": ["publish", "src/MahoServerHost/MahoServerHost.csproj", "-c", "{config}", "-r", "{rid}", "-o", "{stage}/maho/tools/{layoutVersion}", "--nologo", "-v", "q"] }],
      "installPath": "maho/tools/{layoutVersion}",
      "cleanupPatterns": ["*.pdb"],
      "shims": ["maho-server"]
    },
    "server-manager": {
      "version": "$cliVer",
      "checks": [{ "command": "dotnet", "args": ["--version"], "minVersion": "11.0" }],
      "steps": [{ "command": "dotnet", "args": ["publish", "src/MahoServerManager/MahoServerManager.csproj", "-c", "{config}", "-r", "{rid}", "-o", "{stage}/maho/server", "--nologo", "-v", "q"] }],
      "installPath": "maho/server",
      "cleanupPatterns": ["*.pdb"],
      "manifest": { "file": "server-manager.manifest.json", "content": { "id": "server-manager", "version": "{version}", "layoutVersion": "{layoutVersion}", "executable": "server-manager{exeExt}" } }
    },
    "miryo-update": {
      "version": "$cliVer",
      "checks": [{ "command": "dotnet", "args": ["--version"], "minVersion": "11.0" }],
      "steps": [{ "command": "dotnet", "args": ["publish", "src/MiryoUpdate/MiryoUpdate.csproj", "-c", "{config}", "-r", "{rid}", "-o", "{stage}/miryo", "--nologo", "-v", "q"] }],
      "installPath": "miryo",
      "cleanupPatterns": ["*.pdb"]
    },
    "miryo": {
      "version": "$cliVer",
      "dependsOn": ["miryo-update"],
      "checks": [{ "command": "dotnet", "args": ["--version"], "minVersion": "11.0" }],
      "steps": [{ "command": "dotnet", "args": ["publish", "src/Miryo/Miryo.csproj", "-c", "{config}", "-r", "{rid}", "-o", "{stage}/miryo", "--nologo", "-v", "q"] }],
      "installPath": "miryo",
      "cleanupPatterns": ["*.pdb"]
    }
  },
  "bundles": {
    "sdk": {
      "components": ["maho-compiler", "mahoc", "maho-server", "server-manager"],
      "installPath": "maho",
      "manifest": { "file": "manifest.json", "content": { "id": "maho-sdk", "version": "{version}", "layoutVersion": "{layoutVersion}", "platform": "{rid}" } }
    },
    "tools": { "components": ["mahoc", "maho-server", "server-manager"] },
    "all": { "components": ["sdk", "miryo-update", "miryo"] }
  }
}
"@
    Set-Content -Path (Join-Path $releaseDir "toolchain.build.json") -Value $manifestJson

    $sums = Get-ChildItem -File $releaseDir | Sort-Object Name | ForEach-Object {
        $h = (Get-FileHash -Algorithm SHA256 $_.FullName).Hash.ToLowerInvariant()
        "$h  $($_.Name)"
    }
    Set-Content -Path (Join-Path $releaseDir "SHA256SUMS.txt") -Value $sums

    Write-Host ""
    Write-Host "Release assets ready in $releaseDir." -ForegroundColor Green
    if ($SingleFile) {
        Write-Host "Note: NativeAOT (-SingleFile) was used for host ($hostRid); cross-OS targets used self-contained single-file."
        Write-Host "      Use .github/workflows/release.yml to build NativeAOT binaries on every OS natively."
    }
}
elseif ($All) {
    $platforms = @("linux-x64", "linux-arm64", "win-x64", "osx-x64", "osx-arm64")

    Write-Host "==> Building Maho toolchain for all major platforms..." -ForegroundColor Cyan

    foreach ($rid in $platforms) {
        Write-Host "  -> Publishing for $rid..."
        $platformDir = Join-Path $BinDir $rid
        Publish-Target $rid $platformDir
    }

    Write-Host "  -> Publishing for host platform into $BinDir..."
    Publish-Target $hostRid $BinDir

    $hostMiryo = Find-Binary (Join-Path $BinDir "miryo") "miryo"
    $hostMahoc = Find-Binary (Join-Path $BinDir "maho\tools\$layoutVersion") "mahoc"
    $hostServer = Find-Binary (Join-Path $BinDir "maho\tools\$layoutVersion") "maho-server"
    $hostServerMgr = Find-Binary (Join-Path $BinDir "maho\server") "server-manager"
    $hostEishoDump = Find-Binary (Join-Path $BinDir "eisho\tools") "eisho-dump"
    $hostEil2LlvmIr = Find-Binary (Join-Path $BinDir "eisho\tools") "eil2llvmir"

    Write-Host ""
    Write-Host "Maho toolchain successfully built for all major platforms:"
    Write-Host "  miryo:          $hostMiryo"
    Write-Host "  mahoc:          $hostMahoc"
    Write-Host "  maho-server:    $hostServer"
    Write-Host "  server-manager: $hostServerMgr"
    Write-Host "  eisho-dump:     $hostEishoDump"
    Write-Host "  eil2llvmir:     $hostEil2LlvmIr"
    Write-Host "  Layout:         $BinDir (maho\, miryo\, and eisho\)"
}
elseif ($Platform) {
    $normRid = Normalize-Rid $Platform
    Write-Host "==> Building Maho toolchain for platform '$normRid'..." -ForegroundColor Cyan
    $targetDir = Join-Path $BinDir $normRid
    Publish-Target $normRid $targetDir

    $miryoBin = Find-Binary (Join-Path $targetDir "miryo") "miryo"
    $mahocBin = Find-Binary (Join-Path $targetDir "maho\tools\$layoutVersion") "mahoc"
    $serverBin = Find-Binary (Join-Path $targetDir "maho\tools\$layoutVersion") "maho-server"
    $serverMgrBin = Find-Binary (Join-Path $targetDir "maho\server") "server-manager"
    $eishoDumpBin = Find-Binary (Join-Path $targetDir "eisho\tools") "eisho-dump"
    $eil2LlvmIrBin = Find-Binary (Join-Path $targetDir "eisho\tools") "eil2llvmir"

    Write-Host ""
    Write-Host "Maho toolchain successfully built for $normRid:"
    Write-Host "  miryo:          $miryoBin"
    Write-Host "  mahoc:          $mahocBin"
    Write-Host "  maho-server:    $serverBin"
    Write-Host "  server-manager: $serverMgrBin"
    Write-Host "  eisho-dump:     $eishoDumpBin"
    Write-Host "  eil2llvmir:     $eil2LlvmIrBin"
    Write-Host "  Layout:         $targetDir (maho\, miryo\, and eisho\)"
}
else {
    Write-Host "==> Building Maho toolchain for host platform ($hostRid)..." -ForegroundColor Cyan
    Publish-Target $hostRid $BinDir

    $miryoBin = Find-Binary (Join-Path $BinDir "miryo") "miryo"
    $mahocBin = Find-Binary (Join-Path $BinDir "maho\tools\$layoutVersion") "mahoc"
    $serverBin = Find-Binary (Join-Path $BinDir "maho\tools\$layoutVersion") "maho-server"
    $serverMgrBin = Find-Binary (Join-Path $BinDir "maho\server") "server-manager"
    $eishoDumpBin = Find-Binary (Join-Path $BinDir "eisho\tools") "eisho-dump"
    $eil2LlvmIrBin = Find-Binary (Join-Path $BinDir "eisho\tools") "eil2llvmir"

    Write-Host ""
    Write-Host "Maho toolchain successfully built:"
    Write-Host "  miryo:          $miryoBin"
    Write-Host "  mahoc:          $mahocBin"
    Write-Host "  maho-server:    $serverBin"
    Write-Host "  server-manager: $serverMgrBin"
    Write-Host "  eisho-dump:     $eishoDumpBin"
    Write-Host "  eil2llvmir:     $eil2LlvmIrBin"
    Write-Host "  Layout:         $BinDir (maho\, miryo\, and eisho\)"
}

# Stop any running compiler server daemons so subsequent commands immediately use the newly built binaries
if (Test-Path $miryoBin) {
    & $miryoBin compiler-server shutdown 2>$null | Out-Null
}

if ($Install) {
    $targetHome = if ($env:MAHO_HOME) { $env:MAHO_HOME } else { Join-Path $HOME ".maho" }
    Write-Host "==> Installing Maho toolchain to $targetHome..." -ForegroundColor Green
    Copy-Item -Recurse -Force (Join-Path $BinDir "maho\*") $targetHome
    $targetBin = Join-Path $targetHome "bin"
    if (-not (Test-Path $targetBin)) { New-Item -ItemType Directory -Path $targetBin -Force | Out-Null }
    Copy-Item -Recurse -Force (Join-Path $BinDir "miryo\*") $targetBin
    Write-Host "Installation complete! Add '$targetHome\bin' and '$targetHome\shims' to your PATH." -ForegroundColor Green
}
