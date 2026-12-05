param(
    [Parameter(Mandatory)][string]$Trial,
    [switch]$Candidate,
    [string]$SolverDll = 'D:/Kristina-office/pkg-9/_bench/559终合/产物/CombatSolver.dll',
    [string]$SolverSha256 = '78BF0693DB49EF0ADF7A713E0744FC19222A9DB69BE425705766E2884B0BFD33'
)
$ErrorActionPreference = 'Stop'
$memory = Get-CimInstance Win32_OperatingSystem
if ([Math]::Min($memory.FreePhysicalMemory,$memory.FreeVirtualMemory) -lt 2GB/1KB) {
    throw 'Build requires 2 GiB available physical and commit memory'
}
if ((Get-FileHash -LiteralPath $SolverDll).Hash -cne $SolverSha256) {
    throw 'Solver build SHA-256 mismatch'
}
$trialRoot = (Resolve-Path -LiteralPath 'D:/Kristina-scratch/tmp/559F扩宽保底').Path
$target = [IO.Path]::GetFullPath($Trial)
if (!$target.StartsWith($trialRoot + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Trial must be a fresh child of the 559F temporary directory'
}
if (Test-Path -LiteralPath $target) { throw 'Trial directory already exists' }
New-Item -ItemType Directory -Path $target,"$target/temp","$target/local","$target/roaming" | Out-Null
$env:TEMP = "$target/temp"
$env:TMP = $env:TEMP
$env:APPDATA = "$target/roaming"
$env:LOCALAPPDATA = "$target/local"
$env:DOTNET_ROOT = 'D:/Kristina-tools/dotnet9'
$env:DOTNET_CLI_HOME = "$target/dotnet"
$env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = 'false'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$env:DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE = 'true'
$env:DOTNET_NOLOGO = '1'
$env:MSBuildEnableWorkloadResolver = 'false'
$env:MSBUILDDISABLENODEREUSE = '1'
$env:NUGET_PACKAGES = "$target/packages"
$env:NUGET_HTTP_CACHE_PATH = "$target/http"
$env:NUGET_PLUGINS_CACHE_PATH = "$target/plugins"
$dotnet = "$env:DOTNET_ROOT/dotnet.exe"
$runtime = 'D:/Kristina-tools/sts2-network-replay/v902-2/runtime/runtime'
$gameBin = "$runtime/game"
$ritsuDll = "$runtime/ritsu/compat/0.114.0/STS2-RitsuLib.dll"
if ((Get-FileHash -LiteralPath "$gameBin/sts2.dll").Hash -cne 'DDCEB87905B6096DEB7BE975922E24A53992453675DF26DF545B1C46B1826C5D') {
    throw 'sts2 reference SHA-256 mismatch'
}
'<configuration><packageSources><clear /></packageSources></configuration>' | Set-Content -LiteralPath "$target/NuGet.Config"
$permanentPath = @([Environment]::GetEnvironmentVariable('Path','User'),[Environment]::GetEnvironmentVariable('Path','Machine'))
try {
    $proofLane = if ($Candidate) { 'Candidate' } else { 'Terminal' }
    & $dotnet build "$PSScriptRoot/Probe.csproj" "-p:ProofLane=$proofLane" -c Release -m:1 --disable-build-servers "-p:SolverDll=$SolverDll" "-p:GameBin=$gameBin" "-p:RitsuDll=$ritsuDll" "-p:RestoreConfigFile=$target/NuGet.Config" "-p:BaseIntermediateOutputPath=$target/obj/" -p:NuGetAudit=false -p:UseSharedCompilation=false -o "$target/bin" *> "$target/build.log"
    if ($LASTEXITCODE) { Get-Content -LiteralPath "$target/build.log"; exit $LASTEXITCODE }
    & $dotnet "$target/bin/OfflineSearchHarness.dll" 'D:/Kristina-office/尖塔教学/求解器毛病/MJ2CS1U2PWTN-F48-加药反而更差/路线文件' 'D:/Kristina-office/_next/求解器带药多掉血-1205/路线文件' "$target/cache" *> "$target/probe.jsonl"
    $code = $LASTEXITCODE
    Get-Content -LiteralPath "$target/probe.jsonl"
    exit $code
} finally {
    if ($permanentPath[0] -cne [Environment]::GetEnvironmentVariable('Path','User') -or
        $permanentPath[1] -cne [Environment]::GetEnvironmentVariable('Path','Machine')) { throw 'Permanent PATH changed' }
}
