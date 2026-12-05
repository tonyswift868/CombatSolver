param([Parameter(Mandatory)][string]$Trial, [switch]$CorporaOnly, [switch]$FieldOnly)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath $Trial).Path
$scratch = (Resolve-Path -LiteralPath 'D:/Kristina-scratch/tmp/559F扩宽保底').Path
if (!$root.StartsWith($scratch + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase) -or
    !(Test-Path -LiteralPath "$root/prepared.json" -PathType Leaf)) { throw 'Trial must be prepared under the 559F scratch directory' }
$memory = Get-CimInstance Win32_OperatingSystem
if ([Math]::Min($memory.FreePhysicalMemory, $memory.FreeVirtualMemory) -lt 2GB/1KB) { throw 'Build requires 2 GiB available physical and commit memory' }
$before = @([Environment]::GetEnvironmentVariable('Path','User'), [Environment]::GetEnvironmentVariable('Path','Machine'))
New-Item -ItemType Directory -Path "$root/build-env", "$root/build-env/temp", "$root/build-env/local", "$root/build-env/roaming" | Out-Null
$env:TEMP = "$root/build-env/temp"
$env:TMP = $env:TEMP
$env:APPDATA = "$root/build-env/roaming"
$env:LOCALAPPDATA = "$root/build-env/local"
$env:DOTNET_ROOT = 'D:/Kristina-tools/dotnet9'
$env:DOTNET_CLI_HOME = "$root/build-env"
$env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = 'false'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$env:DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE = 'true'
$env:DOTNET_NOLOGO = '1'
$env:MSBuildEnableWorkloadResolver = 'false'
$env:MSBUILDDISABLENODEREUSE = '1'
$env:NUGET_PACKAGES = "$root/build-env/nuget"
$env:NUGET_HTTP_CACHE_PATH = "$root/build-env/http"
$env:NUGET_PLUGINS_CACHE_PATH = "$root/build-env/plugins"
'<configuration><packageSources><clear /><add key="559-offline" value="D:/Kristina-tools/CombatSolver/.local/tool-tasks/559/cache" /></packageSources></configuration>' |
    Set-Content -LiteralPath "$root/build-env/NuGet.Config"
$game = "$root/package/build/game"
$ritsu = "$root/package/build/ritsu"
$baseline = 'D:/Kristina-office/pkg-9/_bench/559终合/产物/CombatSolver.dll'
if ((Get-FileHash -LiteralPath $baseline).Hash -cne '78BF0693DB49EF0ADF7A713E0744FC19222A9DB69BE425705766E2884B0BFD33') {
    throw 'Baseline solver SHA-256 mismatch'
}
$common = @('build', '-c', 'Release', '-m:1', '--disable-build-servers', '-p:UseSharedCompilation=false', '-p:NuGetAudit=false',
    "-p:RestoreConfigFile=$root/build-env/NuGet.Config")
$references = @("-p:CombatSolverRepositoryRoot=$root/baseline-source", "-p:SteamRoot=$root/build-env", "-p:Sts2Dir=$game", "-p:Sts2DataDir=$game",
    "-p:RitsuWorkshopRoot=$ritsu", "-p:RitsuLibDir=$ritsu/compat/0.114.0", "-p:CombatSolverDll=$baseline")
try {
    if ($FieldOnly) {
        & "$env:DOTNET_ROOT/dotnet.exe" @common @references "$root/field-source/OfflineSearchHarness.csproj" `
            -p:StartupObject=OfflineSearchHarness.Attribution559E -o "$root/field-bin" *> "$root/build-field.log"
        if ($LASTEXITCODE) { Get-Content -LiteralPath "$root/build-field.log"; exit $LASTEXITCODE }
        Get-FileHash -LiteralPath "$root/field-bin/OfflineSearchHarness.dll" | Format-Table -AutoSize
        return
    }
    & "$env:DOTNET_ROOT/dotnet.exe" @common @references "$root/baseline-source/tools/search/OfflineSearchHarness/OfflineSearchHarness.csproj" `
        -o "$root/corpora-bin" *> "$root/build-corpora.log"
    if ($LASTEXITCODE) { Get-Content -LiteralPath "$root/build-corpora.log"; exit $LASTEXITCODE }
    $built = @("$root/corpora-bin/OfflineSearchHarness.dll")
    if (!$CorporaOnly) {
        & "$env:DOTNET_ROOT/dotnet.exe" @common "$root/cd-source/Probe.csproj" -o "$root/cd-bin" *> "$root/build-cd.log"
        if ($LASTEXITCODE) { Get-Content -LiteralPath "$root/build-cd.log"; exit $LASTEXITCODE }
        $built += "$root/cd-bin/Probe.dll"
    }
    Get-FileHash -LiteralPath $built | Format-Table -AutoSize
} finally {
    if ($before[0] -cne [Environment]::GetEnvironmentVariable('Path','User') -or
        $before[1] -cne [Environment]::GetEnvironmentVariable('Path','Machine')) { throw 'Permanent PATH changed' }
}
