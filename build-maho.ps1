<#
.SYNOPSIS
    Build script for the Maho toolchain (miryo, mahoc, Maho) and Eisho runtime tools.

.DESCRIPTION
    Compiles the toolchain into bin\ with unified miryo\, maho\, shims\ and independent eisho\ layouts.

.PARAMETER All
    Compiles for all major platforms (linux-x64, linux-arm64, win-x64, osx-x64, osx-arm64).

.PARAMETER Platform
    Compiles for a specific platform target (e.g. linux-arm64, win-x64, osx-arm64).

.PARAMETER SingleFile
    Produces self-contained trimmed NativeAOT executables (no bundled .NET runtime, no JIT).

.PARAMETER Debug
    Builds with Debug configuration and emits PDB symbol files.

.PARAMETER Install
    Installs built toolchain into ~/.miryo and ~/.eisho.
#>

[CmdletBinding()]
param(
    [Alias("a")]
    [switch]$All,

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
$EishoCodecProject = Join-Path $RepoRoot "src\EishoCodec\EishoCodec.csproj"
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
    if ([System.Runtime.InteropServices.RuntimeInformation]::IsOSPlatform([System.Runtime.InteropServices.OSPlatform]::Windows)) { return "win-$arch" }
    if ([System.Runtime.InteropServices.RuntimeInformation]::IsOSPlatform([System.Runtime.InteropServices.OSPlatform]::OSX)) { return "osx-$arch" }
    return "linux-$arch"
}

function Find-Binary([string]$dir, [string]$name = "mahoc") {
    $exePath = Join-Path $dir "$name.exe"
    $unixPath = Join-Path $dir $name
    if (Test-Path $exePath) { return $exePath }
    if (Test-Path $unixPath) { return $unixPath }
    return $exePath
}

function Remove-IntermediateRidBin([string]$projFile, [string]$config, [string]$rid) {
    if ($SingleFile -and $rid) {
        $projBinConfig = Join-Path (Split-Path -Parent $projFile) "bin\$config"
        if (Test-Path $projBinConfig) {
            Get-ChildItem -Path $projBinConfig -Directory -ErrorAction SilentlyContinue | ForEach-Object {
                $ridDir = Join-Path $_.FullName $rid
                if (Test-Path $ridDir) { Remove-Item -Recurse -Force $ridDir -ErrorAction SilentlyContinue }
            }
        }
    }
}

