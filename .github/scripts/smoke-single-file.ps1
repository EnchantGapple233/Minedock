param(
    [Parameter(Mandatory)][string]$Executable,
    [Parameter(Mandatory)][string]$WorkDirectory,
    [switch]$LiveCatalogs
)
$ErrorActionPreference = 'Stop'
$source = (Resolve-Path -LiteralPath $Executable).Path
$workspace = [IO.Path]::GetFullPath($WorkDirectory)
if (Test-Path -LiteralPath $workspace) { throw 'A fresh test directory is required.' }
$distribution = [IO.Directory]::CreateDirectory((Join-Path $workspace 'distribution')).FullName
$state = [IO.Directory]::CreateDirectory((Join-Path $workspace 'state')).FullName
$bundle = Join-Path $workspace 'runtime'
$copy = Join-Path $distribution 'MineDock.exe'
Copy-Item -LiteralPath $source -Destination $copy
[IO.File]::WriteAllText((Join-Path $state 'settings.json'), '{"AutomaticUpdates":false,"Source":0}')
$start = [Diagnostics.ProcessStartInfo]::new($copy)
$start.WorkingDirectory = $distribution
$start.UseShellExecute = $false
$start.CreateNoWindow = $true
$start.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
$start.Environment.Remove('DOTNET_ROOT') | Out-Null
$start.Environment.Remove('DOTNET_ROOT_X64') | Out-Null
$start.Environment['MINEDOCK_DATA'] = $state
$start.Environment['DOTNET_BUNDLE_EXTRACT_BASE_DIR'] = $bundle
$process = [Diagnostics.Process]::Start($start)
try {
    $deadline = [DateTime]::UtcNow.AddSeconds(150)
    do {
        $process.Refresh()
        if ($process.HasExited) { throw "Early exit with code $($process.ExitCode)." }
        $ready = $process.MainWindowHandle -ne 0
        if ($ready -and $LiveCatalogs) {
            foreach ($section in 'mod','modpack','shader','resourcepack') {
                $cache = Join-Path $state "catalog-cache/$section.json"
                if (!(Test-Path -LiteralPath $cache)) { $ready = $false; break }
                $page = Get-Content -LiteralPath $cache -Raw | ConvertFrom-Json
                if ($page.Page -ne 1 -or $page.Projects.Count -ne 30) { $ready = $false; break }
            }
        }
        if (!$ready) { Start-Sleep -Milliseconds 250 }
    } until ($ready -or [DateTime]::UtcNow -ge $deadline)
    if (!$ready) { throw 'Startup checks timed out.' }
    $null = $process.CloseMainWindow()
    if (!$process.WaitForExit(15000) -or $process.ExitCode -ne 0) { throw 'The application did not close normally.' }
}
finally {
    if (!$process.HasExited) { $process.Kill($true); $process.WaitForExit() }
    $process.Dispose()
}
if ((Get-ChildItem -LiteralPath $distribution -Force | Measure-Object).Count -ne 1 -or
    (Test-Path -LiteralPath (Join-Path $state 'errors.log'))) { throw 'Unexpected startup files or errors.' }
$app = @(Get-ChildItem -LiteralPath $bundle -File -Recurse -Filter 'MineDock.dll')
if ($app.Count -ne 1) { throw 'Expected one extracted application assembly.' }
foreach ($name in 'System.Private.CoreLib.dll','wpfgfx_cor3.dll','Imazen.WebP.dll','libwebp.dll') {
    if (!(Test-Path -LiteralPath (Join-Path $app[0].DirectoryName $name))) { throw "Missing runtime file $name" }
}
if (Test-Path -LiteralPath (Join-Path $app[0].DirectoryName 'libSkiaSharp.dll')) {
    throw 'The refactored distribution still contains the removed SkiaSharp native library.'
}
$assembly = [Reflection.Assembly]::LoadFile($app[0].FullName)
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$assets = Join-Path $root 'MineDock.App/Assets/Launchers'
$hashes = [ordered]@{}
foreach ($file in Get-ChildItem -LiteralPath $assets -File | Where-Object Extension -In '.exe','.zip') {
    $resource = $assembly.GetManifestResourceStream("MineDock.App.Assets.Launchers.$($file.Name).br")
    if (!$resource) { throw "Missing embedded $($file.Name)" }
    $reader = [IO.Compression.BrotliStream]::new($resource,[IO.Compression.CompressionMode]::Decompress)
    try { $actual = (Get-FileHash -InputStream $reader -Algorithm SHA256).Hash }
    finally { $reader.Dispose() }
    if ($actual -ne (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash) {
        throw "Offline payload mismatch for $($file.Name)"
    }
    $hashes[$file.Name] = $actual.ToLowerInvariant()
    Write-Output "Verified $($file.Name) $actual"
}
[ordered]@{
    FileVersion = $app[0].VersionInfo.FileVersion
    ExecutableSha256 = (Get-FileHash -LiteralPath $copy).Hash.ToLowerInvariant()
    LiveCatalogs = [bool]$LiveCatalogs
    NormalExit = $true
    OfflinePayloads = $hashes
} | ConvertTo-Json -Depth 3 | Set-Content -LiteralPath (Join-Path $workspace 'standalone.json') -Encoding utf8
Write-Output "Standalone startup and normal exit verified. Live catalog checks: $LiveCatalogs"
