param(
    [Parameter(Mandatory)][string]$Output,
    [ValidateRange(1,120)][int]$Samples = 1,
    [ValidateRange(1,15)][int]$IntervalSeconds = 10
)
$ErrorActionPreference = 'Stop'
if (Test-Path -LiteralPath $Output) { throw 'Output file already exists' }
for ($sample = 1; $sample -le $Samples; $sample++) {
    $memory = Get-CimInstance Win32_OperatingSystem
    $physical = [long]$memory.FreePhysicalMemory * 1KB
    $commit = [long]$memory.FreeVirtualMemory * 1KB
    $rawAvailable = [Math]::Min($physical, $commit)
    [ordered]@{
        utc = (Get-Date).ToUniversalTime().ToString('o')
        physical_bytes = $physical
        commit_bytes = $commit
        raw_preflight_2GiB = $rawAvailable -gt 5GB
        raw_preflight_4GiB = $rawAvailable -gt 7GB
        host_started = $false
    } | ConvertTo-Json -Compress | Add-Content -LiteralPath $Output -Encoding utf8
    if ($sample -lt $Samples) { Start-Sleep -Seconds $IntervalSeconds }
}