function Publish-Target([string]$rid, [string]$outDir) {
    $config = if ($Debug) { "Debug" } else { "Release" }
    $toolVersion = (Select-String -Path $CliProject -Pattern "<Version>(.*?)</Version>").Matches.Groups[1].Value.Trim()
    if (-not $toolVersion) { $toolVersion = "0.3.0" }
    $layoutVersion = ($toolVersion -split "\.")[0..1] -join "."
    if (-not $layoutVersion) { $layoutVersion = "0.3" }
    $miryoVersion = (Select-String -Path $MiryoProject -Pattern "<Version>(.*?)</Version>").Matches.Groups[1].Value.Trim()
    if (-not $miryoVersion) { $miryoVersion = "0.3.0" }
    $eishoVersion = (Select-String -Path $EishoDumpProject -Pattern "<Version>(.*?)</Version>").Matches.Groups[1].Value.Trim()
    if (-not $eishoVersion) { $eishoVersion = "0.1.0" }
    $eishoLayout = ($eishoVersion -split "\.")[0..1] -join "."
    if (-not $eishoLayout) { $eishoLayout = "0.1" }

    $baseArgs = if ($Debug) { @("-p:DebugType=portable", "-p:GenerateDependencyFile=true") } else { @("-p:DebugType=None", "-p:GenerateDependencyFile=false") }
    $binArgs = @($baseArgs)
    $toolsArgs = @($baseArgs)
    $serverMgrArgs = @($baseArgs)

    if ($SingleFile) {
        $currentHostRid = Get-HostRid
        if ($rid -ne $currentHostRid) {
            throw "NativeAOT (-SingleFile) currently requires target RID '$rid' to match host RID '$currentHostRid'."
        }
        $aotArgs = @("-r", $rid, "--self-contained", "-p:PublishAot=true", "-p:TrimMode=full", "-p:OptimizationPreference=Speed", "-p:InvariantGlobalization=true", "-p:StripSymbols=true", "-p:UseSystemResourceKeys=true")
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
    $shimsDir = Join-Path $outDir "shims"
    $eishoDir = Join-Path $outDir "eisho"
    $eishoToolsDir = Join-Path $eishoDir "tools\v$eishoLayout"
    $eishoCodecDir = Join-Path $eishoDir "codec\v$eishoLayout"
    $eishoShimsDir = Join-Path $eishoDir "shims"
    $toolsDir = Join-Path $mahoDir "tools\v$layoutVersion"
    $compilerDir = Join-Path $mahoDir "compiler\v$layoutVersion"
    $serverDir = Join-Path $mahoDir "server"

    # Remove legacy layout directories if present
    foreach ($legacy in @((Join-Path $mahoDir "tools\v0.2"), (Join-Path $mahoDir "compiler\v0.2"), (Join-Path $mahoDir "shims"))) {
        if (Test-Path $legacy) { Remove-Item -Recurse -Force $legacy }
    }

    foreach ($d in @($miryoDir, $shimsDir, $toolsDir, $compilerDir, $serverDir, $eishoToolsDir, $eishoCodecDir, $eishoShimsDir)) {
        if (-not (Test-Path $d)) { New-Item -ItemType Directory -Path $d -Force | Out-Null }
    }

    dotnet publish "$MiryoProject" -c $config -o "$miryoDir" @binArgs --nologo -v q
    Remove-IntermediateRidBin $MiryoProject $config $rid
    dotnet publish "$MiryoUpdateProject" -c $config -o "$miryoDir" @binArgs --nologo -v q
    Remove-IntermediateRidBin $MiryoUpdateProject $config $rid
    Set-Content -Path (Join-Path $miryoDir "manifest.json") -Value "{`n  `"version`": `"$miryoVersion`",`n  `"miryo`": `"miryo`",`n  `"miryoUpdate`": `"miryo-update`",`n  `"channel`": `"stable`"`n}"

    dotnet publish "$CliProject" -c $config -o "$toolsDir" @toolsArgs --nologo -v q
    Remove-IntermediateRidBin $CliProject $config $rid
    dotnet publish "$ServerHostProject" -c $config -o "$toolsDir" @toolsArgs --nologo -v q
    Remove-IntermediateRidBin $ServerHostProject $config $rid
    Set-Content -Path (Join-Path $toolsDir "manifest.json") -Value "{`n  `"version`": `"$toolVersion`",`n  `"targetCompilerVersion`": `"$layoutVersion`",`n  `"tools`": { `"mahoc`": `"mahoc`", `"maho-server`": `"maho-server`" }`n}"

    dotnet publish "$MahoProject" -c $config -o "$compilerDir" @baseArgs --nologo -v q
    Set-Content -Path (Join-Path $compilerDir "manifest.json") -Value "{`n  `"version`": `"$toolVersion`",`n  `"assembly`": `"Maho.dll`"`n}"

    dotnet publish "$ServerProject" -c $config -o "$serverDir" @baseArgs --nologo -v q
    dotnet publish "$ServerManagerProject" -c $config -o "$serverDir" @serverMgrArgs --nologo -v q
    Remove-IntermediateRidBin $ServerManagerProject $config $rid
    Set-Content -Path (Join-Path $serverDir "manifest.json") -Value "{`n  `"activeCompilerVersion`": `"$layoutVersion`",`n  `"installedTools`": [`"$layoutVersion`"],`n  `"installedCompilers`": [`"$layoutVersion`"]`n}"

    dotnet publish "$EishoDumpProject" -c $config -o "$eishoToolsDir" @binArgs --nologo -v q
    Remove-IntermediateRidBin $EishoDumpProject $config $rid
    dotnet publish "$Eil2LlvmIrProject" -c $config -o "$eishoToolsDir" @binArgs --nologo -v q
    Remove-IntermediateRidBin $Eil2LlvmIrProject $config $rid
    Set-Content -Path (Join-Path $eishoToolsDir "manifest.json") -Value "{`n  `"version`": `"$eishoVersion`",`n  `"tools`": { `"eisho-dump`": `"eisho-dump`", `"eil2llvmir`": `"eil2llvmir`" }`n}"

    dotnet publish "$EishoCodecProject" -c $config -o "$eishoCodecDir" @baseArgs --nologo -v q
    Set-Content -Path (Join-Path $eishoCodecDir "manifest.json") -Value "{`n  `"version`": `"$eishoVersion`",`n  `"assembly`": `"EishoCodec.dll`"`n}"
    Set-Content -Path (Join-Path $eishoDir "manifest.json") -Value "{`n  `"activeVersion`": `"$eishoLayout`",`n  `"installedVersions`": [`"$eishoLayout`"]`n}"

    # Shims
    if ($rid -like "win-*") {
        Set-Content -Path (Join-Path $shimsDir "miryo.cmd") -Value "@`"%~dp0..\miryo\miryo.exe`" %*"
        Set-Content -Path (Join-Path $shimsDir "miryo-update.cmd") -Value "@`"%~dp0..\miryo\miryo-update.exe`" %*"
        Set-Content -Path (Join-Path $shimsDir "mahoc.cmd") -Value "@`"%~dp0..\maho\tools\v$layoutVersion\mahoc.exe`" %*"
        Set-Content -Path (Join-Path $shimsDir "maho-server.cmd") -Value "@`"%~dp0..\maho\tools\v$layoutVersion\maho-server.exe`" %*"
        Set-Content -Path (Join-Path $shimsDir "server-manager.cmd") -Value "@`"%~dp0..\maho\server\server-manager.exe`" %*"
        Set-Content -Path (Join-Path $eishoShimsDir "eil2llvmir.cmd") -Value "@`"%~dp0..\tools\v$eishoLayout\eil2llvmir.exe`" %*"
        Set-Content -Path (Join-Path $eishoShimsDir "eisho-dump.cmd") -Value "@`"%~dp0..\tools\v$eishoLayout\eisho-dump.exe`" %*"
    }
    else {
        New-Item -ItemType SymbolicLink -Path (Join-Path $shimsDir "miryo") -Target "../miryo/miryo" -Force | Out-Null
        New-Item -ItemType SymbolicLink -Path (Join-Path $shimsDir "miryo-update") -Target "../miryo/miryo-update" -Force | Out-Null
        New-Item -ItemType SymbolicLink -Path (Join-Path $shimsDir "mahoc") -Target "../maho/tools/v$layoutVersion/mahoc" -Force | Out-Null
        New-Item -ItemType SymbolicLink -Path (Join-Path $shimsDir "maho-server") -Target "../maho/tools/v$layoutVersion/maho-server" -Force | Out-Null
        New-Item -ItemType SymbolicLink -Path (Join-Path $shimsDir "server-manager") -Target "../maho/server/server-manager" -Force | Out-Null
        New-Item -ItemType SymbolicLink -Path (Join-Path $eishoShimsDir "eil2llvmir") -Target "../tools/v$eishoLayout/eil2llvmir" -Force | Out-Null
        New-Item -ItemType SymbolicLink -Path (Join-Path $eishoShimsDir "eisho-dump") -Target "../tools/v$eishoLayout/eisho-dump" -Force | Out-Null
    }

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
mahoc = ["../maho/tools/v$layoutVersion/mahoc", "../shims/mahoc", "mahoc"]
mahoc_server = ["../maho/tools/v$layoutVersion/maho-server", "../shims/maho-server", "maho-server"]
mahoc_compiler = ["../maho/compiler/v$layoutVersion"]
server_manager = ["../maho/server/server-manager", "../shims/server-manager", "server-manager"]
eisho_dump = ["../eisho/tools/v$eishoLayout/eisho-dump", "../eisho/shims/eisho-dump", "eisho-dump"]
eil2llvmir = ["../eisho/tools/v$eishoLayout/eil2llvmir", "../eisho/shims/eil2llvmir", "eil2llvmir"]

[templates]
bin_template = "Name: `"{project_name}`"\nOutputType: bin\nEntryFile: `"src/Program.mh`"\nImplicitTopLevel: true\n"
lib_template = "Name: `"{project_name}`"\nOutputType: lib\nEntryFile: `"src/Lib.mh`"\nImplicitTopLevel: false\n"
bin_source_path = "src/Program.mh"
bin_source = "println(`"Hello from {project_name}!`");\n"
lib_source_path = "src/Lib.mh"
lib_source = "public struct {module_name};\n"
workspace_template = "Name: `"{workspace_name}`"\nVersion: `"0.1.0`"\nToolchainVersion: `"{toolchain_version}`"\n\nMembers: []\n"
workspace_root_template = "Name: `"{workspace_name}`"\nRoot: true\nVersion: `"0.1.0`"\nToolchainVersion: `"{toolchain_version}`"\n\nMembers: []\nBinDirectory: `"bin`"\n"
gitignore = "bin/\nobj/\n"
"@
    Set-Content -Path (Join-Path $miryoDir "miryo.config") -Value $configContent

    if (-not $Debug) {
        Get-ChildItem -Path $outDir -Include *.deps.json, *.pdb, *.dbg -Recurse -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue
    }
}

$hostRid = Get-HostRid
if ($All -and $Platform) { throw "Cannot specify both -All and -Platform" }
if (-not (Test-Path $BinDir)) { New-Item -ItemType Directory -Path $BinDir -Force | Out-Null }

if ($All) {
    foreach ($rid in @("linux-x64", "linux-arm64", "win-x64", "osx-x64", "osx-arm64")) {
        Write-Host "  -> Publishing for $rid..."
        Publish-Target $rid (Join-Path $BinDir $rid)
    }
    Publish-Target $hostRid $BinDir
}
elseif ($Platform) {
    Publish-Target $Platform (Join-Path $BinDir $Platform)
}
else {
    Publish-Target $hostRid $BinDir
}

$miryoBin = Find-Binary (Join-Path $BinDir "miryo") "miryo"
if (Test-Path $miryoBin) { & $miryoBin compiler-server shutdown 2>$null | Out-Null }

if ($Install) {
    $miryoHome = if ($env:MIRYO_HOME) { $env:MIRYO_HOME } else { Join-Path $HOME ".miryo" }
    $eishoHome = if ($env:EISHO_HOME) { $env:EISHO_HOME } else { Join-Path $HOME ".eisho" }
    Write-Host "==> Installing Miryo/Maho to $miryoHome and Eisho to $eishoHome..." -ForegroundColor Green
    New-Item -ItemType Directory -Path (Join-Path $miryoHome "miryo"), (Join-Path $miryoHome "maho"), (Join-Path $miryoHome "shims"), $eishoHome -Force | Out-Null
    Copy-Item -Recurse -Force (Join-Path $BinDir "miryo\*") (Join-Path $miryoHome "miryo")
    Copy-Item -Recurse -Force (Join-Path $BinDir "maho\*") (Join-Path $miryoHome "maho")
    Copy-Item -Recurse -Force (Join-Path $BinDir "shims\*") (Join-Path $miryoHome "shims")
    Copy-Item -Recurse -Force (Join-Path $BinDir "eisho\*") $eishoHome
    Write-Host "Installation complete! Add '$miryoHome\shims' and '$eishoHome\shims' to your PATH." -ForegroundColor Green
}
