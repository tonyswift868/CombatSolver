param([Parameter(Mandatory)][string]$Trial)
$ErrorActionPreference = 'Stop'
$scratch = (Resolve-Path -LiteralPath 'D:/Kristina-scratch/tmp/559F扩宽保底').Path
$target = [IO.Path]::GetFullPath($Trial)
if (!$target.StartsWith($scratch + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase) -or (Test-Path -LiteralPath $target)) {
    throw 'Trial must be a new directory under the 559F scratch directory.'
}
$m = Get-CimInstance Win32_OperatingSystem
if ([Math]::Min($m.FreePhysicalMemory, $m.FreeVirtualMemory) -lt 2GB/1KB) { throw 'Insufficient build memory.' }
$repo = (Resolve-Path -LiteralPath "$PSScriptRoot/../../..").Path
$head = (git -C $repo rev-parse HEAD).Trim()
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
$runtime = 'D:/Kristina-tools/sts2-network-replay/v902-2/runtime/runtime'
$game = "$runtime/game"
$ritsu = "$runtime/ritsu"
if ((Get-FileHash -LiteralPath "$game/sts2.dll").Hash -cne 'DDCEB87905B6096DEB7BE975922E24A53992453675DF26DF545B1C46B1826C5D') {
    throw 'sts2 reference SHA-256 mismatch.'
}
'<configuration><packageSources><clear/><add key="559-offline" value="D:/Kristina-tools/CombatSolver/.local/tool-tasks/559/cache"/></packageSources></configuration>' |
    Set-Content -LiteralPath "$target/NuGet.Config"
$before = @([Environment]::GetEnvironmentVariable('Path','User'),[Environment]::GetEnvironmentVariable('Path','Machine'))
& {
    "head=$head"
    git -C $repo status --short
    git -C $repo diff --stat c98f252e -- src
} *> "$target/provenance.txt"
$buildArgs = @('build', "$repo/CombatSolver.csproj", '-c', 'Release', '-m:1', '--disable-build-servers',
    '-p:UseSharedCompilation=false', '-p:NuGetAudit=false', "-p:RestoreConfigFile=$target/NuGet.Config", "-p:SourceRevisionId=$head",
    "-p:SteamRoot=$target", "-p:Sts2Dir=$game", "-p:Sts2DataDir=$game", "-p:RitsuWorkshopRoot=$ritsu", "-p:RitsuLibDir=$ritsu/compat/0.114.0",
    '-p:CopyModOnBuild=false','-p:StageRustCombatKernelEnabled=false','-o',"$target/bin")
try {
    & "$env:DOTNET_ROOT/dotnet.exe" @buildArgs *> "$target/build.log"
    $code = $LASTEXITCODE
    Get-Content -LiteralPath "$target/build.log"
    if (!$code) {
        Get-FileHash -LiteralPath "$target/bin/CombatSolver.dll" | Format-List | Out-String | Add-Content -LiteralPath "$target/provenance.txt"
    }
    exit $code
} finally {
    if ($before[0] -cne [Environment]::GetEnvironmentVariable('Path','User') -or
        $before[1] -cne [Environment]::GetEnvironmentVariable('Path','Machine')) { throw 'Permanent PATH changed.' }
}
