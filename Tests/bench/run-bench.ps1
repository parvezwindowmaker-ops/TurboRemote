# Compiles and runs the benchmarks in this folder against the current sources (not part of run-tests.ps1).
# Usage:  powershell -ExecutionPolicy Bypass -File .\Tests\bench\run-bench.ps1 [-Only <name>] [-HostExe <another TurboRemote.exe>]
# -HostExe: LiveBench measures that program as the Host, to compare versions.
param([string]$Only, [string]$HostExe)

$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$bin = Join-Path $root 'Tests\bin\bench'
New-Item -ItemType Directory -Force $bin | Out-Null
$target = Join-Path $bin 'TurboRemote.exe'

    & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $root 'build.ps1') -Out $target
    if ($LASTEXITCODE -ne 0) { Write-Host 'BUILD FAILED'; exit 1 }

$wpf = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\WPF'
$csc = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$benches = Get-ChildItem (Join-Path $PSScriptRoot '*Bench.cs')
if ($Only) { $benches = $benches | Where-Object { $_.BaseName -eq $Only } }
foreach ($b in $benches) {
    $out = Join-Path $bin ($b.BaseName + '.exe')
    & $csc -nologo -target:exe -platform:anycpu -optimize+ -unsafe "-out:$out" "-r:$target" -r:System.dll -r:System.Core.dll -r:System.Drawing.dll -r:System.Windows.Forms.dll "-r:$wpf\UIAutomationClient.dll" "-r:$wpf\UIAutomationTypes.dll" "-r:$wpf\WindowsBase.dll" $b.FullName (Join-Path $root 'Tests\TestKit.cs')
    if ($LASTEXITCODE -ne 0) { Write-Host "COMPILE FAILED: $($b.BaseName)"; exit 1 }
    Write-Host "=== $($b.BaseName) ==="
    if ($b.BaseName -eq 'LiveBench') { & $out $(if ($HostExe) { (Resolve-Path $HostExe).Path } else { $target }) } else { & $out }
}
