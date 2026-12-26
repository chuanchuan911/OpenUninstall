#Requires -Version 7.2
param(
    [string]$Package = 'dist/OpenUninstall',
    [ValidateRange(1, 10)][int]$Pairs = 5,
    [switch]$InterleaveProfiles
)
$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'Requires the Windows host' }
$exe = Get-Item -LiteralPath (Join-Path $Package 'OpenUninstall.exe')
$assembly = Get-Item -LiteralPath (Join-Path $Package 'OpenUninstall.dll')
$outDir = Get-Item -LiteralPath 'out'
foreach ($item in @($outDir, $exe.Directory, $exe, $assembly)) {
    if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Unexpected link' }
}
$run = [guid]::NewGuid().ToString('N')
$root = New-Item -ItemType Directory -Path (Join-Path $outDir.FullName "startup-$run")
$hosts = @{}
foreach ($item in @($exe, $assembly)) {
    $hosts[$item.Name] = (Get-FileHash -LiteralPath $item.FullName -Algorithm SHA256).Hash
}
Write-Host "Local startup evidence directory: $($root.FullName)"
$rows = [Collections.Generic.List[object]]::new()
$profiles = @{}
for ($step = 0; $step -lt 2 * $Pairs; $step++) {
    if ($InterleaveProfiles) {
        $pair = 1 + $step % $Pairs
        $mode = if ($step -lt $Pairs) { 'fresh' } else { 'reuse' }
    } else {
        $pair = 1 + [int][Math]::Floor($step / 2)
        $mode = if ($step % 2 -eq 0) { 'fresh' } else { 'reuse' }
    }
    if ($mode -eq 'fresh') {
        $profiles[$pair] = New-Item -ItemType Directory -Path (Join-Path $root.FullName "profile-$pair")
    }
    $profile = Get-Item -LiteralPath $profiles[$pair].FullName
    if ($profile.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Unexpected profile link' }
    $info = [Diagnostics.ProcessStartInfo]::new($exe.FullName)
    $info.UseShellExecute = $false
    $info.WindowStyle = 'Hidden'
    $info.CreateNoWindow = $true
    $info.WorkingDirectory = $profile.FullName
    foreach ($arg in '--offscreen', '--view', 'apps', '--theme', 'obsidian', '--size', '1220x780',
                     '--query', "OU_NoResult_$run", '--delay', '500') {
        $info.ArgumentList.Add($arg)
    }
    foreach ($kind in 'DATA', 'TRASH', 'BACKUP', 'LOGS') {
        $info.Environment["OU_" + $kind + "_ROOT"] = Join-Path $profile.FullName $kind
    }
    $info.Environment.Remove('OU_DEV_URL') | Out-Null
    $info.Environment.Remove('WEBVIEW2_USER_DATA_FOLDER') | Out-Null
    # Each run starts a new process. First idle measures WPF only. The normal
    # preview exit requires all three startup responses plus the specified delay.
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $p = [Diagnostics.Process]::Start($info)
    try {
        if (!$p.WaitForInputIdle(30000)) { throw 'WPF did not reach input idle' }
        $idle = $timer.ElapsedMilliseconds
        if (!$p.WaitForExit(90000)) { throw 'Read-only preview did not exit' }
        $timer.Stop()
        if ($p.ExitCode -ne 0) { throw "Preview failed with exit code $($p.ExitCode)" }
    } finally { $p.Dispose() }
    if (Test-Path -LiteralPath (Join-Path $profile.FullName 'LOGS/crash.log')) {
        throw 'Unexpected host exception'
    }
    if (!(Test-Path -LiteralPath (Join-Path $profile.FullName 'DATA/webview2-preview') -PathType Container)) {
        throw 'Preview profile missing'
    }
    $row = [ordered]@{ pair = $pair; profile = $mode; inputIdleMs = $idle; exitMs = $timer.ElapsedMilliseconds }
    $rows.Add($row)
    $row | ConvertTo-Json -Compress | Add-Content -LiteralPath (Join-Path $root.FullName 'startup.ndjson') -Encoding utf8NoBOM
    Write-Host "$pair $mode idle $idle ms, exit $($timer.ElapsedMilliseconds) ms"
}
foreach ($item in @($exe, $assembly)) {
    if ((Get-FileHash -LiteralPath $item.FullName -Algorithm SHA256).Hash -ne $hosts[$item.Name]) {
        throw 'Host changed during measurement'
    }
}
[ordered]@{ hostSha256 = $hosts; delayMs = 500; interleaved = $InterleaveProfiles.IsPresent; samples = $rows } | ConvertTo-Json -Depth 5 |
    Set-Content -LiteralPath (Join-Path $root.FullName 'startup.json') -Encoding utf8NoBOM
