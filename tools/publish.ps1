# Builds BatteryHub as one self-contained exe (no .NET install needed) into publish\BatteryHub.exe.
# With -Install it also installs that exe as an app: Start menu, Settings › Apps, %LOCALAPPDATA%\Programs\BatteryHub.
#
#   powershell -ExecutionPolicy Bypass -File tools\publish.ps1            # only build
#   powershell -ExecutionPolicy Bypass -File tools\publish.ps1 -Install   # build and install
#   powershell -ExecutionPolicy Bypass -File tools\publish.ps1 -Release   # build and publish as a GitHub release
#                                                                          # (installed apps then offer the update)
param([switch]$Install, [switch]$Release)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$out = Join-Path $root 'publish'

dotnet publish (Join-Path $root 'BatteryHub.csproj') -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true `
    -p:DebugType=none -o $out -nologo
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)" }

$exe = Join-Path $out 'BatteryHub.exe'
"Built $exe ($([Math]::Round((Get-Item $exe).Length / 1MB, 1)) MB)"

if ($Release) {
    # Version from the project file, e.g. 1.2.0 -> tag v1.2.0
    $version = ([xml](Get-Content (Join-Path $root 'BatteryHub.csproj'))).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
    $tag = "v$version"
    # (no "gh release view": its "not found" on stderr counts as an error in Windows PowerShell)
    $existing = gh release list --limit 100 --json tagName --jq '.[].tagName'
    if ($existing -contains $tag) { throw "Release $tag bestaat al. Verhoog eerst <Version> in BatteryHub.csproj." }
    gh release create $tag $exe --title "BatteryHub $version" --notes "BatteryHub $version. Download BatteryHub.exe en start hem om te installeren, of werk bij vanuit de app."
    if ($LASTEXITCODE -ne 0) { throw "gh release create failed ($LASTEXITCODE)" }
    "Released $tag"
}

if ($Install) {
    # Not "Start-Process -Wait": that also waits for the app the installer starts, i.e. forever.
    $p = Start-Process $exe -ArgumentList '--install' -PassThru
    $p.WaitForExit()
    if ($p.ExitCode -ne 0) { throw "Install failed ($($p.ExitCode))" }
    "Installed to $env:LOCALAPPDATA\Programs\BatteryHub"
}
