# Builds publish\MailLabs-v<version>-setup.exe and publish\latest.json: runs the checks, publishes the app
# self-contained, runs Inno Setup, and describes the installer for the updater (Updater.cs).
#
#   packaging\build-release.ps1                       build
#   packaging\build-release.ps1 -Linux                ... and the Linux packages (needs the Mint, Fedora and CachyOS VMs)
#   packaging\build-release.ps1 -Publish -Notes "…"   ... and publish everything as a GitHub release (tag v<version>)
#
# The version is <Version> in Directory.Build.props (every project shares it). The first line of the notes is what the update bar shows.
param([switch]$Publish, [switch]$Linux, [string]$Notes = '')
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
# Signs with the studio's certificate; a checkout without the tools folder beside it builds unsigned.
$sign = "$(Split-Path $root)\tools\sign.ps1"; if (Test-Path $sign) { . $sign } else { $innoSign = @(); function Set-MissingSignature { } }
$repo = 'limburatorul/mail-labs'
$version = ([xml](Get-Content "$root\Directory.Build.props" -Encoding UTF8)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
if (-not $version) { throw 'No <Version> in Directory.Build.props' }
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
Set-MissingSignature $stage   # other people's libraries too: the Microsoft Store asks for it
& $iscc /Q @innoSign "/DAppVersion=$version" "$PSScriptRoot\MailLabs.iss"
if ($LASTEXITCODE -ne 0) { throw 'Inno Setup failed' }

$name = "MailLabs-v$version-setup.exe"
$exe = "$root\publish\$name"
if (-not $Notes) { $Notes = "Mail Labs $version" }

# The phone's package, signed with the release key (made once with keytool into %USERPROFILE%\.maillabs, its password in
# the MAILLABS_APK_PASS environment variable). Without that key there is no .apk: one signed by another key couldn't
# update the copies already installed.
$apk = $null
if ($env:MAILLABS_APK_PASS -and (Test-Path "$env:USERPROFILE\.maillabs\maillabs-android.keystore")) {
    dotnet build "$root\src\MailLabs.Android" -c Release --no-incremental "-p:AndroidSdkDirectory=$env:LOCALAPPDATA\Android\Sdk" --nologo -v quiet
    if ($LASTEXITCODE -ne 0) { throw 'Android build failed' }
    $apk = "$root\publish\MailLabs-v$version.apk"
    Copy-Item "$root\src\MailLabs.Android\bin\Release\net10.0-android\app.protagonistlabs.maillabs-Signed.apk" $apk -Force
} else { 'no Android release key: the release has no .apk' }
$feed = [ordered]@{
    version     = $version
    notes       = $Notes
    setupName   = $name
    setupSize   = (Get-Item $exe).Length
    setupSha256 = (Get-FileHash $exe -Algorithm SHA256).Hash
}
if ($apk) {
    $feed.apkName = Split-Path $apk -Leaf
    $feed.apkSize = (Get-Item $apk).Length
    $feed.apkSha256 = (Get-FileHash $apk -Algorithm SHA256).Hash
}
$json = "$root\publish\latest.json"
[IO.File]::WriteAllText($json, ($feed | ConvertTo-Json), (New-Object Text.UTF8Encoding $false))
"$exe  $([math]::Round($feed.setupSize / 1MB, 1)) MB  sha256 $($feed.setupSha256)"

$assets = @($exe, $json)
if ($apk) { $assets += $apk }
if ($Linux) {
    # The Linux build: one self-contained tarball, then a .deb (Mint), .rpm (Fedora) and Arch package (CachyOS),
    # each built by packaging\linux\build-packages.sh on a VM of that distribution, over ssh.
    # Exit codes are checked below; build tools' warnings on stderr must not stop the script when stderr is redirected.
    $ErrorActionPreference = 'Continue'
    $app = "$root\publish\linux\mail-labs"
    Remove-Item $app -Recurse -Force -ErrorAction SilentlyContinue
    dotnet publish "$root\src\MailLabs.Linux" -c Release -r linux-x64 --self-contained true -o $app -p:DebugType=none "-p:Version=$version" --nologo -v quiet
    if ($LASTEXITCODE -ne 0) { throw 'Linux publish failed' }
    Copy-Item "$PSScriptRoot\linux\mail-labs.desktop", "$root\src\MailLabs.Linux\Assets\mail-labs.png" $app
    $tarName = "mail-labs-$version-linux-x64.tar.gz"
    $tar = "$root\publish\$tarName"
    tar -czf $tar -C "$root\publish\linux" mail-labs
    if ($LASTEXITCODE -ne 0) { throw 'tar failed' }

    $vms = [ordered]@{
        deb  = @{ host = 'fane@10.10.0.46'; key = "$HOME\.ssh\cronlabs_vm"; out = "mail-labs_${version}_amd64.deb" }
        rpm  = @{ host = 'fane@10.10.0.44'; key = "$HOME\.ssh\cronlabs_vm"; out = "mail-labs-$version-1.*.x86_64.rpm" }
        arch = @{ host = 'fane@10.10.0.48'; key = "$HOME\.ssh\stash_cachy"; out = "mail-labs-bin-$version-1-x86_64.pkg.tar.zst" }
    }
    $files = @("$PSScriptRoot\linux\build-packages.sh", "$PSScriptRoot\linux\PKGBUILD", "$PSScriptRoot\linux\mail-labs.spec")
    $first = $true
    foreach ($kind in $vms.Keys) {
        $vm = $vms[$kind]
        ssh -i $vm.key $vm.host 'rm -rf ml-pkg && mkdir ml-pkg'
        scp -q -i $vm.key @files $tar "$($vm.host):ml-pkg/"
        if ($first) {
            # The first VM also fixes the tarball's file modes; that copy is the one released and sent on.
            ssh -i $vm.key $vm.host "sh ml-pkg/build-packages.sh tarball $version ml-pkg"
            if ($LASTEXITCODE -ne 0) { throw 'tarball fix-up failed' }
            scp -q -i $vm.key "$($vm.host):ml-pkg/$tarName" $tar
            $first = $false
        }
        ssh -i $vm.key $vm.host "sh ml-pkg/build-packages.sh $kind $version ml-pkg"
        if ($LASTEXITCODE -ne 0) { throw "$kind package failed" }
        scp -q -i $vm.key "$($vm.host):ml-pkg/$($vm.out)" "$root\publish"
        if ($LASTEXITCODE -ne 0) { throw "$kind package not copied" }
    }
    $assets += $tar
    $assets += $vms.Values | ForEach-Object { Get-ChildItem "$root\publish\$($_.out)" | Select-Object -ExpandProperty FullName }
    $assets | Select-Object -Skip 2 | ForEach-Object { "$_  $([math]::Round((Get-Item $_).Length / 1MB, 1)) MB" }
}

if ($Publish) {
    # From a file: Windows PowerShell breaks an argument with quotation marks in it.
    $notesFile = "$root\publish\notes.md"
    [IO.File]::WriteAllText($notesFile, $Notes, (New-Object Text.UTF8Encoding $false))
    gh release create "v$version" @assets --repo $repo --title "Mail Labs $version" --notes-file $notesFile
    if ($LASTEXITCODE -ne 0) { throw 'gh release create failed' }
    "released: https://github.com/$repo/releases/tag/v$version"
}
