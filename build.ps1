# Builds LiquidBar: native helper DLL, self-contained exe, portable zip and (if Inno Setup
# is installed) the installer. Output goes to .\dist.
param([string]$Version = "1.0.0")
$ErrorActionPreference = "Stop"
$root = $PSScriptRoot
$dist = Join-Path $root "dist"

Write-Host "== Native helper"
cmd /c "`"$root\src\LiquidBarTAP\build.cmd`""
if ($LASTEXITCODE -ne 0) { throw "LiquidBarTAP build failed" }

Write-Host "== App"
Remove-Item -Recurse -Force $dist -ErrorAction SilentlyContinue
dotnet publish "$root\src\LiquidBar\LiquidBar.csproj" -c Release -r win-x64 -p:Version=$Version -o "$dist\LiquidBar"
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed" }
foreach ($f in "LiquidBar.exe", "LiquidBarTAP.dll", "widgets\clock\widget.json") {
    if (-not (Test-Path "$dist\LiquidBar\$f")) { throw "Missing $f in publish output" }
}

Write-Host "== Portable zip"
Compress-Archive -Path "$dist\LiquidBar\*" -DestinationPath "$dist\LiquidBar-$Version-portable.zip" -Force

Write-Host "== Widget packs"
Get-ChildItem "$root\widgets" -Directory | ForEach-Object {
    Compress-Archive -Path "$($_.FullName)\*" -DestinationPath "$dist\widget-$($_.Name).zip" -Force
}

$iscc = @(
    "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
    "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
) | Where-Object { Test-Path $_ } | Select-Object -First 1
if ($iscc) {
    Write-Host "== Installer"
    & $iscc /Q "/DAppVersion=$Version" "$root\installer\LiquidBar.iss"
    if ($LASTEXITCODE -ne 0) { throw "Inno Setup failed" }
} else {
    Write-Warning "Inno Setup not found; skipped installer. Install with: winget install JRSoftware.InnoSetup"
}

Get-ChildItem $dist -File | Format-Table Name, @{n = "MB"; e = { [math]::Round($_.Length / 1MB, 1) } }
