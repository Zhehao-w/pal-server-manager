param([Parameter(Mandatory = $true)][string]$PublishDir)

$ErrorActionPreference = 'Stop'
$files = @(Get-ChildItem -LiteralPath $PublishDir -Recurse -File -Force)
if ($files.Count -ne 1 -or $files[0].Name -cne 'PalServerManager.exe') {
    throw "Expected one executable. Found: $($files.FullName -join ', ')"
}
$previousBundleDir = $env:DOTNET_BUNDLE_EXTRACT_BASE_DIR
$dir = Join-Path ([IO.Path]::GetTempPath()) "PalServerManager 验证 $([guid]::NewGuid())"
New-Item -ItemType Directory -Path $dir | Out-Null
try {
    $exe = Join-Path $dir 'PalServerManager.exe'
    Copy-Item -LiteralPath $files[0].FullName -Destination $exe
    $env:DOTNET_BUNDLE_EXTRACT_BASE_DIR = Join-Path $dir 'bundle'
    Write-Host "Executable size: $([math]::Round($files[0].Length / 1MB, 1)) MiB"
    foreach ($mode in 'Cold', 'Warm') {
        $timer = [Diagnostics.Stopwatch]::StartNew()
        $process = Start-Process -FilePath $exe -WorkingDirectory $dir -ArgumentList '--verify-package' -PassThru
        if (!$process.WaitForExit(60000)) {
            $process.Kill($true)
            $process.WaitForExit()
            throw "$mode startup timed out"
        }
        if ($process.ExitCode -ne 0) { throw "$mode startup failed with exit code $($process.ExitCode)" }
        Write-Host "$mode WinUI startup check: $($timer.ElapsedMilliseconds) ms"
    }
    $assets = Get-ChildItem -LiteralPath $env:DOTNET_BUNDLE_EXTRACT_BASE_DIR -File -Recurse -Force
    # The self-contained single-file host can link CoreCLR directly. Check the bundled framework assembly.
    foreach ($required in 'System.Private.CoreLib.dll', 'Microsoft.UI.Xaml.dll', 'ManagerIconCircular.png') {
        if ($assets.Name -notcontains $required) { throw "Missing bundled dependency: $required" }
    }
    foreach ($unused in 'DirectML.dll', 'onnxruntime.dll', 'Microsoft.Windows.Search.dll', 'Microsoft.Windows.Widgets.dll') {
        if ($assets.Name -contains $unused) { throw "Unexpected bundled dependency: $unused" }
    }
} finally {
    $env:DOTNET_BUNDLE_EXTRACT_BASE_DIR = $previousBundleDir
    Remove-Item -LiteralPath $dir -Recurse -Force
}
