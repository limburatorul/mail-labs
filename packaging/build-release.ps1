# Builds publish\MailLabs-v<version>-setup.exe and publish\latest.json: runs the checks, publishes the app
# self-contained, runs Inno Setup, and describes the installer for the updater (Updater.cs).
#
#   packaging\build-release.ps1                       build
#   packaging\build-release.ps1 -Publish -Notes "…"   ... and publish both files as a GitHub release (tag v<version>)
#
# The version is <Version> in src\MailLabs\MailLabs.csproj. The first line of the notes is what the update bar shows.
param([switch]$Publish, [string]$Notes = '')
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$repo = 'limburatorul/mail-labs'
$version = ([xml](Get-Content "$root\src\MailLabs\MailLabs.csproj" -Encoding UTF8)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
if (-not $version) { throw 'No <Version> in MailLabs.csproj' }
"Mail Labs $version"

dotnet run --project "$root\tests\MailLabs.Check" | Select-Object -Last 1
if ($LASTEXITCODE -ne 0) { throw 'the checks failed: nothing is built from a failing tree' }

$stage = "$root\publish\stage"
Remove-Item $stage -Recurse -Force -ErrorAction SilentlyContinue
dotnet publish "$root\src\MailLabs" -c Release -r win-x64 --self-contained true -o $stage -p:DebugType=none --nologo -v quiet
if ($LASTEXITCODE -ne 0) { throw 'publish failed' }

$iscc = @("$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe", "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:ProgramFiles\Inno Setup 6\ISCC.exe") |
    Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) { throw 'ISCC.exe not found - install Inno Setup 6' }
& $iscc /Q "/DAppVersion=$version" "$PSScriptRoot\MailLabs.iss"
if ($LASTEXITCODE -ne 0) { throw 'Inno Setup failed' }

$name = "MailLabs-v$version-setup.exe"
$exe = "$root\publish\$name"
if (-not $Notes) { $Notes = "Mail Labs $version" }
$feed = [ordered]@{
    version     = $version
    notes       = $Notes
    setupName   = $name
    setupSize   = (Get-Item $exe).Length
    setupSha256 = (Get-FileHash $exe -Algorithm SHA256).Hash
}
$json = "$root\publish\latest.json"
[IO.File]::WriteAllText($json, ($feed | ConvertTo-Json), (New-Object Text.UTF8Encoding $false))
"$exe  $([math]::Round($feed.setupSize / 1MB, 1)) MB  sha256 $($feed.setupSha256)"

if ($Publish) {
    gh release create "v$version" $exe $json --repo $repo --title "Mail Labs $version" --notes $Notes
    if ($LASTEXITCODE -ne 0) { throw 'gh release create failed' }
    "released: https://github.com/$repo/releases/tag/v$version"
}
