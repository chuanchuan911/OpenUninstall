#Requires -Version 7.2
param(
    [string] $Package = 'dist/OpenUninstall',
    [string] $Output = (Join-Path 'out' ('render-' + [guid]::NewGuid().ToString('N'))),
    [switch] $Smoke
)
$ErrorActionPreference = 'Stop'
if (-not $IsWindows) { throw 'The native host requires Windows' }
Add-Type -AssemblyName System.Drawing
$exe = (Get-Item -LiteralPath (Join-Path $Package 'OpenUninstall.exe')).FullName
if (Test-Path -LiteralPath $Output) { throw 'Choose a new capture directory' }
$root = (New-Item -ItemType Directory -Path $Output).FullName
$run = [guid]::NewGuid().ToString('N')
$marker = 'OU_Render_' + $run
$keyPath = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\' + $marker
$sample = (New-Item -ItemType Directory -Path (Join-Path $root 'sample')).FullName
[IO.File]::WriteAllText((Join-Path $sample 'Uninstall.exe'), 'Inert non-PE fixture for preview only')
$shots = (New-Item -ItemType Directory -Path (Join-Path $root 'screenshots')).FullName
$results = [Collections.Generic.List[object]]::new()
$seen = [Collections.Generic.HashSet[string]]::new()
$fixtureCreated = $false

function Invoke-HostCapture([string]$Theme, [string]$View, [string]$Size = '1220x780', [int]$Zoom = 100) {
    $name = "$Theme-$View-$Size-$Zoom"
    $target = Join-Path $shots "$name.png"
    $info = [Diagnostics.ProcessStartInfo]::new($exe)
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.WindowStyle = 'Hidden'
    $info.WorkingDirectory = $root
    foreach ($arg in @('--offscreen', '--theme', $Theme, '--view', $View, '--query', $marker,
                       '--select', '1', '--size', $Size, '--zoom', "$Zoom", '--delay', '900', '--screenshot', $target)) {
        $info.ArgumentList.Add($arg)
    }
    foreach ($kind in 'DATA', 'TRASH', 'BACKUP', 'LOGS') {
        $info.Environment["OU_" + $kind + "_ROOT"] = Join-Path $root $kind
    }
    $info.Environment.Remove('OU_DEV_URL') | Out-Null
    $info.Environment.Remove('WEBVIEW2_USER_DATA_FOLDER') | Out-Null
    $watch = [Diagnostics.Stopwatch]::StartNew()
    $process = [Diagnostics.Process]::Start($info)
    try {
        if (!$process.WaitForExit(90000)) { throw "Native preview timeout $name" }
        $watch.Stop()
        if ($process.ExitCode -ne 0) { throw "Native preview failed $name, exit $($process.ExitCode)" }
    } finally { $process.Dispose() }
    $image = [Drawing.Bitmap]::new($target)
    try {
        if ("$($image.Width)x$($image.Height)" -cne $Size) {
            throw "Requested $Size, captured $($image.Width)x$($image.Height) for $name"
        }
        $colors = [Collections.Generic.HashSet[int]]::new()
        for ($y = 0; $y -lt $image.Height; $y += 9) {
            for ($x = 0; $x -lt $image.Width; $x += 9) {
                $null = $colors.Add($image.GetPixel($x, $y).ToArgb())
            }
        }
        if ($colors.Count -lt 25) { throw "Blank or incomplete render $name" }
        $hash = (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash
        if (!$seen.Add($hash)) { throw "Duplicate screen $name" }
        $results.Add([ordered]@{
            name = $name; width = $image.Width; height = $image.Height; sampleColors = $colors.Count
            elapsedMs = $watch.ElapsedMilliseconds; sha256 = $hash
        })
        Write-Host "$name $($image.Width)x$($image.Height) $($colors.Count) colors $($watch.ElapsedMilliseconds) ms"
    } finally { $image.Dispose() }
}

try {
    # A unique inert registration. Only the read-only automation mode is launched.
    if ($null -ne [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey($keyPath)) { throw 'Fixture already exists' }
    $entry = [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey($keyPath)
    $fixtureCreated = $true
    try {
        $entry.SetValue('DisplayName', 'OpenUninstall 测试应用')
        $entry.SetValue('Publisher', $marker)
        $entry.SetValue('InstallLocation', $sample)
        $entry.SetValue('DisplayVersion', '2.0.1')
        $entry.SetValue('DisplayIcon', $exe)
        $entry.SetValue('UninstallString', '"' + (Join-Path $sample 'Uninstall.exe') + '"')
    } finally { $entry.Dispose() }
    if ($Smoke) {
        Invoke-HostCapture 'obsidian' 'apps'
        Invoke-HostCapture 'paper' 'settings' '980x620'
        Invoke-HostCapture 'nordic' 'apps' '1440x900' 125
    } else {
        foreach ($theme in 'obsidian', 'paper', 'nordic', 'forest') {
            foreach ($view in 'apps', 'junk', 'recovery', 'settings') {
                Invoke-HostCapture $theme $view
            }
        }
        foreach ($view in 'apps', 'junk', 'recovery', 'settings') {
            Invoke-HostCapture 'paper' $view '980x620'
            Invoke-HostCapture 'nordic' $view '1440x900' 125
            Invoke-HostCapture 'forest' $view '1920x1080' 150
            # Simulate a short desktop with a 552 CSS pixel work area.
            Invoke-HostCapture 'obsidian' $view '1500x690' 125
        }
    }
    if (Test-Path -LiteralPath (Join-Path $root 'LOGS/crash.log')) { throw 'Preview emitted a crash log' }
    if (Test-Path -LiteralPath (Join-Path $root 'LOGS/audit.jsonl')) { throw 'Unexpected mutation audit during preview' }
    if ($results.Count -ne $(if ($Smoke) { 3 } else { 32 })) { throw 'Incomplete screenshot matrix' }
    $results | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $root 'renders.json') -Encoding utf8
} finally {
    if ($fixtureCreated) {
        [Microsoft.Win32.Registry]::CurrentUser.DeleteSubKey($keyPath, $true)
        if ($null -ne [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey($keyPath)) { throw 'UI fixture cleanup failed' }
    }
}
Write-Host "Verified $($results.Count) distinct native screenshots in $shots"
