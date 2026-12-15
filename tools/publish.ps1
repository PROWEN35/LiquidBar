# Publishes LiquidBar to GitHub: creates the public repo under the signed-in account,
# pushes the code, and pushes a version tag. The tag triggers .github/workflows/release.yml,
# which builds the installer + portable zip and attaches them to a GitHub release.
param([string]$Version = "1.0.0")
$ErrorActionPreference = "Stop"
$gh = "C:\Program Files\GitHub CLI\gh.exe"
$root = Split-Path $PSScriptRoot

& $gh auth status | Out-Null
if ($LASTEXITCODE -ne 0) { throw "Not signed in. Run: gh auth login" }
& $gh auth setup-git
$owner = (& $gh api user --jq .login).Trim()
Write-Host "Publishing as $owner"

# Point placeholder links at the real repository.
foreach ($f in "README.md", "installer\LiquidBar.iss", "src\LiquidBar\App.cs") {
    $path = Join-Path $root $f
    $text = [IO.File]::ReadAllText($path)
    $new = $text.Replace("github.com/OWNER/LiquidBar", "github.com/$owner/LiquidBar")
    if ($new -ne $text) { [IO.File]::WriteAllText($path, $new) }
}
git -C $root add -A
git -C $root diff --cached --quiet
if ($LASTEXITCODE -ne 0) {
    git -C $root -c user.name="LiquidBar" -c user.email="noreply@users.noreply.github.com" commit -q -m "Point links at github.com/$owner/LiquidBar"
}

& $gh repo create LiquidBar --public --source $root --remote origin --push `
    --description "Glass taskbar styles, a music island and desktop widgets for Windows 10 and 11"
if ($LASTEXITCODE -ne 0) { throw "gh repo create failed" }

git -C $root tag -f "v$Version"
git -C $root push origin "v$Version"
Write-Host "Pushed. The release build is running: https://github.com/$owner/LiquidBar/actions"
