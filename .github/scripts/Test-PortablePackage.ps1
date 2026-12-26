param([switch]$Local)
$ErrorActionPreference = 'Stop'
if ($Local) {
    $base = Get-Item -LiteralPath 'out' -Force
    if ($base.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Unexpected output link' }
    $work = Join-Path $base.FullName ('accept-' + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $work -ErrorAction Stop | Out-Null
    Write-Host "Local package evidence directory: $work"
} elseif ($env:GITHUB_ACTIONS -eq 'true') {
    $work = $env:RUNNER_TEMP
} else { throw 'Pass -Local for isolated local package verification' }

$source = (Get-Item -LiteralPath 'dist/OpenUninstall' -Force).FullName
$zip = Join-Path $work 'OpenUninstall-win-x64-portable.zip'
$restored = Join-Path $work ('restored-' + [guid]::NewGuid())

# Keep this list independent of the builder. Never include logs, backups, test
# results, WebView profiles or arbitrary JSON files in the distributable.
$required = @(
    'LICENSE', 'NOTICE', 'THIRD_PARTY.md', 'README.md', 'SECURITY.md', 'BCU-LICENSE.txt'
    'OpenUninstall.Core.dll', 'UninstallTools.dll', 'KlocTools.dll'
    'Microsoft.Web.WebView2.Core.dll', 'Microsoft.Web.WebView2.Wpf.dll'
    'runtimes/win-x64/native/WebView2Loader.dll'
    'wwwroot/index.html', 'wwwroot/favicon.ico', 'wwwroot/favicon.svg'
    foreach ($notice in Get-ChildItem -LiteralPath 'third_party/notices' -File -Filter '*.txt') {
        'notices/' + $notice.Name
    }
    foreach ($app in 'OpenUninstall', 'oucli', 'StoreAppHelper', 'OculusHelper', 'SteamHelper') {
        foreach ($suffix in '.exe', '.dll', '.deps.json', '.runtimeconfig.json') {
            "$app$suffix"
        }
    }
)

function Get-PackageHashes([string]$Root) {
    $hashes = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::Ordinal)
    if ((Get-Item -LiteralPath $Root -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw 'Package root is a reparse point'
    }
    foreach ($item in Get-ChildItem -LiteralPath $Root -Force -Recurse) {
        $path = [IO.Path]::GetRelativePath($Root, $item.FullName).Replace('\', '/')
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Link in package' }
        if ($item.PSIsContainer) { continue }
        if ($path -cnotin $required -and
            $path -notmatch '^[^/]+\.dll$' -and
            $path -notmatch '^[a-z-]+/[^/]+\.resources\.dll$' -and
            $path -notmatch '^runtimes/.+\.dll$' -and
            $path -notmatch '^wwwroot/assets/[^/]+\.(js|css|ico|svg|woff2?|png|webp)$') {
            throw 'Unexpected file type or location in portable package'
        }
        if ($item.Length -eq 0) { throw "Empty package file: $path" }
        $hashes.Add($path, (Get-FileHash -LiteralPath $item.FullName -Algorithm SHA256).Hash)
    }
    foreach ($file in $required) {
        if (-not $hashes.ContainsKey($file)) { throw "Missing package file: $file" }
    }
    foreach ($ext in 'js', 'css') {
        if (-not ($hashes.Keys -like "wwwroot/assets/*.$ext")) { throw "Missing web asset: $ext" }
    }
    return $hashes
}

$original = Get-PackageHashes $source
python -B tools/check-resources.py
if ($LASTEXITCODE -ne 0) { throw 'Resource validation failed' }
python -B -m unittest discover -s tools/tests -p test_verify_portable.py
if ($LASTEXITCODE -ne 0) { throw 'Package verifier regression tests failed' }
[IO.Compression.ZipFile]::CreateFromDirectory($source, $zip)
$sha256 = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
python -B tools/verify-portable.py --package $source --zip $zip --json (Join-Path $work 'package-check.json')
if ($LASTEXITCODE -ne 0) { throw 'Package, license, identity or icon validation failed' }
[IO.Compression.ZipFile]::ExtractToDirectory($zip, $restored)
$actual = Get-PackageHashes $restored
if ($actual.Count -ne $original.Count) { throw 'ZIP file count mismatch' }
foreach ($path in $original.Keys) {
    if ($actual[$path] -cne $original[$path]) { throw "ZIP content mismatch: $path" }
}

# The fixture can write logs alongside extracted helpers. Never re-pack this tree.
$oldPackage = $env:OU_E2E_PACKAGE
try {
    $env:OU_E2E_PACKAGE = $restored
    node tools/test-e2e.mjs 2>&1 | ForEach-Object {
        # Keep inventory and raw CLI failures out of public logs.
        if ($Local) { $_ | Add-Content -LiteralPath (Join-Path $work 'e2e.log') }
        if ($_ -match '^=+ SCENARIO ([0-9]+) ') { Write-Host "Running E2E scenario $($Matches[1])" }
    }
    if ($LASTEXITCODE -ne 0) { throw "NSIS E2E failed with exit code $LASTEXITCODE" }
} finally { $env:OU_E2E_PACKAGE = $oldPackage }
$crash = & ./tools/test-crash.ps1 -Package $restored
$check = $crash | ConvertFrom-Json
if (!$check.ok -or !$check.cleanupVerified -or $check.cases.Count -ne 3) {
    throw 'Interrupted recovery verification failed'
}
if ($Local) { $crash | Set-Content -LiteralPath (Join-Path $work 'crash.json') -Encoding utf8NoBOM }
Write-Host 'Verified recovery after three independent worker exits'
if ((Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash -ne $sha256) {
    throw 'ZIP changed during E2E'
}
Write-Host "Verified $($actual.Count) files and NSIS E2E. ZIP SHA-256 $sha256"
if (-not $Local) { "sha256=$sha256" >> $env:GITHUB_OUTPUT }
