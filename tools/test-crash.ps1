#Requires -Version 7.4
param([Parameter(Mandatory)][ValidateNotNullOrEmpty()][string] $Package)

$ErrorActionPreference = 'Stop'
if (!$IsWindows -or [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture -ne 'X64') {
    throw 'Run this fixture in Windows x64 pwsh.'
}

# Compile only the harness in memory. The child loads the supplied Core assembly.
$helper = Join-Path $PSScriptRoot 'fixture-recovery\InterruptedProcess.cs'
$directory = (Get-Item -LiteralPath $Package).FullName
Add-Type -LiteralPath $helper
[InterruptedProcess]::Run($directory, $helper, (Join-Path $PSHOME 'pwsh.exe'))
