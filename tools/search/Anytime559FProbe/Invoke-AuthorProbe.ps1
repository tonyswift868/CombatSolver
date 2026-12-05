param(
    [Parameter(Mandatory)][string]$Trial,
    [Parameter(Mandatory)][string]$Worktree
)
$ErrorActionPreference='Stop'
$before = @([Environment]::GetEnvironmentVariable('Path','User'),[Environment]::GetEnvironmentVariable('Path','Machine'))
$m=Get-CimInstance Win32_OperatingSystem
if ([Math]::Min($m.FreePhysicalMemory,$m.FreeVirtualMemory) -lt 2GB/1KB) { throw 'Build requires both margins to be at least 2 GiB' }
$trialRoot = (Resolve-Path -LiteralPath 'D:/Kristina-scratch/tmp/559F扩宽保底').Path
$target = [IO.Path]::GetFullPath($Trial)
if (!$target.StartsWith($trialRoot + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Trial must be a fresh child of the 559F temporary directory'
}
if (Test-Path -LiteralPath $target) { throw 'Trial directory already exists' }
New-Item -ItemType Directory -Path $target,"$target/src","$target/temp","$target/local","$target/roaming" | Out-Null
$resolved = (git -C $Worktree rev-parse 'v1.0.7^{commit}').Trim()
if ($resolved -cne '5b5e2768ff576c41dcc1a690e4ece348d91be1b7') { throw "Unexpected author tag $resolved" }
$tagTree = (git -C $Worktree rev-parse 'v1.0.7^{tree}').Trim()
git -C $Worktree archive --format=zip "--output=$target/source.zip" $resolved
if ($LASTEXITCODE) { throw 'git archive failed' }
Expand-Archive -LiteralPath "$target/source.zip" -DestinationPath "$target/src"
$env:TEMP = "$target/temp"
$env:TMP = $env:TEMP
$env:APPDATA = "$target/roaming"
$env:LOCALAPPDATA = "$target/local"
$env:DOTNET_ROOT = 'D:/Kristina-tools/dotnet9'
$env:DOTNET_CLI_HOME = "$target/dotnet"
$env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = 'false'
$env:DOTNET_CLI_TELEMETRY_OPTOUT='1'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE='false'
$env:DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE='true'
$env:DOTNET_NOLOGO='1'
$env:MSBUILDEnableWorkloadResolver='false'
$env:MSBUILDDISABLENODEREUSE='1'
$env:NUGET_PACKAGES = "$target/packages"
$env:NUGET_HTTP_CACHE_PATH = "$target/http"
$env:NUGET_PLUGINS_CACHE_PATH = "$target/plugins"
$dotnet = "$env:DOTNET_ROOT/dotnet.exe"
$runtime = 'D:/Kristina-tools/sts2-network-replay/v902-2/runtime/runtime'
$cache = 'D:/Kristina-tools/CombatSolver/.local/tool-tasks/559/cache'
$game = "$runtime/game"
$ritsu = "$runtime/ritsu"
"<configuration><packageSources><clear /><add key='offline' value='$cache' /></packageSources></configuration>" | Set-Content -LiteralPath "$target/NuGet.Config"
$common = @('build','-c','Release','-m:1','--disable-build-servers','-p:UseSharedCompilation=false','-p:NuGetAudit=false',"-p:RestoreConfigFile=$target/NuGet.Config")
"author=$resolved tree=$tagTree archive=$((Get-FileHash -LiteralPath "$target/source.zip").Hash)" | Set-Content -LiteralPath "$target/provenance.txt"
try {
    & $dotnet @common "$target/src/CombatSolver.csproj" "-p:SourceRevisionId=$resolved" "-p:Sts2Dir=$game" "-p:Sts2DataDir=$game" "-p:SteamRoot=$target" "-p:RitsuWorkshopRoot=$ritsu" "-p:RitsuLibDir=$ritsu/compat/0.114.0" -p:CopyModOnBuild=false -p:StageRustCombatKernelEnabled=false -o "$target/solver" *> "$target/author-build.log"
    if ($LASTEXITCODE) { Get-Content -LiteralPath "$target/author-build.log"; exit $LASTEXITCODE }
    "sha256=$((Get-FileHash -LiteralPath "$target/solver/CombatSolver.dll").Hash)" | Add-Content -LiteralPath "$target/provenance.txt"
    & $dotnet @common "$PSScriptRoot/Probe.csproj" -p:ProofLane=Author "-p:SolverDll=$target/solver/CombatSolver.dll" "-p:GameBin=$game" "-p:RitsuDll=$ritsu/compat/0.114.0/STS2-RitsuLib.dll" "-p:BaseIntermediateOutputPath=$target/probe-obj/" -o "$target/bin" *> "$target/probe-build.log"
    if ($LASTEXITCODE) { Get-Content -LiteralPath "$target/probe-build.log"; exit $LASTEXITCODE }
    & $dotnet "$target/bin/OfflineSearchHarness.dll" *> "$target/probe.txt"
    $code = $LASTEXITCODE
    Get-Content -LiteralPath "$target/provenance.txt","$target/probe.txt"
    exit $code
} finally {
    if ($before[0] -cne [Environment]::GetEnvironmentVariable('Path','User') -or $before[1] -cne [Environment]::GetEnvironmentVariable('Path','Machine')) { throw 'Permanent PATH changed' }
}
