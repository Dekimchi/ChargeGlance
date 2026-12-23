param([switch]$Restart)
$ErrorActionPreference = 'Stop'
$dir = Join-Path $env:LOCALAPPDATA 'ChargeGlance'
$exe = Join-Path $dir 'ChargeGlance.exe'
$names = @('ChargeGlance.exe', 'ChargeGlanceCli.exe')
if (!(Test-Path -LiteralPath $exe -PathType Leaf)) { throw "No installed copy: $exe" }
if ($PSScriptRoot -eq $dir) { throw 'Run from the build directory.' }
foreach ($name in $names) {
    $source = Join-Path $PSScriptRoot $name
    if (!(Test-Path -LiteralPath $source -PathType Leaf)) { throw "Build first: $name" }
}
$tray = @(Get-Process ChargeGlance -ErrorAction SilentlyContinue)
if ($tray.Count -gt 1 -or ($tray.Count -eq 1 -and $tray[0].Path -ne $exe)) {
    throw 'Unexpected running copy. Close it first.'
}
if ($tray.Count -and !$Restart) { throw 'Exit the tray app or use -Restart.' }
if (Get-Process ChargeGlanceCli -ErrorAction SilentlyContinue) { throw 'Wait for CLI to finish.' }

$backup = Join-Path $dir ('backup-' + (Get-Date -Format 'yyyyMMdd-HHmmss-fff'))
New-Item -ItemType Directory -Path $backup | Out-Null
foreach ($name in $names) {
    $current = Join-Path $dir $name
    if (Test-Path -LiteralPath $current) { Copy-Item -LiteralPath $current -Destination $backup }
}
Write-Output "Backup: $backup"
$replaced = $false
try {
    if ($tray.Count) {
        Stop-Process -InputObject $tray[0] -ErrorAction Stop
        if (!$tray[0].WaitForExit(5000)) { throw 'Tray still active.' }
    }
    Get-ChildItem -LiteralPath $dir -Filter '*.txt' -File | Copy-Item -Destination $backup
    $replaced = $true
    foreach ($name in $names) {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot $name) -Destination $dir -Force
    }
    $app = Start-Process -FilePath $exe -WorkingDirectory $dir -PassThru
    if ($app.WaitForExit(2500)) { throw "Tray startup failed: $($app.ExitCode)" }
    Write-Output "Running: $($app.Path) PID=$($app.Id) version=$($app.MainModule.FileVersionInfo.FileVersion)"
} catch {
    if ($replaced -and !(Get-Process ChargeGlance -ErrorAction SilentlyContinue)) {
        Get-ChildItem -LiteralPath $backup -File | Copy-Item -Destination $dir -Force
    }
    if ($tray.Count -and !(Get-Process ChargeGlance -ErrorAction SilentlyContinue)) {
        Start-Process -FilePath $exe -WorkingDirectory $dir
    }
    throw
}
